using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using JuChuang.Models;

namespace JuChuang.Services;

public sealed record WindowCandidate(
    IntPtr Handle,
    int ProcessId,
    string ProcessName,
    string WindowTitle,
    string WindowClass,
    ClientKind Kind,
    ClientWindowRole Role,
    long PixelArea,
    string? ClientVersion = null,
    long? ProcessStartUtcTicks = null);

public static class ClientWindowDiscovery
{
    internal sealed record ManagedWindowIdentity(
        int ProcessId, long ProcessStartUtcTicks, ClientWindowRole Role = ClientWindowRole.Unknown);
    private static readonly string[] WeChatProcessHints = ["wechat", "weixin"];
    private static readonly ConcurrentDictionary<int, VersionCacheEntry> VersionCache = [];

    // 进程名缓存同时校验 (PID, ProcessStartUtcTicks)，彻底消除 Windows PID 复用误判。
    private static readonly ConcurrentDictionary<int, ProcessNameCacheEntry> ProcessNameCache = [];
    private static readonly TimeSpan ProcessNameCacheLifetime = TimeSpan.FromSeconds(10);
    private const int MaximumProcessNameCacheEntries = 256;
    private const int MaximumVersionCacheEntries = 128;
    private static long _lastMetadataPruneTicks;

    public static IReadOnlyList<WindowCandidate> FindClientWindows(int? selfTestTargetProcessId = null)
        => FindClientWindowsCore(selfTestTargetProcessId, includeHiddenProcessId: null);

    internal static IReadOnlyList<WindowCandidate> FindClientWindows(
        int? selfTestTargetProcessId, IntPtr managerOwner,
        IReadOnlyDictionary<IntPtr, ManagedWindowIdentity> managedWindows,
        IntPtr secondaryManagerOwner = default)
        => FindClientWindowsCore(selfTestTargetProcessId, null, managerOwner, managedWindows, secondaryManagerOwner);

    // Explicit recovery and the manual hidden-window check may inspect invisible
    // windows for one known PID. Background discovery remains visible-only.
    public static IReadOnlyList<WindowCandidate> FindRecoverableMainWindows(int processId)
        => FindClientWindowsCore(null, processId)
            .Where(candidate => candidate.ProcessId == processId && candidate.Role == ClientWindowRole.Main)
            .ToArray();

