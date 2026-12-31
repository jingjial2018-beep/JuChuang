using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using JuChuang.Models;

namespace JuChuang.Services;

/// <summary>
/// 只分析客户端已经绘制出来的导航角标，不读取数据库或聊天内容。
/// </summary>
internal sealed class BadgeDetector
{
    private const int NormalizedWidth = 20;
    private const int NormalizedHeight = 28;
    private const int NormalizedBitCount = NormalizedWidth * NormalizedHeight;
    private const int PackedWordCount = (NormalizedBitCount + 63) / 64; // 9 ulongs = 576 bits
    private static readonly bool BadgeDiagnosticEnabled =
        string.Equals(Environment.GetEnvironmentVariable("JNEST_BADGE_DIAGNOSTIC"), "1", StringComparison.Ordinal);
    private static readonly Lazy<IReadOnlyDictionary<char, GlyphTemplate[]>> Templates =
        new(CreateTemplates, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CaptureRetryDelay = TimeSpan.FromSeconds(15);
    private readonly BadgeCaptureGate _captureGate;
    private readonly Func<IntPtr, ClientKind, BadgeCaptureAttempt> _detectCore;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _captureTimeout;

    internal BadgeDetector(
        BadgeCaptureGate? captureGate = null,
        Func<IntPtr, ClientKind, BadgeCaptureAttempt>? detectCoreOverride = null,
        Func<DateTime>? utcNowOverride = null,
        TimeSpan? captureTimeoutOverride = null)
    {
        _captureGate = captureGate ?? new BadgeCaptureGate();
        _detectCore = detectCoreOverride ?? DetectCore;
        _utcNow = utcNowOverride ?? (() => DateTime.UtcNow);
        _captureTimeout = captureTimeoutOverride ?? CaptureTimeout;
    }

    internal async Task<BadgeCaptureAttempt> DetectAsync(
        IntPtr hwnd,
        ClientKind kind,
        int processId,
        long processStartUtcTicks = 0)
    {
        var nowUtc = _utcNow();
        var wasDegraded = _captureGate.IsProcessDegraded(processId, processStartUtcTicks);
        var start = _captureGate.TryBegin(hwnd, processId, processStartUtcTicks, nowUtc, out var captureId);
        if (start == BadgeCaptureStartResult.Degraded)
            return new BadgeCaptureAttempt(BadgeCaptureStatus.Degraded, null);
        if (start == BadgeCaptureStartResult.ConcurrencyLimited)
        {
            DiagnosticLogService.WriteActivityEvent(
                $"badge-capture-concurrency-limited inFlight={_captureGate.ActiveInFlightCount} streak={_captureGate.ConsecutiveConcurrencyLimits}",
                processId);
            if (_captureGate.ConsecutiveConcurrencyLimits >= 3)
                return new BadgeCaptureAttempt(BadgeCaptureStatus.Degraded, null);
            return new BadgeCaptureAttempt(BadgeCaptureStatus.Skipped, null);
        }
        if (start != BadgeCaptureStartResult.Started)
            return new BadgeCaptureAttempt(BadgeCaptureStatus.Skipped, null);

        Task<BadgeCaptureAttempt>? captureTask = null;
        var abandoned = false;
        try
        {
            captureTask = Task.Run(() => _detectCore(hwnd, kind));
            var attempt = await captureTask.WaitAsync(_captureTimeout);
            if (attempt.Status == BadgeCaptureStatus.WindowHung)
            {
                var afterUtc = _utcNow();
                _captureGate.Defer(hwnd, processId, afterUtc + CaptureRetryDelay);
                if (wasDegraded)
                {
                    _captureGate.ResetDegradedProbeTimer(processId, processStartUtcTicks, afterUtc);
                    DiagnosticLogService.WriteActivityEvent("badge-capture-probe-still-hung", processId);
                    return new BadgeCaptureAttempt(BadgeCaptureStatus.Degraded, null);
                }
                DiagnosticLogService.WriteActivityEvent("badge-window-hung", processId);
            }
            else
            {
                _captureGate.RecordHealthy(processId, processStartUtcTicks);
                if (wasDegraded)
                {
                    DiagnosticLogService.WriteActivityEvent(
                        $"badge-capture-recovered degradedCount={_captureGate.DegradedProcessCount}",
                        processId);
                }
            }
            return attempt;
        }
        catch (TimeoutException)
        {
            // Force-release the timed-out in-flight slot and mark this captureId abandoned
            // so a permanently hung PrintWindow worker cannot freeze scanning forever (R2 / S1).
            abandoned = true;
            var afterUtc = _utcNow();
            _captureGate.Defer(hwnd, processId, afterUtc + CaptureRetryDelay);
            var newlyDegraded = _captureGate.AbandonAndRecordTimeout(
                hwnd, processId, processStartUtcTicks, captureId, afterUtc);
            DiagnosticLogService.WriteActivityEvent(
                $"badge-capture-timeout inFlight={_captureGate.ActiveInFlightCount} degraded={_captureGate.IsProcessDegraded(processId, processStartUtcTicks)} degradedCount={_captureGate.DegradedProcessCount}",
                processId);
            if (newlyDegraded)
            {
                DiagnosticLogService.WriteActivityEvent("badge-capture-degraded", processId);
                return new BadgeCaptureAttempt(BadgeCaptureStatus.Degraded, null);
            }
            if (wasDegraded)
            {
                DiagnosticLogService.WriteActivityEvent("badge-capture-probe-timeout", processId);
                return new BadgeCaptureAttempt(BadgeCaptureStatus.Degraded, null);
            }
            return new BadgeCaptureAttempt(BadgeCaptureStatus.TimedOut, null);
        }
        finally
        {
            if (!abandoned)
            {
                if (captureTask is null || captureTask.IsCompleted)
                {
                    _captureGate.Complete(hwnd, processId, captureId);
                }
                else
                {
                    _ = captureTask.ContinueWith(
                        _ => _captureGate.Complete(hwnd, processId, captureId),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }
    }

    private static BadgeCaptureAttempt DetectCore(IntPtr hwnd, ClientKind kind)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                return new BadgeCaptureAttempt(BadgeCaptureStatus.Unavailable, null);
            if (NativeMethods.IsHungAppWindow(hwnd))
                return new BadgeCaptureAttempt(BadgeCaptureStatus.WindowHung, null);
            if (!NativeMethods.GetWindowRect(hwnd, out var rect)
                || rect.Width <= 0 || rect.Height <= 0)
                return new BadgeCaptureAttempt(BadgeCaptureStatus.Unavailable, null);

            var dpi = NativeMethods.GetDpiForWindow(hwnd);
            var dpiScale = dpi > 0 ? Math.Clamp(dpi / 96.0, 0.75, 4.0) : 1.0;
            using var bitmap = CaptureStrip(hwnd, rect.Width, rect.Height, kind, dpiScale);
            if (bitmap is null)
                return new BadgeCaptureAttempt(BadgeCaptureStatus.Unavailable, null);
            // Optional diagnostics: only numeric OCR/rectangle metadata; no pixels,
            // message content, contact names or account identifiers are recorded.
            var trace = BadgeDiagnosticEnabled ? new StringBuilder() : null;
            var result = AnalyzeBitmap(bitmap, kind, dpiScale,
                trace is null ? null : line => trace.Append(line).Append(';'));
            return new BadgeCaptureAttempt(
                result.HasValue ? BadgeCaptureStatus.Completed : BadgeCaptureStatus.Unavailable,
                result, trace?.ToString());
        }
        catch
        {
            // 消息提示是辅助功能；截图或识别失败时不能影响窗口管理主流程。
            return new BadgeCaptureAttempt(BadgeCaptureStatus.Unavailable, null);
        }
    }

    internal static BadgeResult? DetectBitmap(Bitmap bitmap, ClientKind kind)
        => AnalyzeBitmap(bitmap, kind, 1.0, null);

    internal static BadgeResult? DetectBitmap(Bitmap bitmap, ClientKind kind, double dpiScale)
        => AnalyzeBitmap(bitmap, kind, dpiScale, null);

    internal static (BadgeResult? Result, string Trace) DiagnoseBitmap(Bitmap bitmap, ClientKind kind)
        => DiagnoseBitmap(bitmap, kind, 1.0);

    internal static (BadgeResult? Result, string Trace) DiagnoseBitmap(
        Bitmap bitmap,
        ClientKind kind,
        double dpiScale)
    {
        var trace = new StringBuilder();
        var result = AnalyzeBitmap(bitmap, kind, dpiScale, message => trace.AppendLine(message));
        return (result, trace.ToString());
    }

    private static BadgeResult? AnalyzeBitmap(
        Bitmap bitmap,
        ClientKind kind,
        double dpiScale,
        Action<string>? trace)
    {
        var area = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            // PrintWindow renders the full client, but recognition needs only the
            // upper-left navigation strip. Rent from ArrayPool to avoid repeated LOH allocations.
            var region = GetSearchRegion(bitmap.Width, bitmap.Height, kind, dpiScale);
            var copiedStride = checked((region.Right + 1) * 4);
            var copiedRows = Math.Min(bitmap.Height, region.Bottom + (int)Math.Ceiling(128 * dpiScale) + 1);
            var totalBytes = checked(copiedStride * copiedRows);
            var pixels = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                for (var y = 0; y < copiedRows; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride),
                        pixels, y * copiedStride, copiedStride);
                }
                return DetectPixels(pixels, bitmap.Width, copiedRows,
                    copiedStride, region, kind, dpiScale, trace);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(pixels, clearArray: true);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>
    /// Captures only the upper-left navigation strip rather than allocating a full-window
    /// bitmap (~100 MB cap) so chat-list pixels are never allocated or retained (T8).
    /// </summary>
    private static Bitmap? CaptureStrip(IntPtr hwnd, int windowWidth, int windowHeight, ClientKind kind, double dpiScale)
    {
        if (windowWidth <= 0 || windowHeight <= 0 || windowWidth > 5000 || windowHeight > 5000)
        {
            return null;
        }

        var region = GetSearchRegion(windowWidth, windowHeight, kind, dpiScale);
        var stripWidth = Math.Clamp(region.Right + 4, 1, windowWidth);
        var stripHeight = Math.Clamp(region.Bottom + (int)Math.Ceiling(128 * dpiScale) + 4, 1, windowHeight);

        var bitmap = new Bitmap(stripWidth, stripHeight, PixelFormat.Format32bppArgb);
        try
        {
            bool captured;
            using (var graphics = Graphics.FromImage(bitmap))
            {
                var hdc = graphics.GetHdc();
                try
                {
                    _ = IntersectClipRect(hdc, 0, 0, stripWidth, stripHeight);
                    captured = NativeMethods.PrintWindow(hwnd, hdc, NativeMethods.PW_RENDERFULLCONTENT);
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }
            }

            if (!captured)
            {
                bitmap.Dispose();
                return null;
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            return null;
        }
    }

    [DllImport("gdi32.dll")]
    private static extern int IntersectClipRect(IntPtr hdc, int left, int top, int right, int bottom);

    private static BadgeResult? DetectPixels(
        byte[] pixels,
        int width,
        int height,
        int stride,
        RelativeRegion region,
        ClientKind kind,
        double dpiScale,
        Action<string>? trace)
    {
        // 只扫描左侧导航栏的聊天入口。这样不会把会话列表、通话页或归档页的
        // 角标误当成账号总未读数，也大幅减少截图识别开销。
        if (!HasRenderedNavigation(pixels, stride, region, dpiScale))
        {
            trace?.Invoke("navigation strip is blank");
            return null;
        }

        var candidates = FindBadgeCandidates(pixels, stride, region, kind, dpiScale);
        trace?.Invoke($"candidates={candidates.Count};boxes={string.Join("|", candidates.Select(c => $"({c.Left},{c.Top},{c.Width},{c.Height})"))}");
        if (candidates.Count == 0)
        {
            return BadgeResult.NoBadge;
        }

        // 左侧聊天导航栏内一般只会存在一个总未读角标；若动画帧中出现多个，
        // 优先选择尺寸、填充率和椭圆比例最接近角标的候选。
        BadgeBox? selectedBadge = kind == ClientKind.WhatsApp
            ? SelectWhatsAppChatBadge(candidates, pixels, width, height, stride, dpiScale, trace)
            : SelectWeChatNavigationBadge(candidates, pixels, stride, region, dpiScale, trace);
        if (!selectedBadge.HasValue)
        {
            trace?.Invoke("no candidate belongs to the chat navigation entry");
            return BadgeResult.NoBadge;
        }

        var badge = selectedBadge.Value;
        trace?.Invoke($"badge=({badge.Left},{badge.Top},{badge.Width},{badge.Height})");
        var digitMask = ExtractDigitMask(pixels, width, height, stride, badge, kind);
        var segments = FindCharacterSegments(digitMask, badge.Width, badge.Height);
        trace?.Invoke($"segments={string.Join(';', segments)}");
        if (segments.Count == 0 || (kind == ClientKind.WeChat && segments.Count > 3))
        {
            // The largest WeChat badge is 99+. Extra segments can be two
            // connected badges, and truncating them can invent a higher count.
            return BadgeResult.Dot;
        }

        // WhatsApp 在 100% 缩放下会把单个“1”绘制成非常窄的竖线，通用字体
        // 模板容易把它误判成“+”。角标中只有一个细长笔画时可无歧义地判为 1。
        if (kind == ClientKind.WhatsApp
            && segments.Count == 1
            && IsNarrowWhatsAppOne(segments[0], badge))
        {
            trace?.Invoke("narrow WhatsApp glyph resolved as 1");
            return new BadgeResult(true, 1, BadgeConfidenceLevel.High);
        }

        var recognized = new List<CharacterMatch>(Math.Min(segments.Count, 3));
        foreach (var segment in segments.Take(3))
        {
            var normalized = NormalizeMask(digitMask, badge.Width, badge.Height, segment);
            recognized.Add(RecognizeCharacter(normalized));
        }
        // High-DPI thin vertical "1" can match '+' in normalized glyph templates.
        // A leading '+' is invalid in a count; only reinterpret it as "1" when
        // the original stroke is narrow and tall and remaining glyphs are digits.
        // Keep trailing "99+" semantics and all other OCR paths unchanged.
        if (kind == ClientKind.WeChat
            && recognized.Count >= 2
            && recognized[0].Character == '+'
            && IsNarrowWhatsAppOne(segments[0], badge)
            && recognized.Skip(1).All(match => char.IsDigit(match.Character)))
        {
            recognized[0] = new CharacterMatch('1', 0.90, 0.06);
            trace?.Invoke("narrow leading WeChat glyph resolved as 1");
        }
        trace?.Invoke($"matches={string.Join(';', recognized)}");

        if (recognized.Any(match => match.Character == '\0'))
        {
            return BadgeResult.Dot;
        }

        var characters = recognized.Select(match => match.Character).ToArray();
        var plusIndex = Array.IndexOf(characters, '+');
        if (plusIndex >= 0 && plusIndex != characters.Length - 1)
        {
            return BadgeResult.Dot;
        }

        IEnumerable<char> digitCharacters = plusIndex >= 0
            ? characters.Take(plusIndex)
            : characters;
        var digitText = new string(digitCharacters.ToArray());
        if (digitText.Length == 0 || !int.TryParse(digitText, out var number) || number <= 0)
        {
            return BadgeResult.Dot;
        }

        // 99+ 在界面统一显示为 99+；内部使用 100 作为上限标记。
        if (plusIndex >= 0 || number > 99)
        {
            number = 100;
        }

        var highConfidence = recognized.All(match =>
            match.Score >= 0.82 || (match.Score >= 0.68 && match.Margin >= 0.015));
        return highConfidence
            ? new BadgeResult(true, number, BadgeConfidenceLevel.High)
            : BadgeResult.Dot;
    }

    private static RelativeRegion GetSearchRegion(int width, int height,
        ClientKind kind, double dpiScale)
        => kind == ClientKind.WeChat
            ? RelativeRegion.CreateLogicalPixels(width, height, dpiScale, 12, 120, 48, 264)
            : RelativeRegion.CreateLogicalPixels(width, height, dpiScale, 18, 128, 38, 235);

    // PrintWindow may succeed before the client paints its contents. A flat
    // navigation strip in either theme cannot prove that the badge cleared.
    private static bool HasRenderedNavigation(byte[] pixels, int stride,
        RelativeRegion region, double dpiScale)
    {
        var step = Math.Max(1, ScaleBadgeCoordinate(3, dpiScale));
        var right = Math.Min(region.Right, ScaleBadgeCoordinate(104, dpiScale));
        ReadPixel(pixels, stride, region.Left, region.Top, out var red, out var green, out var blue);
        for (var y = region.Top; y <= region.Bottom; y += step)
        {
            for (var x = region.Left; x <= right; x += step)
            {
                ReadPixel(pixels, stride, x, y, out var r, out var g, out var b);
                if (Math.Abs(r - red) >= 12 || Math.Abs(g - green) >= 12 || Math.Abs(b - blue) >= 12)
                    return true;
            }
        }
        return false;
    }

    private static int ScaleBadgeCoordinate(int logicalPixels, double dpiScale)
        => (int)Math.Round(logicalPixels * dpiScale);

    private static List<BadgeBox> FindBadgeCandidates(
        byte[] pixels,
        int stride,
        RelativeRegion region,
        ClientKind kind,
        double dpiScale)
    {
        var scanWidth = region.Right - region.Left + 1;
        var scanHeight = region.Bottom - region.Top + 1;
        if (scanWidth <= 0 || scanHeight <= 0)
        {
            return [];
        }

        var maskLength = scanWidth * scanHeight;
        var badgeMask = System.Buffers.ArrayPool<bool>.Shared.Rent(maskLength);
        var visited = System.Buffers.ArrayPool<bool>.Shared.Rent(maskLength);
        try
        {
            Array.Clear(visited, 0, maskLength);
            for (var y = region.Top; y <= region.Bottom; y++)
            {
                var localRow = (y - region.Top) * scanWidth;
                for (var x = region.Left; x <= region.Right; x++)
                {
                    ReadPixel(pixels, stride, x, y, out var red, out var green, out var blue);
                    badgeMask[localRow + x - region.Left] = IsBadgeColor(red, green, blue, kind);
                }
            }

            var candidates = new List<BadgeBox>(4);
            var minHeight = kind == ClientKind.WhatsApp
                ? Math.Max(8, (int)Math.Round(12 * dpiScale))
                : Math.Max(7, ScaleBadgeCoordinate(7, dpiScale));
            var maxHeight = kind == ClientKind.WhatsApp
                ? Math.Max(minHeight, (int)Math.Round(58 * dpiScale))
                : Math.Max(minHeight, ScaleBadgeCoordinate(53, dpiScale));
            var maxWidth = kind == ClientKind.WhatsApp
                ? Math.Max(minHeight, (int)Math.Round(120 * dpiScale))
                : Math.Max(minHeight, ScaleBadgeCoordinate(102, dpiScale));
            var stack = new Stack<int>(64);

            for (var localY = 0; localY < scanHeight; localY++)
            {
                for (var localX = 0; localX < scanWidth; localX++)
                {
                    var start = localY * scanWidth + localX;
                    if (visited[start] || !badgeMask[start])
                    {
                        continue;
                    }

                    stack.Clear();
                    stack.Push(start);
                    visited[start] = true;
                var minX = localX;
                var maxX = localX;
                var minY = localY;
                var maxY = localY;
                var count = 0;

                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    var currentY = current / scanWidth;
                    var currentX = current % scanWidth;
                    count++;
                    minX = Math.Min(minX, currentX);
                    maxX = Math.Max(maxX, currentX);
                    minY = Math.Min(minY, currentY);
                    maxY = Math.Max(maxY, currentY);

                    for (var offsetY = -1; offsetY <= 1; offsetY++)
                    {
                        for (var offsetX = -1; offsetX <= 1; offsetX++)
                        {
                            if (offsetX == 0 && offsetY == 0)
                            {
                                continue;
                            }

                            var nextX = currentX + offsetX;
                            var nextY = currentY + offsetY;
                            if (nextX < 0 || nextX >= scanWidth || nextY < 0 || nextY >= scanHeight)
                            {
                                continue;
                            }

                            var next = nextY * scanWidth + nextX;
                            if (!visited[next] && badgeMask[next])
                            {
                                visited[next] = true;
                                stack.Push(next);
                            }
                        }
                    }
                }

                var candidateWidth = maxX - minX + 1;
                var candidateHeight = maxY - minY + 1;
                var aspect = (double)candidateWidth / candidateHeight;
                var fill = (double)count / (candidateWidth * candidateHeight);
                if (candidateHeight >= minHeight
                    && candidateHeight <= maxHeight
                    && candidateWidth <= maxWidth
                    && aspect is >= 0.65 and <= 3.20
                    && fill >= 0.30)
                {
                    candidates.Add(new BadgeBox(
                        region.Left + minX,
                        region.Top + minY,
                        candidateWidth,
                        candidateHeight,
                        count,
                        fill));
                }
            }
        }

            return candidates;
        }
        finally
        {
            System.Buffers.ArrayPool<bool>.Shared.Return(badgeMask, clearArray: true);
            System.Buffers.ArrayPool<bool>.Shared.Return(visited, clearArray: true);
        }
    }

    private static BadgeBox? SelectWeChatNavigationBadge(IReadOnlyList<BadgeBox> candidates,
        byte[] pixels, int stride, RelativeRegion region, double dpiScale, Action<string>? trace)
    {
        // A numeric badge may extend past the rail, but its left edge must
        // still begin on it. In flat themes use a bounded, DPI-scaled lane.
        var maxLeft = ScaleBadgeCoordinate(83, dpiScale);
        var railEdge = DetectWeChatRailEdge(pixels, stride, region, dpiScale);
        if (railEdge is { } edge)
            maxLeft = Math.Min(maxLeft, edge + ScaleBadgeCoordinate(3, dpiScale));
        trace?.Invoke($"wechat-rail-edge={railEdge};badge-max-left={maxLeft}");

        var allowed = candidates.Where(candidate => candidate.Left <= maxLeft).ToArray();
        if (allowed.Length == 0) return null;
        var leftmost = allowed.Min(candidate => candidate.Left);
        return allowed.Where(candidate => candidate.Left - leftmost <= ScaleBadgeCoordinate(6, dpiScale))
            .OrderByDescending(ScoreCandidate)
            .Select(candidate => (BadgeBox?)candidate)
            .FirstOrDefault();
    }

    private static int? DetectWeChatRailEdge(byte[] pixels, int stride,
        RelativeRegion region, double dpiScale)
    {
        var offset = Math.Max(1, ScaleBadgeCoordinate(3, dpiScale));
        var xStep = Math.Max(1, ScaleBadgeCoordinate(1, dpiScale));
        var yStep = Math.Max(1, ScaleBadgeCoordinate(11, dpiScale));
        var lastX = Math.Min(region.Right - offset, ScaleBadgeCoordinate(116, dpiScale));
        var sampleCount = (region.Bottom - region.Top) / yStep + 1;
        if (sampleCount < 10) return null;

        for (var x = ScaleBadgeCoordinate(44, dpiScale); x <= lastX; x += xStep)
        {
            var lighter = 0;
            var darker = 0;
            for (var y = region.Top; y <= region.Bottom; y += yStep)
            {
                ReadPixel(pixels, stride, x - offset, y, out var lr, out var lg, out var lb);
                ReadPixel(pixels, stride, x + offset, y, out var rr, out var rg, out var rb);
                var contrast = rr + rg + rb - lr - lg - lb;
                if (contrast >= 21) lighter++;
                if (contrast <= -21) darker++;
            }
            // Icons, avatars and row highlights do not form a continuous divider.
            if (Math.Max(lighter, darker) * 5 >= sampleCount * 4)
                return x;
        }
        return null;
    }

    private static BadgeBox? SelectWhatsAppChatBadge(
        IReadOnlyList<BadgeBox> candidates,
        byte[] pixels,
        int width,
        int height,
        int stride,
        double dpiScale,
        Action<string>? trace)
    {
        // WhatsApp 的聊天入口和通话入口都可能显示相同的绿色数字角标。
        // 聊天入口左侧是实心深色按钮，而通话入口只有细线电话图标；用这一局部
        // 特征锁定聊天角标，可避免窗口变高后把通话数当作未读消息数。
        var matches = new List<(BadgeBox Badge, double DarkDensity)>();
        foreach (var candidate in candidates)
        {
            var centerX = candidate.Left + candidate.Width / 2;
            var centerY = candidate.Top + candidate.Height / 2;
            var probeLeft = centerX - (int)Math.Round(54 * dpiScale);
            var probeRight = centerX - (int)Math.Round(7 * dpiScale);
            var probeTop = centerY - (int)Math.Round(15 * dpiScale);
            var probeBottom = centerY + (int)Math.Round(27 * dpiScale);
            var density = MeasureDarkDensity(
                pixels,
                width,
                height,
                stride,
                probeLeft,
                probeTop,
                probeRight,
                probeBottom);
            trace?.Invoke(
                $"whatsapp candidate=({candidate.Left},{candidate.Top},{candidate.Width},{candidate.Height}), " +
                $"chat-icon-density={density:F3}");
            if (density >= 0.10)
            {
                matches.Add((candidate, density));
            }
        }

        return matches
            .OrderByDescending(match => match.DarkDensity)
            .ThenBy(match => match.Badge.Top)
            .ThenByDescending(match => ScoreCandidate(match.Badge))
            .Select(match => (BadgeBox?)match.Badge)
            .FirstOrDefault();
    }

    private static double MeasureDarkDensity(
        byte[] pixels,
        int width,
        int height,
        int stride,
        int left,
        int top,
        int right,
        int bottom)
    {
        left = Math.Clamp(left, 0, width - 1);
        right = Math.Clamp(right, 0, width - 1);
        top = Math.Clamp(top, 0, height - 1);
        bottom = Math.Clamp(bottom, 0, height - 1);
        if (right < left || bottom < top)
        {
            return 0;
        }

        var dark = 0;
        var total = (right - left + 1) * (bottom - top + 1);
        for (var y = top; y <= bottom; y++)
        {
            for (var x = left; x <= right; x++)
            {
                ReadPixel(pixels, stride, x, y, out var red, out var green, out var blue);
                if (red <= 105 && green <= 105 && blue <= 105)
                {
                    dark++;
                }
            }
        }

        return total > 0 ? (double)dark / total : 0;
    }

    private static double ScoreCandidate(BadgeBox badge)
    {
        var idealAspect = badge.Width > badge.Height ? 1.45 : 1.0;
        var aspectPenalty = Math.Abs((double)badge.Width / badge.Height - idealAspect);
        return badge.PixelCount + badge.FillRatio * 80 - aspectPenalty * 12;
    }

    private static bool IsNarrowWhatsAppOne(CharacterBox character, BadgeBox badge)
    {
        var glyphWidth = character.Right - character.Left + 1;
        var glyphHeight = character.Bottom - character.Top + 1;
        return glyphWidth <= Math.Max(3, (int)Math.Round(badge.Width * 0.16))
               && glyphHeight >= Math.Max(6, (int)Math.Round(badge.Height * 0.24));
    }

    private static bool[] ExtractDigitMask(
        byte[] pixels,
        int width,
        int height,
        int stride,
        BadgeBox badge,
        ClientKind kind)
    {
        var mask = new bool[badge.Width * badge.Height];
        for (var localY = 0; localY < badge.Height; localY++)
        {
            var y = badge.Top + localY;
            var left = -1;
            var right = -1;

            // 先找这一行角标颜色的左右边界，再只在边界内部寻找白色笔画。
            // 这样可排除圆角外侧原窗口本身的白色背景。
            for (var localX = 0; localX < badge.Width; localX++)
            {
                var x = badge.Left + localX;
                if (x < 0 || x >= width || y < 0 || y >= height)
                {
                    continue;
                }

                ReadPixel(pixels, stride, x, y, out var red, out var green, out var blue);
                if (!IsBadgeColor(red, green, blue, kind))
                {
                    continue;
                }

                left = left < 0 ? localX : left;
                right = localX;
            }

            if (left < 0 || right - left < 2)
            {
                continue;
            }

            for (var localX = left + 1; localX < right; localX++)
            {
                if (!IsInsideBadgeInterior(localX, localY, badge.Width, badge.Height))
                {
                    continue;
                }

                ReadPixel(pixels, stride, badge.Left + localX, y, out var red, out var green, out var blue);
                var minimum = Math.Min(red, Math.Min(green, blue));
                var maximum = Math.Max(red, Math.Max(green, blue));
                if (minimum >= 185 && maximum - minimum <= 45)
                {
                    mask[localY * badge.Width + localX] = true;
                }
            }
        }

        return mask;
    }

    private static bool IsInsideBadgeInterior(int x, int y, int width, int height)
    {
        var padding = Math.Max(1.5, height * 0.06);
        if (y < padding || y > height - 1 - padding)
        {
            return false;
        }

        var radius = Math.Min(width, height) / 2.0;
        var centerY = (height - 1) / 2.0;
        var leftCenterX = radius - 0.5;
        var rightCenterX = width - radius - 0.5;
        var innerRadius = Math.Max(1, radius - padding);
        if (x >= leftCenterX && x <= rightCenterX)
        {
            return true;
        }

        var centerX = x < leftCenterX ? leftCenterX : rightCenterX;
        var deltaX = x - centerX;
        var deltaY = y - centerY;
        return deltaX * deltaX + deltaY * deltaY <= innerRadius * innerRadius;
    }

    private static List<CharacterBox> FindCharacterSegments(bool[] mask, int width, int height)
    {
        var minimumColumnPixels = Math.Max(1, height / 12);
        Span<int> columns = width <= 256 ? stackalloc int[width] : new int[width];
        columns.Clear();
        for (var x = 0; x < width; x++)
        {
            for (var y = 0; y < height; y++)
            {
                if (mask[y * width + x])
                {
                    columns[x]++;
                }
            }
        }

        var result = new List<CharacterBox>(3);
        var start = -1;
        for (var x = 0; x <= width; x++)
        {
            var occupied = x < width && columns[x] >= minimumColumnPixels;
            if (occupied && start < 0)
            {
                start = x;
            }
            else if (!occupied && start >= 0)
            {
                var end = x - 1;
                if (end - start + 1 >= 2)
                {
                    var top = height;
                    var bottom = -1;
                    for (var segmentX = start; segmentX <= end; segmentX++)
                    {
                        for (var y = 0; y < height; y++)
                        {
                            if (!mask[y * width + segmentX])
                            {
                                continue;
                            }

                            top = Math.Min(top, y);
                            bottom = Math.Max(bottom, y);
                        }
                    }

                    if (bottom >= top)
                    {
                        result.Add(new CharacterBox(start, top, end, bottom));
                    }
                }

                start = -1;
            }
        }

        return result;
    }

    private static bool[] NormalizeMask(bool[] source, int sourceWidth, int sourceHeight, CharacterBox box)
    {
        var result = new bool[NormalizedWidth * NormalizedHeight];
        var glyphWidth = box.Right - box.Left + 1;
        var glyphHeight = box.Bottom - box.Top + 1;
        var scale = Math.Min(
            (double)(NormalizedWidth - 2) / glyphWidth,
            (double)(NormalizedHeight - 2) / glyphHeight);
        var targetWidth = Math.Max(1, (int)Math.Round(glyphWidth * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(glyphHeight * scale));
        var offsetX = (NormalizedWidth - targetWidth) / 2;
        var offsetY = (NormalizedHeight - targetHeight) / 2;

        for (var targetY = 0; targetY < targetHeight; targetY++)
        {
            var sourceY = box.Top + Math.Min(glyphHeight - 1, targetY * glyphHeight / targetHeight);
            for (var targetX = 0; targetX < targetWidth; targetX++)
            {
                var sourceX = box.Left + Math.Min(glyphWidth - 1, targetX * glyphWidth / targetWidth);
                if (sourceY >= 0 && sourceY < sourceHeight
                    && sourceX >= 0 && sourceX < sourceWidth
                    && source[sourceY * sourceWidth + sourceX])
                {
                    result[(offsetY + targetY) * NormalizedWidth + offsetX + targetX] = true;
                }
            }
        }

        return result;
    }

    private static CharacterMatch RecognizeCharacter(bool[] observed)
    {
        var observedDilated = Dilate(observed);
        Span<ulong> observedBits = stackalloc ulong[PackedWordCount];
        Span<ulong> observedDilatedBits = stackalloc ulong[PackedWordCount];
        var observedCount = PackWords(observed, observedBits);
        PackWords(observedDilated, observedDilatedBits);
        if (observedCount == 0)
        {
            return new CharacterMatch('\0', 0, 0);
        }

        var bestChar = '\0';
        var bestScore = -1.0;
        var secondScore = 0.0;
        foreach (var pair in Templates.Value)
        {
            var templates = pair.Value;
            var charBest = 0.0;
            for (var i = 0; i < templates.Length; i++)
            {
                var score = Compare(observedBits, observedDilatedBits, observedCount, templates[i]);
                if (score > charBest) charBest = score;
            }

            if (charBest > bestScore)
            {
                secondScore = bestScore > 0 ? bestScore : 0;
                bestScore = charBest;
                bestChar = pair.Key;
            }
            else if (charBest > secondScore)
            {
                secondScore = charBest;
            }
        }

        if (bestScore < 0.52)
        {
            return new CharacterMatch('\0', bestScore > 0 ? bestScore : 0, 0);
        }

        return new CharacterMatch(bestChar, bestScore, bestScore - secondScore);
    }

    private static double Compare(
        ReadOnlySpan<ulong> observedBits,
        ReadOnlySpan<ulong> observedDilatedBits,
        int observedCount,
        GlyphTemplate template)
    {
        if (template.ForegroundCount == 0)
        {
            return 0;
        }

        var observedMatches = 0;
        var templateMatches = 0;
        var templateMask = template.MaskBits;
        var templateDilated = template.DilatedBits;
        for (var w = 0; w < PackedWordCount; w++)
        {
            observedMatches += BitOperations.PopCount(observedBits[w] & templateDilated[w]);
            templateMatches += BitOperations.PopCount(templateMask[w] & observedDilatedBits[w]);
        }

        var precision = (double)observedMatches / observedCount;
        var recall = (double)templateMatches / template.ForegroundCount;
        return precision + recall <= double.Epsilon
            ? 0
            : 2 * precision * recall / (precision + recall);
    }

    private static IReadOnlyDictionary<char, GlyphTemplate[]> CreateTemplates()
    {
        var result = "0123456789+".ToDictionary(character => character, _ => new List<GlyphTemplate>());
        var families = new[] { "Microsoft YaHei UI", "Segoe UI", "Arial" };
        var styles = new[] { FontStyle.Regular, FontStyle.Bold };
        var sizes = new[] { 18f, 20f, 22f, 24f, 26f, 28f, 30f };

        foreach (var familyName in families)
        {
            FontFamily? family = null;
            try
            {
                family = new FontFamily(familyName);
                foreach (var style in styles)
                {
                    if (!family.IsStyleAvailable(style))
                    {
                        continue;
                    }

                    foreach (var size in sizes)
                    {
                        using var font = new Font(family, size, style, GraphicsUnit.Pixel);
                        foreach (var character in result.Keys.ToArray())
                        {
                            var template = RenderTemplate(character, font);
                            if (template.HasValue)
                            {
                                result[character].Add(template.Value);
                            }
                        }
                    }
                }
            }
            catch
            {
                // 某个字体在精简系统中不存在时继续使用其余字体。
            }
            finally
            {
                family?.Dispose();
            }
        }

        return result.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.DistinctBy(template => string.Join(',', template.MaskBits)).ToArray());
    }

    private static GlyphTemplate? RenderTemplate(char character, Font font)
    {
        using var bitmap = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Black);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var brush = new SolidBrush(Color.White);
            using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
            format.FormatFlags |= StringFormatFlags.NoClip;
            graphics.DrawString(character.ToString(), font, brush, new PointF(3, 0), format);
        }

