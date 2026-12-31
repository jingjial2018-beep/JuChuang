using System.Media;
using System.IO;
using Microsoft.Toolkit.Uwp.Notifications;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using JuChuang.Models;
using JuChuang.Services;

namespace JuChuang;

public partial class MainWindow
{
    private HwndSource? _windowSource;
    private uint _shellHookMessage;
    private bool _shellHookRegistered;
    private bool _sessionNotificationsRegistered;
    private int _shellWindowReconcilePending;
    private NativeMethods.WinEventDelegate? _clientActivityCallback;
    private readonly List<IntPtr> _clientActivityHooks = [];
    private readonly Dictionary<int, (IntPtr NameHook, IntPtr StateHook)> _wechatPidActivityHooks = [];
    private readonly Dictionary<string, string> _lockedToastTokens = new(StringComparer.Ordinal);
    private readonly Queue<string> _lockedToastTokenOrder = new();
    private const int MaxLockedToastTokens = 64;
    private static string? _verifiedBrandToastLogoPath;
    private ClientWindowEntry? _viewedBadgeEntry;
    private readonly Dictionary<ClientWindowEntry, DateTime> _lastClientActivityScan = [];
    private readonly Dictionary<ClientWindowEntry, int> _activityRetryGeneration = [];
    private static readonly TimeSpan ClientActivityDebounce = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan AccountToastCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AccountToastLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ToastActivationWindow = TimeSpan.FromMinutes(2);
    private const string AccountToastGroup = "jnest-account-messages";
    private readonly Dictionary<ClientWindowEntry, DateTime> _lastAccountToast = [];
    private readonly Dictionary<ClientWindowEntry, int> _lastAccountToastCount = [];
    private PendingToastActivation? _pendingToastActivation;