    private static IReadOnlyList<WindowCandidate> FindClientWindowsCore(
        int? selfTestTargetProcessId, int? includeHiddenProcessId,
        IntPtr managerOwner = default,
        IReadOnlyDictionary<IntPtr, ManagedWindowIdentity>? managedWindows = null,
        IntPtr secondaryManagerOwner = default)
    {
        var candidates = new List<WindowCandidate>();
        var ownProcessId = Environment.ProcessId;
        var perScanProcesses = new Dictionary<int, (string Name, long? StartUtcTicks, string? ExecutablePath)>();

        NativeMethods.EnumWindows((handle, _) =>
        {
            try
            {
                NativeMethods.GetWindowThreadProcessId(handle, out var rawProcessId);
                var processId = unchecked((int)rawProcessId);
                if (processId <= 0 || processId == ownProcessId)
                {
                    return true;
                }
                if (!NativeMethods.IsWindowVisible(handle) && processId != includeHiddenProcessId)
                {
                    return true;
                }

                // Cheap style/owner/rect checks first so we avoid OpenProcess + GetWindowText
                // for hundreds of unrelated desktop windows and toolwindows.
                var style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64();
                if ((style & NativeMethods.WS_EX_TOOLWINDOW) != 0)
                {
                    return true;
                }

                var owner = NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER);
                ManagedWindowIdentity? identity = null;
                var ownerMatchesManager = owner != IntPtr.Zero
                    && (owner == managerOwner
                        || (secondaryManagerOwner != IntPtr.Zero && owner == secondaryManagerOwner));
                var hasManagedCandidate = ownerMatchesManager
                    && managedWindows is not null
                    && managedWindows.TryGetValue(handle, out identity)
                    && identity.ProcessId == processId;
                if (owner != IntPtr.Zero && !hasManagedCandidate)
                {
                    return true;
                }

                // Attach parks nonselected clients after initially sizing them to 1x1.
                // New-window size heuristics cannot exclude an already verified primary.
                if (!NativeMethods.GetWindowRect(handle, out var rect)
                    || (!hasManagedCandidate && (rect.Width < 280 || rect.Height < 200)))
                    return true;

                if (!perScanProcesses.TryGetValue(processId, out var procInfo))
                {
                    procInfo = TryGetProcessIdentityWithPath(processId);
                    perScanProcesses[processId] = procInfo;
                }

                var (processName, processStartUtcTicks, executablePath) = procInfo;
                var isManagedWindow = hasManagedCandidate
                    && identity is not null
                    && processStartUtcTicks == identity.ProcessStartUtcTicks;
                if (owner != IntPtr.Zero && !isManagedWindow)
                {
                    return true;
                }

                // WhatsApp Store/WebView builds can briefly expose a normal main window
                // before its title text is populated. Resolve the process first so a blank
                // title does not make an otherwise valid WhatsApp main window invisible to
                // the startup scan. WeChat keeps the stricter title requirement below.
                var title = NativeMethods.ReadWindowTitle(handle);
                var processLooksLikeWhatsApp = IsWhatsAppProcessName(processName);
                if (string.IsNullOrWhiteSpace(title) && !processLooksLikeWhatsApp)
                {
                    return true;
                }

                var windowClass = NativeMethods.ReadWindowClass(handle);
                var isForcedSelfTestTarget = selfTestTargetProcessId == processId
                    && title.Equals("聚窗窗口托管测试", StringComparison.Ordinal)
                    && windowClass.Contains("HwndWrapper", StringComparison.OrdinalIgnoreCase);
                var kind = default(ClientKind);
                if (!isForcedSelfTestTarget && !TryGetKind(processName, title, windowClass, out kind))
                {
                    return true;
                }
                if (isForcedSelfTestTarget)
                {
                    kind = ClientKind.WeChat;
                }

                var role = ResolveWindowRole(kind, title, windowClass, rect.Width, rect.Height,
                    NativeMethods.GetDpiForWindow(handle));
                if (isManagedWindow && identity is not null && identity.Role != ClientWindowRole.Unknown
                    && (rect.Width < 280 || rect.Height < 200) && role != ClientWindowRole.Login)
                    role = identity.Role; // Parking dimensions cannot establish a login-to-main transition.
                // Final TOCTOU verification before emitting candidate: ensure HWND is still live
                // and belongs to the same PID we inspected (R10).
                if (!NativeMethods.IsWindow(handle)) return true;
                NativeMethods.GetWindowThreadProcessId(handle, out var verifiedPid);
                if ((int)verifiedPid != processId) return true;

                candidates.Add(new WindowCandidate(
                    handle,
                    processId,
                    processName,
                    title.Trim(),
                    windowClass,
                    kind,
                    role,
                    (long)rect.Width * rect.Height,
                    TryReadClientVersion(processId, kind, processStartUtcTicks, executablePath),
                    processStartUtcTicks));
            }
            catch
            {
                // A process may exit while windows are being enumerated. Skip it and continue.
            }

            return true;
        }, IntPtr.Zero);

