using System.Windows;
using System.Windows.Threading;
using JuChuang.Models;
using JuChuang.Services;

namespace JuChuang;

/// <summary>
/// 未读消息角标轮询：
/// 1) Shell/WinEvent 活动触发时立即检测对应账号
/// 2) 前台每 4 秒复查所有账号；后台每轮复查一个已接入账号
/// 3) 清零和未查看微信账号的数字变化需要连续两次确认
/// </summary>
public partial class MainWindow
{
    // Backstop accounts that do not raise a usable shell/window activity event.
    private static readonly TimeSpan BadgePollInterval = TimeSpan.FromMilliseconds(4000);
    private static readonly TimeSpan BadgeConfirmationDelay = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan BadgeConfirmationMinGap = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan BadgeConfirmationWindow = TimeSpan.FromSeconds(10);

    private void ResetAccountBadgeAndNotificationState(ClientWindowEntry entry)
    {
        _badgeStableState.Remove(entry);
        _queuedImmediateBadgeScans.Remove(entry);
        _pendingBadgeRechecks.Remove(entry);
        _recentBadgeScans.Remove(entry);
        entry.AlertDisplayMode = AlertDisplayMode.None;
        entry.MessageAlertCount = 0;
        DismissAccountToast(entry);
        UpdateTaskbarUnreadOverlay();
    }

    private DispatcherTimer? _badgePollTimer;
    private readonly BadgeDetector _badgeDetector = new();
    private int _badgeScanInProgress; // 0 = 空闲，1 = 扫描中（防止重入）
    private readonly HashSet<ClientWindowEntry> _queuedImmediateBadgeScans = [];
    private bool _foregroundCalibrationPending;
    private int _backgroundBadgeCursor;
    private readonly HashSet<ClientWindowEntry> _pendingBadgeRechecks = [];
    private readonly Dictionary<ClientWindowEntry, (IntPtr Handle, int ProcessId, int Generation, DateTime Utc)>
        _recentBadgeScans = [];

    // 每个账号的"上一次稳定结果"（用于"连续两次一致才更新"的状态同步）
    private readonly Dictionary<ClientWindowEntry, BadgeStableState> _badgeStableState = new();