    private sealed record PendingToastActivation(string? Account, int ProcessId, long? ProcessStartUtcTicks,
        DateTime ExpiresUtc, ClientWindowEntry? BoundEntry = null, int BoundGeneration = 0);

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        InitializeTaskbarAnchor();
        EnsureMainWindowTaskbarButton();
        ApplyJNestTaskbarIcon();
        var handle = new WindowInteropHelper(this).Handle;
        // Strip WS_SYSMENU so Windows never paints a classic caption close button over
        // GlassFrameThickness=-1 while keeping WS_CAPTION | WS_THICKFRAME for Win11 DWM corners.
        var style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_STYLE).ToInt64();
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_STYLE,
            new IntPtr(unchecked((nint)(style & ~NativeMethods.WS_SYSMENU))));
        var cornerPreference = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(
            handle,
            NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
            ref cornerPreference,
            sizeof(int));
        _windowSource = HwndSource.FromHwnd(handle);
        if (_windowSource is not null)
        {
            // 系统 shell 通知（HSHELL_*）通过 RegisterShellHookWindow 发送时，使用的
            // 消息号由 RegisterWindowMessage("SHELLHOOK") 决定。必须用这个固定名称，
            // 否则永远收不到客户端窗口的闪烁通知（HSHELL_FLASH）。
            _shellHookMessage = NativeMethods.RegisterWindowMessage("SHELLHOOK");
            _shellHookRegistered = _shellHookMessage != 0
                && NativeMethods.RegisterShellHookWindow(handle);
            _sessionNotificationsRegistered = NativeMethods.WTSRegisterSessionNotification(
                handle, NativeMethods.NOTIFY_FOR_THIS_SESSION);
            _windowSource.AddHook(WindowMessageHook);
            if (!_shellHookRegistered)
            {
                DiagnosticLogService.WriteActivityEvent("shell-hook-unavailable");
            }
            if (!_sessionNotificationsRegistered)
                DiagnosticLogService.WriteActivityEvent("session-notification-unavailable");
        }

        StartClientActivityMonitoring();

        var preference = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(
            handle,
            NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
            ref preference,
            sizeof(int));
    }

    private IntPtr WindowMessageHook(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message == NativeMethods.WM_DPICHANGED)
        {
            // WPF continues to process WM_DPICHANGED; the native-window host
            // only observes the transition by default. No stale HWND resize or
            // clipping reset is performed on the notification callback.
            if (WindowHost is { IsReady: true })
                WindowHost.ObserveOwnerDpiTransition((uint)(wParam.ToInt64() & 0xFFFF));
            return IntPtr.Zero;
        }
        if (message == NativeMethods.WM_WTSSESSION_CHANGE
            && unchecked((int)wParam.ToInt64()) == NativeMethods.WTS_SESSION_UNLOCK)
        {
            QueueWindowsSessionUnlockRecovery();
            return IntPtr.Zero;
        }
        if (message == NativeMethods.WM_GETMINMAXINFO && lParam != IntPtr.Zero)
        {
            // Win32 monitor/work rectangles are already in physical screen pixels.
            // Never multiply by WPF DPI scale here: the OS owns these values.
            // This also handles secondary displays and taskbars on any edge.
            var monitor = NativeMethods.MonitorFromWindow(
                hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                var info = new NativeMethods.MONITORINFO
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>()
                };
                if (NativeMethods.GetMonitorInfo(monitor, ref info))
                {
                    var data = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
                    data.ptMaxPosition.X = info.rcWork.Left - info.rcMonitor.Left;
                    data.ptMaxPosition.Y = info.rcWork.Top - info.rcMonitor.Top;
                    data.ptMaxSize.X = info.rcWork.Width;
                    data.ptMaxSize.Y = info.rcWork.Height;
                    System.Runtime.InteropServices.Marshal.StructureToPtr(data, lParam, false);
                    handled = true;
                }
            }
            return IntPtr.Zero;
        }

        if (_isClosing
            || _shellHookMessage == 0
            || message != _shellHookMessage)
        {
            return IntPtr.Zero;
        }

        var shellEvent = unchecked((int)wParam.ToInt64());
        if (shellEvent == NativeMethods.HSHELL_FLASH)
        {
            var flashingHandle = lParam;
            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => HandleClientAttentionRequest(flashingHandle)));
            handled = true;
        }
        else if (shellEvent is NativeMethods.HSHELL_WINDOWCREATED
                 or NativeMethods.HSHELL_WINDOWDESTROYED)
        {
            QueueClientWindowReconcile(
                lParam,
                shellEvent == NativeMethods.HSHELL_WINDOWDESTROYED);
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Shell 的窗口创建/销毁事件作为快速触发源；5 秒扫描仍保留为最终兜底。
    /// 只响应已知账号窗口或微信/WhatsApp 进程，避免系统其它窗口频繁触发全量扫描。
    /// </summary>
    private void QueueClientWindowReconcile(IntPtr changedHandle, bool destroyed)
    {
        if (_isClosing || changedHandle == IntPtr.Zero)
        {
            return;
        }

        if (Entries.Any(entry => entry.Handle == changedHandle))
        {
            ScheduleClientWindowReconcile();
            return;
        }

        if (destroyed)
        {
            return;
        }

        NativeMethods.GetWindowThreadProcessId(changedHandle, out var rawProcessId);
        var processId = unchecked((int)rawProcessId);
        if (processId <= 0 || Volatile.Read(ref _shellWindowReconcilePending) != 0)
        {
            return;
        }

        // Offload OpenProcess/image-name inspection off the UI thread WndProc.
        _ = Task.Run(() =>
        {
            if (_isClosing) return;
            if (!ClientWindowDiscovery.IsPotentialClientProcess(processId)) return;
            ScheduleClientWindowReconcile();
        });
    }

    private void ScheduleClientWindowReconcile()
    {
        if (_isClosing || Interlocked.CompareExchange(ref _shellWindowReconcilePending, 1, 0) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(async () =>
            {
                try
                {
                    // 窗口刚创建时标题/尺寸/可见状态可能尚未稳定；先给客户端一点时间，
                    // 再补一次较晚的校准，覆盖 Login -> Main 连续重建的情况。
                    await Task.Delay(70);
                    await TryScanAndAttachAsync();
                    if (!_isClosing)
                    {
                        await Task.Delay(500);
                        await TryScanAndAttachAsync();
                    }
                }
                catch (Exception exception)
                {
                    ReportBackgroundFailure(nameof(QueueClientWindowReconcile), exception);
                }
                finally
                {
                    Interlocked.Exchange(ref _shellWindowReconcilePending, 0);
                }
            }));
    }

    private bool IsManagerInForeground()
        => IsVisible && WindowState != WindowState.Minimized
           && (IsActive || WindowHost.IsManagerContextForeground);

    private void RefreshViewedBadgeEntry()
        => SetViewedBadgeEntry(!_isClosing && !IsJNestProtected && IsManagerInForeground()
            ? SelectedEntry : null);

    private void SetViewedBadgeEntry(ClientWindowEntry? entry)
    {
        if (ReferenceEquals(entry, _viewedBadgeEntry)) return;

        var previous = _viewedBadgeEntry;
        _viewedBadgeEntry = entry;
        if (previous is not null)
        {
            InvalidateBadgeObservation(previous);
        }

        if (entry is null) return;
        InvalidateBadgeObservation(entry);
        StopTaskbarFlash();
        DismissAccountToast(entry);
        RequestSelectedBadgeCalibration(entry);
    }

    private void HandleClientAttentionRequest(IntPtr flashingHandle)
    {
        if (_isClosing || flashingHandle == IntPtr.Zero)
        {
            return;
        }

        var entry = Entries.FirstOrDefault(candidate => candidate.Handle == flashingHandle);
        if (entry is null)
        {
            NativeMethods.GetWindowThreadProcessId(flashingHandle, out var rawProcessId);
            var processId = unchecked((int)rawProcessId);
            entry = Entries.FirstOrDefault(candidate => candidate.ProcessId == processId
                && candidate.Kind == ClientKind.WeChat);
        }

        if (entry is null)
        {
            return;
        }

        QueueClientActivityScan(entry, "shell-flash");
    }

    private void StartClientActivityMonitoring()
    {
        // WinEvent out-of-context 回调只观察已托管的微信进程窗口，不装载代码到微信，
        // 也避免以 processId=0 全局订阅把系统其他应用的 NAMECHANGE/STATECHANGE 灌入 UI 线程。
        _clientActivityCallback = OnClientWindowEvent;

        var foregroundHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _clientActivityCallback, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);
        if (foregroundHook == IntPtr.Zero)
            DiagnosticLogService.WriteActivityEvent("badge-foreground-hook-unavailable");
        else
            _clientActivityHooks.Add(foregroundHook);

        SyncWeChatActivityHooks();
        DiagnosticLogService.WriteActivityEvent("external-window-events-per-pid-enabled;tray-modify-unavailable");
    }

    private void SyncWeChatActivityHooks()
    {
        if (_isClosing || _clientActivityCallback is null) return;
        var activeWeChatPids = Entries
            .Where(entry => entry.Kind == ClientKind.WeChat && entry.ProcessId > 0)
            .Select(entry => entry.ProcessId)
            .ToHashSet();

        foreach (var stalePid in _wechatPidActivityHooks.Keys.Where(pid => !activeWeChatPids.Contains(pid)).ToArray())
        {
            if (_wechatPidActivityHooks.Remove(stalePid, out var hooks))
            {
                if (hooks.NameHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(hooks.NameHook);
                if (hooks.StateHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(hooks.StateHook);
            }
        }

        foreach (var pid in activeWeChatPids)
        {
            if (_wechatPidActivityHooks.ContainsKey(pid)) continue;
            var nameHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_NAMECHANGE, NativeMethods.EVENT_OBJECT_NAMECHANGE,
                IntPtr.Zero, _clientActivityCallback, (uint)pid, 0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
            var stateHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_STATECHANGE, NativeMethods.EVENT_OBJECT_STATECHANGE,
                IntPtr.Zero, _clientActivityCallback, (uint)pid, 0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
            if (nameHook != IntPtr.Zero || stateHook != IntPtr.Zero)
            {
                _wechatPidActivityHooks[pid] = (nameHook, stateHook);
            }
        }
    }

    private void StopClientActivityMonitoring()
    {
        foreach (var hooks in _wechatPidActivityHooks.Values)
        {
            if (hooks.NameHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(hooks.NameHook);
            if (hooks.StateHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(hooks.StateHook);
        }
        _wechatPidActivityHooks.Clear();
        foreach (var hook in _clientActivityHooks)
        {
            NativeMethods.UnhookWinEvent(hook);
        }
        _clientActivityHooks.Clear();
        _clientActivityCallback = null;
        _viewedBadgeEntry = null;
        _lastClientActivityScan.Clear();
        _activityRetryGeneration.Clear();
        _lastAccountToast.Clear();
        _lockedToastTokens.Clear();
        _pendingToastActivation = null;
    }

    private long _lastForegroundDispatchTicks;
    private long _lastWeChatEventDispatchTicks;
    private long _lastNotificationSoundTicks;

    private void OnClientWindowEvent(
        IntPtr hook, uint eventType, IntPtr window, int objectId, int childId,
        uint eventThread, uint eventTime)
    {
        if (_isClosing || window == IntPtr.Zero) return;
        var nowTicks = Environment.TickCount64;
        if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
        {
            // Throttle high-frequency foreground WinEvents before queueing to UI dispatcher (T15).
            var prev = Interlocked.Read(ref _lastForegroundDispatchTicks);
            if (nowTicks - prev < 120 || Interlocked.CompareExchange(ref _lastForegroundDispatchTicks, nowTicks, prev) != prev)
                return;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(RefreshViewedBadgeEntry));
            return;
        }

        if (objectId != NativeMethods.OBJID_WINDOW
            || childId != NativeMethods.CHILDID_SELF)
        {
            return;
        }

        var prevWeChat = Interlocked.Read(ref _lastWeChatEventDispatchTicks);
        if (nowTicks - prevWeChat < 250 || Interlocked.CompareExchange(ref _lastWeChatEventDispatchTicks, nowTicks, prevWeChat) != prevWeChat)
            return;

        NativeMethods.GetWindowThreadProcessId(window, out var rawProcessId);
        var processId = unchecked((int)rawProcessId);
        if (processId <= 0 || !Entries.Any(candidate =>
                candidate.Kind == ClientKind.WeChat && candidate.ProcessId == processId))
        {
            return;
        }

        // 回调来自当前 UI 线程的消息循环；BeginInvoke 避免在 WinEvent 中截图。
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_isClosing || !NativeMethods.IsWindow(window)) return;
            var entry = Entries.FirstOrDefault(candidate =>
                candidate.Kind == ClientKind.WeChat
                && candidate.ProcessId == processId
                && candidate.Handle == window);
            if (entry is not null)
            {
                QueueClientActivityScan(entry,
                    eventType == NativeMethods.EVENT_OBJECT_NAMECHANGE
                        ? "window-name-change" : "window-state-change");
            }
        }));
    }

    private void QueueClientActivityScan(ClientWindowEntry entry, string source)
    {
        if (_isClosing || IsProcessExiting(entry.ProcessId)
            || entry.Handle == IntPtr.Zero || !Entries.Contains(entry)) return;
        var now = DateTime.UtcNow;
        if (_lastClientActivityScan.TryGetValue(entry, out var previous)
            && now - previous < ClientActivityDebounce
            && source != "shell-flash") return;

        _lastClientActivityScan[entry] = now;
        DiagnosticLogService.WriteActivityEvent($"activity-trigger-{source}", entry.ProcessId);
        TriggerImmediateBadgeScan(entry);

        // Shell/WinEvent 往往早于微信绘制角标；延后补查一次，仍以角标结果
        // 决定是否提醒。多次事件只保留最后一次补查。
        var retryGeneration = _activityRetryGeneration.TryGetValue(entry, out var previousGeneration)
            ? previousGeneration + 1 : 1;
        _activityRetryGeneration[entry] = retryGeneration;
        var handle = entry.Handle;
        var processId = entry.ProcessId;
        var accountGeneration = entry.AccountGeneration;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            try
            {
                await Task.Delay(700);
                if (_isClosing || IsProcessExiting(processId) || !Entries.Contains(entry)
                    || entry.Handle != handle || entry.ProcessId != processId
                    || entry.AccountGeneration != accountGeneration
                    || !_activityRetryGeneration.TryGetValue(entry, out var currentGeneration)
                    || currentGeneration != retryGeneration) return;
                _activityRetryGeneration.Remove(entry);
                TriggerImmediateBadgeScan(entry);
            }
            catch (Exception exception)
            {
                ReportBackgroundFailure("ActivityRetryScan", exception);
            }
        }));
    }

    /// <summary>
    /// 把“某个账号请求注意”统一映射到JNest自身的提醒。
    /// 不读取消息正文；任务栏闪烁与账号红点/数字是两条独立显示通道。
    /// </summary>
    private void NotifyAccountAttention(ClientWindowEntry entry, bool notifyActivity, bool notifyToast)
    {
        if (_isClosing || ReferenceEquals(entry, _viewedBadgeEntry))
        {
            return;
        }

        var doNotDisturb = _settings.IsDoNotDisturbActive(TimeOnly.FromDateTime(DateTime.Now));
        if (notifyActivity)
        {
            // Keep internal attention tracking for notification/probe diagnostics without
            // flashing the bottom-left status card (badges + taskbar + Toast already notify).
            _pendingStatusText = IsJNestProtected ? "收到新消息" : $"{entry.DisplayName} 收到新消息";
            _pendingMessageEntry = entry;
            // Suppress sound while locked (T13) and enforce 5s cooldown between chimes (T15).
            if (!doNotDisturb && !IsJNestProtected && _settings.EnableNotificationSound)
            {
                var nowSoundTicks = Environment.TickCount64;
                if (nowSoundTicks - _lastNotificationSoundTicks >= 5000)
                {
                    _lastNotificationSoundTicks = nowSoundTicks;
                    SystemSounds.Exclamation.Play();
                }
            }
        }

        var managerHandle = GetTaskbarWindowHandle();
        if (managerHandle == IntPtr.Zero)
        {
            return;
        }

        // Windows toast is shown only when the manager is truly in the
        // background (or minimized). A different selected account in an
        // otherwise foreground JNest should not produce a popup.
        if (notifyToast && !doNotDisturb && (IsJNestProtected || !IsManagerInForeground())
            && _settings.EnableToastNotifications)
        {
            ShowAccountNotification(entry);
        }

        // Respect DND (T15) and lock privacy (T13) for taskbar flashing.
        if (!notifyActivity || doNotDisturb || IsJNestProtected
            || !_settings.EnableTaskbarFlash || IsManagerInForeground())
        {
            return;
        }

        var flashInfo = new NativeMethods.FLASHWINFO
        {
            Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.FLASHWINFO>(),
            Window = managerHandle,
            Flags = NativeMethods.FLASHW_TRAY | NativeMethods.FLASHW_TIMERNOFG,
            Count = uint.MaxValue,
            Timeout = 0
        };
        // 返回值是调用前标题栏是否处于活动状态，不能作为调用是否成功的判断。
        NativeMethods.FlashWindowEx(ref flashInfo);
        DiagnosticLogService.WriteActivityEvent("taskbar-flash-requested", entry.ProcessId);
    }

    private void StopTaskbarFlash()
    {
        var handle = GetTaskbarWindowHandle();
        if (handle == IntPtr.Zero) return;
        var info = new NativeMethods.FLASHWINFO
        {
            Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.FLASHWINFO>(),
            Window = handle,
            Flags = NativeMethods.FLASHW_STOP,
            Count = 0,
            Timeout = 0
        };
        NativeMethods.FlashWindowEx(ref info);
    }

    private void ApplyNotificationPreferences()
    {
        // Disabling a channel stops its outstanding indicator without affecting
        // unread badge detection or the other two notification channels.
        if (!_settings.EnableTaskbarFlash)
        {
            StopTaskbarFlash();
        }

        if (!_settings.EnableToastNotifications)
        {
            foreach (var entry in Entries.ToArray())
                DismissAccountToast(entry);
            _lastAccountToast.Clear();
            _lastAccountToastCount.Clear();
        }
    }

    private static string GetAccountToastTag(ClientWindowEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.IdentityKey))
            return $"account-{entry.ProcessId}";
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(entry.IdentityKey));
        var suffix = Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
        return $"account-{entry.ProcessId}-{suffix}";
    }

    private void DismissAccountToast(ClientWindowEntry entry)
    {
        // Dismissing a toast must not invalidate badge observation baselines (R9).
        _lastAccountToast.Remove(entry);
        _lastAccountToastCount.Remove(entry);
        try
        {
            ToastNotificationManagerCompat.History.Remove(
                GetAccountToastTag(entry), AccountToastGroup);
        }
        catch (Exception exception)
        {
            DiagnosticLogService.WriteActivityEvent(
                "toast-dismiss-" + exception.GetType().Name, entry.ProcessId);
        }
    }

    internal void ActivateFromToast(string argument)
    {
        try
        {
            if (_isClosing || _trayExitRequested || _exitChoicePending
                || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            RestoreFromTray();
            if (IsJNestProtected) LockPasswordInput.Focus();
            if (string.IsNullOrWhiteSpace(argument) || argument == "activate") return;
            var parsed = ToastArguments.Parse(argument);
            var account = parsed.Contains("account") ? parsed["account"] : null;
            if (string.IsNullOrWhiteSpace(account)
                && parsed.Contains("accountToken")
                && _lockedToastTokens.TryGetValue(parsed["accountToken"], out var resolvedAccount))
            {
                account = resolvedAccount;
            }
            var pidText = parsed.Contains("pid") ? parsed["pid"] : null;
            int.TryParse(pidText, out var pid);
            long? started = pid > 0 && parsed.Contains("start")
                && long.TryParse(parsed["start"], out var start) && start > 0 ? start : null;
            if (string.IsNullOrWhiteSpace(account)) account = null;
            if (account is null && started is null) return;

            var target = new PendingToastActivation(account, pid, started, DateTime.UtcNow + ToastActivationWindow);
            var match = Entries.FirstOrDefault(entry => CanRouteToast(target, entry));
            _pendingToastActivation = match is null ? target : target with
            {
                BoundEntry = match,
                BoundGeneration = match.AccountGeneration,
            };
            TryApplyPendingToastActivation();
        }
        catch (Exception exception)
        {
            DiagnosticLogService.WriteActivityEvent("toast-activation-" + exception.GetType().Name);
        }
    }

    private void TryApplyPendingToastActivation()
    {
        if (_pendingToastActivation is not { } target) return;
        if (_isClosing || _trayExitRequested || DateTime.UtcNow >= target.ExpiresUtc)
        {
            _pendingToastActivation = null;
            return;
        }
        if (IsJNestProtected || _exitChoicePending || GetTopmostHostedModal() is not null) return;

        var match = target.BoundEntry;
        if (match is not null)
        {
            // A locked request cannot follow a slot that has switched accounts.
            if (!Entries.Contains(match) || match.AccountGeneration != target.BoundGeneration
                || !CanRouteToast(target, match))
            {
                _pendingToastActivation = null;
                return;
            }
        }
        else
        {
            match = Entries.FirstOrDefault(entry => CanRouteToast(target, entry));
            if (match is null) return;
        }

        _pendingToastActivation = null;
        SelectedEntry = match;
        AccountsList.SelectedItem = match;
        DismissAccountToast(match);
    }

    private bool CanRouteToast(PendingToastActivation target, ClientWindowEntry entry)
    {
        if (entry.SessionState != ClientSessionState.Main || IsProcessExiting(entry.ProcessId)) return false;
        if (target.Account is { } account)
        {
            if (!string.Equals(entry.IdentityKey, account, StringComparison.OrdinalIgnoreCase)) return false;
        }
        else if (entry.Kind != ClientKind.WhatsApp)
        {
            // WeChat can switch accounts without restarting its process.
            return false;
        }

        return (target.ProcessStartUtcTicks is not { } started
                || (entry.ProcessId == target.ProcessId
                    && (entry.ProcessStartUtcTicks is null || entry.ProcessStartUtcTicks == started)
                    && TryGetProcessStartUtcTicks(entry.ProcessId) == started))
            && IsVerifiedClientWindow(entry);
    }

    private void ShowAccountNotification(ClientWindowEntry entry)
    {
        var now = DateTime.UtcNow;
        var unreadCount = entry.MessageAlertCount;
        var previousCount = _lastAccountToastCount.TryGetValue(entry, out var lastCount) ? lastCount : 0;
        if (_lastAccountToast.TryGetValue(entry, out var previous)
            && now - previous < AccountToastCooldown
            && unreadCount <= previousCount) return;
        _lastAccountToast[entry] = now;
        _lastAccountToastCount[entry] = unreadCount;
        var isProtected = IsJNestProtected;
        var channelLabel = entry.Kind == ClientKind.WhatsApp ? "WhatsApp" : "微信";
        var title = isProtected ? "JNest · 新消息" : $"{entry.DisplayName} · {channelLabel}";
        var body = isProtected
            ? "解锁 JNest 后查看"
            : unreadCount > 0
                ? $"有 {unreadCount} 条未读消息 · 点击快速切换"
                : "收到新消息 · 点击快速切换";
        try
        {
            var toast = new ToastContentBuilder()
                .AddText(title)
                .AddText(body)
                .AddAudio(new ToastAudio { Silent = true })
                .AddArgument("pid", entry.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (isProtected)
            {
                if (!string.IsNullOrWhiteSpace(entry.IdentityKey))
                {
                    while (_lockedToastTokens.Count >= MaxLockedToastTokens && _lockedToastTokenOrder.Count > 0)
                    {
                        var oldest = _lockedToastTokenOrder.Dequeue();
                        _lockedToastTokens.Remove(oldest);
                    }
                    var token = Guid.NewGuid().ToString("N");
                    _lockedToastTokens[token] = entry.IdentityKey;
                    _lockedToastTokenOrder.Enqueue(token);
                    toast.AddArgument("accountToken", token);
                }
            }
            else
            {
                toast.AddArgument("account", entry.IdentityKey ?? "");
            }
            if ((entry.ProcessStartUtcTicks ?? TryGetProcessStartUtcTicks(entry.ProcessId)) is { } processStart)
                toast.AddArgument("start", processStart.ToString(System.Globalization.CultureInfo.InvariantCulture));

            var avatar = entry.AvatarPath;
            if (!isProtected && !string.IsNullOrWhiteSpace(avatar) && File.Exists(avatar))
            {
                toast.AddAppLogoOverride(new Uri(Path.GetFullPath(avatar)),
                    ToastGenericAppLogoCrop.Circle);
            }
            else
            {
                // Write the embedded brand logo to a content-hashed temp filename and
                // verify its integrity instead of reusing a fixed filename in %TEMP% (R9).
                var fallback = EnsureVerifiedBrandToastLogo();
                if (!string.IsNullOrWhiteSpace(fallback) && File.Exists(fallback))
                    toast.AddAppLogoOverride(new Uri(fallback), ToastGenericAppLogoCrop.Circle);
            }
            // Stable tag+group replaces the existing account notification
            // instead of stacking Windows 11 toasts for rapid messages.
            toast.Show(notification =>
            {
                notification.Tag = GetAccountToastTag(entry);
                notification.Group = AccountToastGroup;
                notification.ExpirationTime = DateTimeOffset.UtcNow + AccountToastLifetime;
            });
            DiagnosticLogService.WriteActivityEvent("toast-submitted", entry.ProcessId);
        }
        catch (Exception exception)
        {
            _lastAccountToast.Remove(entry);
            _lastAccountToastCount.Remove(entry);
            DiagnosticLogService.WriteActivityEvent(
                "toast-submit-failed-" + exception.GetType().Name, entry.ProcessId);
            // Native balloon tips can play an independent Windows sound. The
            // unread state and the selected attention channels still apply.
        }
    }

    private static string? EnsureVerifiedBrandToastLogo()
    {
        try
        {
            var resource = Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app-logo.png"));
            if (resource is null) return null;
            using var ms = new MemoryStream();
            using (var input = resource.Stream) input.CopyTo(ms);
            var bytes = ms.ToArray();
            var hash = System.Security.Cryptography.SHA256.HashData(bytes);
            var hashTag = Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
            var targetPath = Path.Combine(Path.GetTempPath(), $"JNest-brand-toast-{hashTag}.png");
            if (_verifiedBrandToastLogoPath == targetPath && File.Exists(targetPath)
                && new FileInfo(targetPath).Length == bytes.Length)
            {
                return targetPath;
            }
            if (File.Exists(targetPath))
            {
                var existingHash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(targetPath));
                if (existingHash.SequenceEqual(hash))
                {
                    _verifiedBrandToastLogoPath = targetPath;
                    return targetPath;
                }
            }
            File.WriteAllBytes(targetPath, bytes);
            _verifiedBrandToastLogoPath = targetPath;
            return targetPath;
        }
        catch
        {
            return null;
        }
    }

}