        // True SetParent + WS_CHILD hosted clients are no longer enumerated by top-level EnumWindows.
        // Re-verify already-managed child windows under the manager's HWND so 5s background scans
        // keep tracking them without false disconnects (while enforcing PID + start-time identity).
        if (managedWindows is not null && managedWindows.Count > 0
            && (managerOwner != IntPtr.Zero || secondaryManagerOwner != IntPtr.Zero))
        {
            var seen = new HashSet<IntPtr>(candidates.Select(c => c.Handle));
            foreach (var (handle, identity) in managedWindows)
            {
                if (handle == IntPtr.Zero || seen.Contains(handle) || !NativeMethods.IsWindow(handle)) continue;
                var isHostedChild = (managerOwner != IntPtr.Zero && NativeMethods.IsChild(managerOwner, handle))
                    || (secondaryManagerOwner != IntPtr.Zero && NativeMethods.IsChild(secondaryManagerOwner, handle));
                if (!isHostedChild) continue;
                try
                {
                    NativeMethods.GetWindowThreadProcessId(handle, out var rawProcessId);
                    var processId = unchecked((int)rawProcessId);
                    if (processId <= 0 || processId == ownProcessId || processId != identity.ProcessId) continue;
                    if (!NativeMethods.GetWindowRect(handle, out var rect)) continue;
                    if (!perScanProcesses.TryGetValue(processId, out var procInfo))
                    {
                        procInfo = TryGetProcessIdentityWithPath(processId);
                        perScanProcesses[processId] = procInfo;
                    }
                    var (processName, processStartUtcTicks, executablePath) = procInfo;
                    if (processStartUtcTicks != identity.ProcessStartUtcTicks) continue;
                    var title = NativeMethods.ReadWindowTitle(handle);
                    var processLooksLikeWhatsApp = IsWhatsAppProcessName(processName);
                    if (string.IsNullOrWhiteSpace(title) && !processLooksLikeWhatsApp) continue;
                    var windowClass = NativeMethods.ReadWindowClass(handle);
                    var isForcedSelfTestTarget = selfTestTargetProcessId == processId
                        && title.Equals("聚窗窗口托管测试", StringComparison.Ordinal)
                        && windowClass.Contains("HwndWrapper", StringComparison.OrdinalIgnoreCase);
                    var kind = default(ClientKind);
                    if (!isForcedSelfTestTarget && !TryGetKind(processName, title, windowClass, out kind)) continue;
                    if (isForcedSelfTestTarget) kind = ClientKind.WeChat;
                    var role = ResolveWindowRole(kind, title, windowClass, rect.Width, rect.Height,
                        NativeMethods.GetDpiForWindow(handle));
                    if (identity.Role != ClientWindowRole.Unknown
                        && (rect.Width < 280 || rect.Height < 200) && role != ClientWindowRole.Login)
                        role = identity.Role;
                    // Final TOCTOU verification before emitting candidate: ensure HWND is still live
                    // and belongs to the same PID we inspected (R10).
                    if (!NativeMethods.IsWindow(handle)) continue;
                    NativeMethods.GetWindowThreadProcessId(handle, out var verifiedChildPid);
                    if ((int)verifiedChildPid != processId) continue;

                    candidates.Add(new WindowCandidate(
                        handle,
                        processId,
                        processName,
                        title.Trim(),
                        windowClass,
                        kind,
                        role,
                        (long)rect.Width * rect.Height,
                        TryReadClientVersion(processId, kind, processStartUtcTicks, executablePath),
                        processStartUtcTicks));
                    seen.Add(handle);
                }
                catch
                {
                    // Ignore transiently closing child window.
                }
            }
        }