        var bitmapWidth = bitmap.Width;
        var bitmapHeight = bitmap.Height;
        var rawPixels = new byte[bitmapWidth * bitmapHeight * 4];
        var locked = bitmap.LockBits(
            new Rectangle(0, 0, bitmapWidth, bitmapHeight),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            var rowBytes = bitmapWidth * 4;
            for (var y = 0; y < bitmapHeight; y++)
            {
                Marshal.Copy(IntPtr.Add(locked.Scan0, y * locked.Stride), rawPixels, y * rowBytes, rowBytes);
            }
        }
        finally
        {
            bitmap.UnlockBits(locked);
        }

        var left = bitmapWidth;
        var top = bitmapHeight;
        var right = -1;
        var bottom = -1;
        for (var y = 0; y < bitmapHeight; y++)
        {
            var rowOffset = y * bitmapWidth * 4;
            for (var x = 0; x < bitmapWidth; x++)
            {
                // Format32bppArgb stores bytes in B, G, R, A order on little-endian Windows.
                if (rawPixels[rowOffset + x * 4 + 2] < 100)
                {
                    continue;
                }

                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
            }
        }

        if (right < left || bottom < top)
        {
            return null;
        }

        var sourceWidth = right - left + 1;
        var sourceHeight = bottom - top + 1;
        var source = new bool[sourceWidth * sourceHeight];
        for (var y = 0; y < sourceHeight; y++)
        {
            var rowOffset = (top + y) * bitmapWidth * 4;
            for (var x = 0; x < sourceWidth; x++)
            {
                source[y * sourceWidth + x] = rawPixels[rowOffset + (left + x) * 4 + 2] >= 100;
            }
        }