    private void StartBadgePolling()
    {
        if (_badgePollTimer is not null)
        {
            return;
        }

        _badgePollTimer = new DispatcherTimer { Interval = BadgePollInterval };
        _badgePollTimer.Tick += BadgePollTimer_Tick;
        _badgePollTimer.Start();
        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => BadgePollTimer_Tick(null, EventArgs.Empty)));
    }

    private void StopBadgePolling()
    {
        if (_badgePollTimer is not null)
        {
            _badgePollTimer.Stop();
            _badgePollTimer.Tick -= BadgePollTimer_Tick;
            _badgePollTimer = null;
        }
        _queuedImmediateBadgeScans.Clear();
        _pendingBadgeRechecks.Clear();
        _recentBadgeScans.Clear();
        _badgeStableState.Clear();
        _foregroundCalibrationPending = false;
    }

    /// <summary>
    /// JNest重新回到前台时补做一次全量校准。后台只逐个复查客户端，
    /// 避免集中 PrintWindow(PW_RENDERFULLCONTENT) 打断 GPU 合成。
    /// </summary>
    private void TriggerForegroundBadgeCalibration()
    {
        if (_isClosing || _isPreviewMode || _badgePollTimer is null)
        {
            return;
        }

        _foregroundCalibrationPending = true;
        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => BadgePollTimer_Tick(null, EventArgs.Empty)));
    }

    /// <summary>
    /// 活动事件本身不代表未读；单账号扫描确认角标新增后才提醒。
    /// </summary>
    private void TriggerImmediateBadgeScan(ClientWindowEntry entry)
    {
        if (_isClosing || _isPreviewMode || entry is null || entry.Handle == IntPtr.Zero)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _badgeScanInProgress, 1, 0) != 0)
        {
            // 定时校准正在截图时不能丢掉 Shell 事件；扫描结束后立即补做。
            _queuedImmediateBadgeScans.Add(entry);
            return;
        }
        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(async () =>
            {
                try
                {
                    await ScanSingleAsync(entry);
                }
                catch (Exception exception)
                {
                    ReportBackgroundFailure("ImmediateBadgeScan", exception);
                }
                finally
                {
                    Interlocked.Exchange(ref _badgeScanInProgress, 0);
                    DrainQueuedImmediateBadgeScan();
                    SchedulePendingForegroundCalibration();
                }
            }));
    }

    private async void BadgePollTimer_Tick(object? sender, EventArgs e)
    {
        if (_isClosing || _isPreviewMode)
        {
            return;
        }

        // PrintWindow 可阻塞客户端渲染。后台只轮流检查一个客户端窗口；
        // 全量校准仍等 JNest 回到前台后再做。
        var managerForeground = WindowHost.IsManagerContextForeground;
        if (!managerForeground) _foregroundCalibrationPending = true;

        if (Interlocked.CompareExchange(ref _badgeScanInProgress, 1, 0) != 0)
        {
            _foregroundCalibrationPending = true;
            return;
        }

        try
        {
            if (managerForeground) _foregroundCalibrationPending = false;
            foreach (var stale in _recentBadgeScans.Keys.Where(entry => !Entries.Contains(entry)).ToArray())
                _recentBadgeScans.Remove(stale);
            var targets = Entries
                .Where(entry => entry.IsAttached && entry.Handle != IntPtr.Zero
                    && entry.SessionState == ClientSessionState.Main)
                .ToArray();

            if (targets.Length == 0)
            {
                return;
            }

            // Space out fallback captures across all attached accounts.
            _backgroundBadgeCursor %= targets.Length;
            var selected = managerForeground
                ? targets
                : new[] { targets[_backgroundBadgeCursor] };
            if (!managerForeground) _backgroundBadgeCursor++;
            foreach (var entry in selected)
            {
                if (!NativeMethods.IsWindow(entry.Handle)) continue;
                // An event scan just captured this exact account. Foreground
                // calibration may wait for the next tick instead of rendering
                // the same native window again immediately.
                if (managerForeground
                    && _recentBadgeScans.TryGetValue(entry, out var recent)
                    && recent.Handle == entry.Handle
                    && recent.ProcessId == entry.ProcessId
                    && recent.Generation == entry.AccountGeneration
                    && DateTime.UtcNow - recent.Utc < TimeSpan.FromSeconds(2)) continue;
                await ScanSingleAsync(entry);
                if (_queuedImmediateBadgeScans.Count > 0)
                {
                    _foregroundCalibrationPending |= managerForeground;
                    break;
                }
            }
        }
        catch (Exception exception)
        {
            ReportBackgroundFailure(nameof(BadgePollTimer_Tick), exception);
        }
        finally
        {
            Interlocked.Exchange(ref _badgeScanInProgress, 0);
            DrainQueuedImmediateBadgeScan();
            SchedulePendingForegroundCalibration();
        }
    }

    private void SchedulePendingForegroundCalibration()
    {
        if (!_foregroundCalibrationPending
            || !WindowHost.IsManagerContextForeground
            || Volatile.Read(ref _badgeScanInProgress) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => BadgePollTimer_Tick(null, EventArgs.Empty)));
    }

    private void DrainQueuedImmediateBadgeScan()
    {
        while (!_isClosing && _queuedImmediateBadgeScans.Count > 0)
        {
            var entry = _queuedImmediateBadgeScans.First();
            _queuedImmediateBadgeScans.Remove(entry);
            if (!Entries.Contains(entry) || !NativeMethods.IsWindow(entry.Handle)) continue;
            TriggerImmediateBadgeScan(entry);
            return;
        }
    }

    private void RequestSelectedBadgeCalibration(ClientWindowEntry entry)
    {
        if (_isClosing || _isPreviewMode || _badgePollTimer is null || !Entries.Contains(entry)
            || !entry.IsAttached || !NativeMethods.IsWindow(entry.Handle)) return;
        TriggerImmediateBadgeScan(entry);
    }

    private void InvalidateBadgeObservation(ClientWindowEntry entry)
    {
        entry.BadgeObservationVersion++;
        _recentBadgeScans.Remove(entry);
        DiscardPendingBadgeObservation(entry);
    }

    private void DiscardPendingBadgeObservation(ClientWindowEntry entry)
    {
        if (_badgeStableState.TryGetValue(entry, out var stable))
            stable.Pending = null;
    }

    private void ScheduleBadgeConfirmation(ClientWindowEntry entry, BadgeStableState state, DateTime now)
    {
        if (_badgePollTimer is null || !_pendingBadgeRechecks.Add(entry)) return;
        // Respect the 2-second rate limit without dropping pending confirmations.
        var delay = BadgeConfirmationDelay;
        if (now < state.NextQuickCheckUtc)
        {
            var waitUntilAllowed = state.NextQuickCheckUtc - now;
            if (waitUntilAllowed > delay) delay = waitUntilAllowed;
        }
        state.NextQuickCheckUtc = now + delay + TimeSpan.FromSeconds(2);
        var handle = entry.Handle;
        var processId = entry.ProcessId;
        var generation = entry.AccountGeneration;
        var observationVersion = entry.BadgeObservationVersion;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            try
            {
                await Task.Delay(delay);
                if (_isClosing || !Entries.Contains(entry) || !entry.IsAttached
                    || entry.Handle != handle || entry.ProcessId != processId
                    || entry.AccountGeneration != generation
                    || entry.BadgeObservationVersion != observationVersion
                    || state.Pending is null) return;
                TriggerImmediateBadgeScan(entry);
            }
            catch (Exception exception)
            {
                ReportBackgroundFailure(nameof(ScheduleBadgeConfirmation), exception);
            }
            finally
            {
                _pendingBadgeRechecks.Remove(entry);
            }
        }));
    }

    /// <summary>
    /// 对单个账号截图 + 识别 + 更新 UI。
    /// 失败截图不参与未读变化确认。
    /// </summary>
    private async Task ScanSingleAsync(ClientWindowEntry entry)
    {
        if (entry.SessionState != ClientSessionState.Main
            || !WindowBelongsToProcess(entry.Handle, entry.ProcessId) || IsProcessExiting(entry.ProcessId)) return;

        RefreshViewedBadgeEntry();
        var scannedHandle = entry.Handle;
        var scannedProcessId = entry.ProcessId;
        var scannedGeneration = entry.AccountGeneration;
        var scannedExitVersion = GetProcessExitVersion(scannedProcessId);
        var observationVersion = entry.BadgeObservationVersion;

        var capture = await _badgeDetector.DetectAsync(
            scannedHandle, entry.Kind, scannedProcessId, entry.ProcessStartUtcTicks ?? 0);

        // 截图期间账号可能退出、重新登录或重建 HWND。旧结果绝不能写入新账号。
        if (_isClosing || IsProcessExiting(scannedProcessId)
            || !Entries.Contains(entry) || entry.Handle != scannedHandle
            || entry.SessionState != ClientSessionState.Main
            || entry.ProcessId != scannedProcessId
            || entry.AccountGeneration != scannedGeneration
            || GetProcessExitVersion(scannedProcessId) != scannedExitVersion
            || !WindowBelongsToProcess(scannedHandle, scannedProcessId)) return;

        if (capture.Status == BadgeCaptureStatus.Skipped) return;

        var result = capture.Result;
        RefreshViewedBadgeEntry();
        if (result is null)
        {
            if (entry.BadgeObservationVersion == observationVersion)
                DiscardPendingBadgeObservation(entry);
            if (capture.Status == BadgeCaptureStatus.Degraded)
            {
                DiagnosticLogService.WriteActivityEvent("badge-scan-degraded", scannedProcessId);
                ShowTemporaryStatus("角标检测暂不可用", TimeSpan.FromSeconds(5));
            }
            else if (capture.Status == BadgeCaptureStatus.Unavailable)
                DiagnosticLogService.WriteActivityEvent("badge-scan-unavailable", scannedProcessId);
            return;
        }

        if (TryApplyBadgeObservation(entry, result.Value, observationVersion, DateTime.UtcNow, capture.Diagnostic))
        {
            _recentBadgeScans[entry] = (scannedHandle, scannedProcessId,
                scannedGeneration, DateTime.UtcNow);
        }
        else
        {
            TriggerImmediateBadgeScan(entry);
        }
    }

    private bool TryApplyBadgeObservation(
        ClientWindowEntry entry, BadgeResult detection, long observationVersion,
        DateTime observedUtc, string? diagnostic)
    {
        // A capture that spans a viewing or account transition must not consume
        // the unread edge. A new capture can still recognize a subsequent message.
        if (entry.BadgeObservationVersion != observationVersion) return false;
        if (!_badgeStableState.TryGetValue(entry, out var stable))
        {
            stable = new BadgeStableState();
            _badgeStableState[entry] = stable;
        }

        // Diagnostic opt-in: report only count transitions and badge coordinates,
        // never full window pixels, account identifiers or chat content.
        if (diagnostic is { Length: > 0 }
            && (!stable.Stable.HasValue || !IsResultEqual(stable.Stable.Value, detection)))
        {
            var previous = stable.Stable.HasValue
                ? $"{stable.Stable.Value.Number}/{stable.Stable.Value.Confidence}"
                : "unknown";
            DiagnosticLogService.WriteActivityEvent(
                $"badge-ocr-change before={previous} after={detection.Number}/{detection.Confidence};{diagnostic}",
                entry.ProcessId);
        }

        if (BadgeAttentionPolicy.RequiresConfirmation(entry.Kind, stable.Stable,
                stable.CountedUnreadBaseline, detection, ReferenceEquals(entry, _viewedBadgeEntry)))
        {
            var gap = observedUtc - stable.PendingSince;
            if (stable.Pending != detection || gap > BadgeConfirmationWindow)
            {
                stable.Pending = detection;
                stable.PendingSince = observedUtc;
                ScheduleBadgeConfirmation(entry, stable, observedUtc);
                return true;
            }
            // Back-to-back shell events may return the same unpainted frame.
            if (gap < BadgeConfirmationMinGap) return true;
        }

        var shouldNotify = entry.Kind == ClientKind.WeChat
            ? BadgeAttentionPolicy.ObserveCountedUnread(ref stable.CountedUnreadBaseline, detection)
            : BadgeAttentionPolicy.IsNewUnread(stable.Stable, detection);
        var shouldToast = shouldNotify;
        if (detection.Confidence == BadgeConfidenceLevel.NoBadge)
            stable.CountedUnreadBaseline = 0;

        stable.Stable = detection;
        stable.Pending = null;
        ApplyDetection(entry, detection);
        if (shouldNotify || shouldToast)
        {
            DiagnosticLogService.WriteActivityEvent("badge-new-unread-confirmed", entry.ProcessId);
            NotifyAccountAttention(entry, shouldNotify, shouldToast);
        }
        return true;
    }

    /// <summary>
    /// 把识别结果映射到 entry 的可绑定属性：
    /// - NoBadge：无未读，隐藏角标
    /// - High：显示数字（MessageAlertCount = detection.Number）
    /// - Medium：WhatsApp 显示红点（数字=0）；微信抑制非聊天红点误报，显示为空（AlertDisplayMode.None）
    /// </summary>
    private void ApplyDetection(ClientWindowEntry entry, BadgeResult detection)
    {
        if (detection.Confidence == BadgeConfidenceLevel.NoBadge && _lastAccountToast.ContainsKey(entry))
            DismissAccountToast(entry);

        if (entry.PendingClearAfterDetection)
        {
            // 用户刚刚点击了账号：角标已经消失则清零；如果客户端仍显示未读，
            // 取消等待状态并继续同步真实数字，不能把结果永久拦截。
            if (detection.Confidence == BadgeConfidenceLevel.NoBadge)
            {
                entry.PendingClearAfterDetection = false;
                entry.MessageAlertCount = 0;
                entry.AlertDisplayMode = AlertDisplayMode.None;
                UpdateTaskbarUnreadOverlay();
                return;
            }

            entry.PendingClearAfterDetection = false;
        }

        switch (detection.Confidence)
        {
            case BadgeConfidenceLevel.High:
                entry.MessageAlertCount = Math.Clamp(detection.Number, 1, 100);
                entry.AlertDisplayMode = AlertDisplayMode.Count;
                break;
            case BadgeConfidenceLevel.Medium:
                // WeChat navigation rail can surface non-chat red dots (e.g. Moments/Discover);
                // suppress Medium-confidence dot alerts for WeChat to avoid false-positive unread noise,
                // while retaining Dot display for WhatsApp (R9).
                entry.MessageAlertCount = 0;
                entry.AlertDisplayMode = entry.Kind == ClientKind.WeChat
                    ? AlertDisplayMode.None
                    : AlertDisplayMode.Dot;
                break;
            default:
                entry.MessageAlertCount = 0;
                entry.AlertDisplayMode = AlertDisplayMode.None;
                break;
        }
        UpdateTaskbarUnreadOverlay();
    }

    /// <summary>比较两次识别结果是否一致（用于状态同步）。</summary>
    private static bool IsResultEqual(BadgeResult a, BadgeResult b)
    {
        return a.Confidence == b.Confidence && a.Number == b.Number;
    }

    /// <summary>单个账号的"稳定结果 + 暂定结果"状态。</summary>
    private sealed class BadgeStableState
    {
        public BadgeResult? Stable;
        public int? CountedUnreadBaseline;
        public BadgeResult? Pending;
        public DateTime PendingSince;
        public DateTime NextQuickCheckUtc;
    }
}