        var uniqueCandidates = candidates
            .GroupBy(candidate => candidate.Handle)
            .Select(group => group.First());
        var selectedCandidates = includeHiddenProcessId.HasValue
            ? uniqueCandidates
            : uniqueCandidates.GroupBy(candidate => (candidate.Kind, candidate.ProcessId))
                .Select(group =>
                {
                    var ordered = group
                        .OrderByDescending(candidate => candidate.Role == ClientWindowRole.Main)
                        .ThenByDescending(candidate => IsGenericMainTitle(candidate.WindowTitle))
                        .ThenByDescending(candidate => candidate.PixelArea)
                        .ToArray();
                    if (ordered.Length > 1)
                    {
                        DiagnosticLogService.WriteDebugEvent(
                            () => $"discovery-duplicate-pid-dropped kind={ordered[0].Kind} count={ordered.Length - 1} keptClass={ordered[0].WindowClass}",
                            ordered[0].ProcessId);
                    }
                    return ordered[0];
                });
        PruneMetadataCaches();
        return selectedCandidates
            .OrderBy(candidate => candidate.Kind)
            .ThenBy(candidate => candidate.ProcessId)
            .ToArray();
    }

    internal static bool IsSameProcessInstance(ClientWindowEntry entry, WindowCandidate candidate)
        => entry.Kind == candidate.Kind
           && entry.ProcessId == candidate.ProcessId
           && entry.ProcessStartUtcTicks is { } knownStart
           && candidate.ProcessStartUtcTicks == knownStart;

    internal static bool TryGetKind(string processName, string title, string windowClass, out ClientKind kind)
    {
        var normalizedProcess = processName.ToLowerInvariant();
        var normalizedTitle = title.ToLowerInvariant();

        // Dedicated synthetic window used by the cross-process hosting self-test.
        // Its name and title intentionally do not resemble WeChat, so a running
        // older release cannot discover and interfere with the test window.
        if ((normalizedProcess.Contains("hostselftestclient")
             || normalizedProcess.Contains("windowlocktestclientv023"))
            && normalizedTitle == "聚窗窗口托管测试"
            && windowClass.Contains("HwndWrapper", StringComparison.OrdinalIgnoreCase))
        {
            kind = ClientKind.WeChat;
            return true;
        }

        // 仅匹配已知 WhatsApp 桌面端进程名（WhatsApp.exe / WhatsApp.Root.exe / WhatsApp.Native.exe），
        // 避免任意含 whatsapp 字样的第三方工具或 PID 复用被误识别。
        if (IsWhatsAppProcessName(normalizedProcess))
        {
            kind = ClientKind.WhatsApp;
            return true;
        }

        if (WeChatProcessHints.Any(normalizedProcess.Contains)
            || normalizedTitle is "微信" or "wechat" or "weixin"
            || normalizedTitle.Contains("微信"))
        {
            if (IsAuxiliaryWeChatTitle(normalizedTitle))
            {
                kind = default;
                return false;
            }

            // WeChat 4.x uses a Qt QWindowIcon class for its account window. Its built-in
            // browser uses Chrome_WidgetWin_0 and often keeps the generic title "微信";
            // requiring both signals prevents links from becoming account entries.
            var isKnownMainClass = windowClass.Contains("QWindowIcon", StringComparison.OrdinalIgnoreCase);
            if (!isKnownMainClass || !IsPrimaryWeChatTitle(title))
            {
                kind = default;
                return false;
            }

            kind = ClientKind.WeChat;
            return true;
        }

        kind = default;
        return false;
    }

    private static bool IsGenericMainTitle(string title)
    {
        var normalized = title.Trim().ToLowerInvariant();
        return normalized is "微信" or "wechat" or "weixin";
    }

    private static bool IsPrimaryWeChatTitle(string title)
    {
        var normalized = title.Trim().ToLowerInvariant();
        return IsGenericMainTitle(title)
               || normalized is "微信登录" or "登录微信" or "wechat login" or "weixin login";
    }

    private static ClientWindowRole ResolveWindowRole(ClientKind kind, string title, string windowClass, int width, int height, uint dpi)
    {
        if (kind == ClientKind.WhatsApp)
        {
            return ClientWindowRole.Main;
        }

        var normalized = title.Trim().ToLowerInvariant();
        if (normalized is "微信登录" or "登录微信" or "wechat login" or "weixin login")
        {
            return ClientWindowRole.Login;
        }

        // A confirmed login-specific native class is a stronger signal than
        // the generic "微信" caption. This is additive: unknown versions
        // continue to use the compact-window fallback below.
        if (windowClass.Contains("WeChatLoginWndForPC", StringComparison.OrdinalIgnoreCase))
            return ClientWindowRole.Login;

        // Qt uses the generic WeChat title for BOTH login and chat windows.
        // The old physical-pixel area < 1,000,000 incorrectly classified an
        // ordinary 1027x739 chat window at 100% DPI as "Login" (PR #59).
        // Only a genuinely compact, near-portrait login-shaped window should
        // take the centered login path. Normalize dimensions to 96-DPI units.
        // Explicit login-only titles and classes above remain authoritative.
        var isQtWindow = windowClass.StartsWith("Qt", StringComparison.OrdinalIgnoreCase)
            && windowClass.EndsWith("QWindowIcon", StringComparison.OrdinalIgnoreCase);
        if (IsGenericMainTitle(title) && isQtWindow
            && WeChatWindowRolePolicy.IsCompactLoginShape(width, height, dpi))
            return ClientWindowRole.Login;

        return IsGenericMainTitle(title)
            ? ClientWindowRole.Main
            : ClientWindowRole.Unknown;
    }

    private static readonly string[] AuxiliaryTitleHints =
    [
        "图片", "图像", "照片", "视频", "文件", "预览", "浏览",
        "image", "photo", "picture", "video", "file", "preview", "viewer"
    ];

    private static bool IsAuxiliaryWeChatTitle(string normalizedTitle)
        => AuxiliaryTitleHints.Any(normalizedTitle.Contains);

    private static bool IsWhatsAppProcessName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var normalized = processName.Trim().ToLowerInvariant();
        // Explicit WhatsApp Desktop process whitelist instead of open prefix matching (T16).
        return normalized is "whatsapp" or "whatsapp.root" or "whatsapp.native";
    }

    internal static bool IsPotentialClientProcess(int processId)
    {
        var (processName, _) = TryGetProcessIdentity(processId);
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var normalized = processName.ToLowerInvariant();
        return IsWhatsAppProcessName(normalized)
               || WeChatProcessHints.Any(normalized.Contains)
               || normalized.Contains("hostselftestclient")
               || normalized.Contains("windowlocktestclientv023");
    }

    private static (string Name, long? StartUtcTicks) TryGetProcessIdentity(int processId)
    {
        var (name, startUtcTicks, _) = TryGetProcessIdentityWithPath(processId);
        return (name, startUtcTicks);
    }

    private static (string Name, long? StartUtcTicks, string? ExecutablePath) TryGetProcessIdentityWithPath(int processId)
    {
        var now = DateTime.UtcNow;
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (handle != IntPtr.Zero)
        {
            try
            {
                if (NativeMethods.GetExitCodeProcess(handle, out var exitCode)
                    && exitCode != NativeMethods.STILL_ACTIVE)
                {
                    ProcessNameCache.TryRemove(processId, out _);
                    VersionCache.TryRemove(processId, out _);
                    return (string.Empty, null, null);
                }

                long? startTicks = NativeMethods.GetProcessTimes(handle, out var creationFileTime, out _, out _, out _)
                    ? DateTime.FromFileTimeUtc(creationFileTime).Ticks
                    : null;

                if (startTicks.HasValue
                    && ProcessNameCache.TryGetValue(processId, out var cached)
                    && cached.StartUtcTicks == startTicks.Value
                    && now - cached.CachedUtc < ProcessNameCacheLifetime)
                {
                    return (cached.Name, startTicks, cached.ExecutablePath);
                }

                var buffer = new StringBuilder(512);
                var capacity = buffer.Capacity;
                if (NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref capacity) && capacity > 0)
                {
                    var fullPath = buffer.ToString(0, capacity);
                    var name = System.IO.Path.GetFileNameWithoutExtension(fullPath);
                    if (startTicks.HasValue)
                        ProcessNameCache[processId] = new ProcessNameCacheEntry(name, fullPath, startTicks.Value, now);
                    return (name, startTicks, fullPath);
                }
            }
            catch
            {
                // Fall back to Process.GetProcessById below if Win32 query fails.
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                ProcessNameCache.TryRemove(processId, out _);
                VersionCache.TryRemove(processId, out _);
                return (string.Empty, null, null);
            }
            var startTicks = process.StartTime.ToUniversalTime().Ticks;
            if (ProcessNameCache.TryGetValue(processId, out var cached)
                && cached.StartUtcTicks == startTicks
                && now - cached.CachedUtc < ProcessNameCacheLifetime)
            {
                return (cached.Name, startTicks, cached.ExecutablePath);
            }
            var name = process.ProcessName;
            ProcessNameCache[processId] = new ProcessNameCacheEntry(name, null, startTicks, now);
            return (name, startTicks, null);
        }
        catch
        {
            // 进程可能在枚举窗口期间退出。清掉旧 PID 缓存，避免之后 PID 复用误判。
            ProcessNameCache.TryRemove(processId, out _);
            VersionCache.TryRemove(processId, out _);
            return (string.Empty, null, null);
        }
    }

    private static string? TryReadClientVersion(int processId, ClientKind kind, long? knownStartUtcTicks, string? executablePath = null)
    {
        if (kind != ClientKind.WeChat)
        {
            return null;
        }

        if (knownStartUtcTicks.HasValue
            && VersionCache.TryGetValue(processId, out var quickCached)
            && quickCached.StartUtc.Ticks == knownStartUtcTicks.Value)
        {
            return quickCached.Version;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(executablePath) && knownStartUtcTicks.HasValue)
            {
                var startUtcFast = new DateTime(knownStartUtcTicks.Value, DateTimeKind.Utc);
                var versionTextFast = FileVersionInfo.GetVersionInfo(executablePath).FileVersion?.Trim();
                var resolvedFast = Version.TryParse(versionTextFast, out var versionFast)
                    ? versionFast.ToString()
                    : null;
                VersionCache[processId] = new VersionCacheEntry(startUtcFast, resolvedFast, DateTime.UtcNow);
                return resolvedFast;
            }

            using var process = Process.GetProcessById(processId);
            var startUtc = knownStartUtcTicks.HasValue
                ? new DateTime(knownStartUtcTicks.Value, DateTimeKind.Utc)
                : process.StartTime.ToUniversalTime();
            if (VersionCache.TryGetValue(processId, out var cached)
                && cached.StartUtc == startUtc)
            {
                return cached.Version;
            }

            var versionText = process.MainModule?.FileVersionInfo.FileVersion?.Trim();
            var resolvedVersion = Version.TryParse(versionText, out var version)
                ? version.ToString()
                : null;
            VersionCache[processId] = new VersionCacheEntry(startUtc, resolvedVersion, DateTime.UtcNow);
            return resolvedVersion;
        }
        catch
        {
            // Windows can deny MainModule access when the client uses a different
            // privilege level. Keep a neutral fallback label in that case.
            return null;
        }
    }

    private readonly record struct ProcessNameCacheEntry(string Name, string? ExecutablePath, long StartUtcTicks, DateTime CachedUtc);

    private readonly record struct VersionCacheEntry(DateTime StartUtc, string? Version, DateTime CachedUtc);

    // PID-keyed metadata must not grow indefinitely as unrelated foreground
    // applications create short-lived processes. Expired entries are pruned
    // opportunistically, not on every Win32 window callback.
    private static void PruneMetadataCaches(bool force = false)
    {
        var now = DateTime.UtcNow;
        var previous = Interlocked.Read(ref _lastMetadataPruneTicks);
        if (!force)
        {
            if (now.Ticks - previous < TimeSpan.FromMinutes(1).Ticks ||
                Interlocked.CompareExchange(ref _lastMetadataPruneTicks, now.Ticks, previous) != previous)
                return;
        }

        foreach (var pair in ProcessNameCache)
            if (now - pair.Value.CachedUtc > TimeSpan.FromSeconds(30))
                ProcessNameCache.TryRemove(pair.Key, out _);
        foreach (var pair in VersionCache)
            if (now - pair.Value.CachedUtc > TimeSpan.FromMinutes(10))
                VersionCache.TryRemove(pair.Key, out _);

        if (ProcessNameCache.Count > MaximumProcessNameCacheEntries)
        {
            foreach (var pair in ProcessNameCache.OrderBy(p => p.Value.CachedUtc)
                         .Take(ProcessNameCache.Count - MaximumProcessNameCacheEntries))
                ProcessNameCache.TryRemove(pair.Key, out _);
        }
        if (VersionCache.Count > MaximumVersionCacheEntries)
        {
            foreach (var pair in VersionCache.OrderBy(p => p.Value.CachedUtc)
                         .Take(VersionCache.Count - MaximumVersionCacheEntries))
                VersionCache.TryRemove(pair.Key, out _);
        }
    }

    internal static (int Names, int Versions) MetadataCacheSizesForTest()
        => (ProcessNameCache.Count, VersionCache.Count);

    internal static void SeedExpiredMetadataForTest(int entries)
    {
        var expired = DateTime.UtcNow.AddHours(-1);
        for (var index = 1; index <= entries; index++)
        {
            // Negative PIDs are impossible real process IDs.
            ProcessNameCache[-index] = new ProcessNameCacheEntry("expired", null, 0, expired);
            VersionCache[-index] = new VersionCacheEntry(expired, "0.0", expired);
        }
        PruneMetadataCaches(force: true);
    }
}