        var normalized = NormalizeMask(
            source,
            sourceWidth,
            sourceHeight,
            new CharacterBox(0, 0, sourceWidth - 1, sourceHeight - 1));
        var maskBits = new ulong[PackedWordCount];
        var dilatedBits = new ulong[PackedWordCount];
        var foregroundCount = PackWords(normalized, maskBits);
        PackWords(Dilate(normalized), dilatedBits);
        return new GlyphTemplate(maskBits, dilatedBits, foregroundCount);
    }

    private static bool[] Dilate(bool[] source)
    {
        var result = new bool[source.Length];
        for (var y = 0; y < NormalizedHeight; y++)
        {
            for (var x = 0; x < NormalizedWidth; x++)
            {
                if (!source[y * NormalizedWidth + x])
                {
                    continue;
                }

                for (var offsetY = -1; offsetY <= 1; offsetY++)
                {
                    for (var offsetX = -1; offsetX <= 1; offsetX++)
                    {
                        var targetX = x + offsetX;
                        var targetY = y + offsetY;
                        if (targetX >= 0 && targetX < NormalizedWidth
                            && targetY >= 0 && targetY < NormalizedHeight)
                        {
                            result[targetY * NormalizedWidth + targetX] = true;
                        }
                    }
                }
            }
        }

        return result;
    }

    private static int PackWords(bool[] values, Span<ulong> destination)
    {
        destination.Clear();
        var count = 0;
        for (var index = 0; index < values.Length; index++)
        {
            if (values[index])
            {
                destination[index >> 6] |= 1UL << (index & 63);
                count++;
            }
        }

        return count;
    }

    private static bool IsBadgeColor(byte red, byte green, byte blue, ClientKind kind)
    {
        return kind == ClientKind.WeChat
            ? red >= 175 && red - green >= 55 && red - blue >= 35
            : green >= 130 && green - red >= 30 && green - blue >= 10;
    }

    private static void ReadPixel(
        byte[] pixels,
        int stride,
        int x,
        int y,
        out byte red,
        out byte green,
        out byte blue)
    {
        var offset = y * stride + x * 4;
        blue = pixels[offset];
        green = pixels[offset + 1];
        red = pixels[offset + 2];
    }

    private readonly record struct RelativeRegion(int Left, int Top, int Right, int Bottom)
    {
        internal static RelativeRegion CreateLogicalPixels(
            int width,
            int height,
            double dpiScale,
            double left,
            double right,
            double top,
            double bottom)
        {
            return new RelativeRegion(
                Math.Clamp((int)Math.Round(left * dpiScale), 0, width - 1),
                Math.Clamp((int)Math.Round(top * dpiScale), 0, height - 1),
                Math.Clamp((int)Math.Round(right * dpiScale), 0, width - 1),
                Math.Clamp((int)Math.Round(bottom * dpiScale), 0, height - 1));
        }
    }

    private readonly record struct BadgeBox(
        int Left,
        int Top,
        int Width,
        int Height,
        int PixelCount,
        double FillRatio);

    private readonly record struct CharacterBox(int Left, int Top, int Right, int Bottom);
    private readonly record struct CharacterMatch(char Character, double Score, double Margin);
    private readonly record struct GlyphTemplate(ulong[] MaskBits, ulong[] DilatedBits, int ForegroundCount);
}

internal readonly record struct BadgeResult(
    bool HasAlert,
    int Number,
    BadgeConfidenceLevel Confidence)
{
    internal static BadgeResult NoBadge => new(false, 0, BadgeConfidenceLevel.NoBadge);
    internal static BadgeResult Dot => new(true, 0, BadgeConfidenceLevel.Medium);
}

internal enum BadgeConfidenceLevel
{
    NoBadge,
    High,
    Medium,
}
