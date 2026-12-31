using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using JuChuang.Services;

namespace JuChuang.Controls;

/// <summary>
/// Hosts native client windows inside the WPF surface using true SetParent + WS_CHILD
/// embedding first (single-layer, zero floating feel, Win11 native DWM corners) and
/// falls back seamlessly to top-level overlay hosting if a client rejects SetParent.
/// </summary>
public sealed class ExternalWindowHost : HwndHost
{
    private readonly ConcurrentDictionary<IntPtr, HostedWindowState> _hostedWindows = [];
    private readonly ConcurrentDictionary<IntPtr, long> _lastLocationEventTicks = [];
    // Qt can discard a region after native show/repaint. Limit repeated repair
    // attempts without weakening the real owner, HWND or geometry checks.
    private readonly ConcurrentDictionary<IntPtr, long> _lastClipRepairTicks = [];
    // Keep one final correction after a high-frequency burst; otherwise the
    // leading-edge 200ms throttle can drop the last native position event.
    private readonly ConcurrentDictionary<IntPtr, byte> _trailingLocationRechecks = [];
    private readonly DispatcherTimer _locationTrailingTimer;
    private int _ownerDpiChangeGeneration;
    private static readonly bool ExperimentalDpiRecalibration =
        !string.Equals(Environment.GetEnvironmentVariable("JNEST_EXPERIMENTAL_DPI_RECALIBRATION"),
            "0", StringComparison.Ordinal);
    private uint _lastOwnerDpi;
    private readonly DispatcherTimer _windowLockTimer;
    private readonly NativeMethods.WinEventDelegate _winEventCallback;
    private IntPtr _hostHandle;
    private IntPtr _currentHandle;
    private IntPtr _moveSizeHook;
    private IntPtr _locationHook;
    private IntPtr _dialogShowHook;
    private readonly Dictionary<IntPtr, HiddenDialogRecord> _hiddenDialogs = [];
    private bool _updatingDialogs;
    private sealed record HiddenDialogRecord(IntPtr Hwnd, int Pid, IntPtr OwnerHwnd, NativeMethods.RECT RectAtHide);
    private bool _ownerMinimized;
    private int _modalDialogSuppressionCount;
    private int _zOrderSuppressionCount;
    private IntPtr _taskbarAnchorHandle;
    private IntPtr _holePunchOwnerTarget;
    private (int OwnerW, int OwnerH, int HoleL, int HoleT, int HoleR, int HoleB, bool Maximized, uint Dpi) _lastOwnerHoleKey;
    private (IntPtr Handle, int ClientW, int ClientH, HostInsets Insets) _lastClientClipKey;
    private readonly ConcurrentDictionary<IntPtr, (int X, int Y)> _lastChildScreenPos = [];
    private readonly ConcurrentDictionary<IntPtr, byte> _centeredPopups = [];
    private int _trailingTimerQueued;

    public event Action? ChildRequestedDragMove;

    private static bool TryEnableDwmNcDisabled(IntPtr hwnd, bool disable)
    {
        var policy = disable ? NativeMethods.DWMNCRP_DISABLED : NativeMethods.DWMNCRP_USEWINDOWSTYLE;
        return NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int)) == 0;
    }

    private void NotifyChildActive(IntPtr handle, bool active)
    {
        if (handle == IntPtr.Zero || !NativeMethods.IsWindow(handle)
            || !_hostedWindows.TryGetValue(handle, out var state) || !state.IsChildHosted
            || IsClientHung(handle, active ? "child-activate" : "child-deactivate"))
            return;
        NativeMethods.PostMessage(handle, NativeMethods.WM_NCACTIVATE, new IntPtr(active ? 1 : 0), IntPtr.Zero);
        NativeMethods.PostMessage(handle, NativeMethods.WM_ACTIVATE,
            new IntPtr(active ? NativeMethods.WA_ACTIVE : NativeMethods.WA_INACTIVE), IntPtr.Zero);
    }

    private void ScheduleChildActiveReinforcement(IntPtr handle)
    {
        _ = ReinforceChildActiveAsync(handle);
    }

    private async Task ReinforceChildActiveAsync(IntPtr handle)
    {
        try
        {
            await Task.Delay(80);
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_currentHandle != handle || _ownerMinimized || _modalDialogSuppressionCount != 0
                    || !IsManagerContextForeground)
                    return;
                NotifyChildActive(handle, active: true);
                SyncChildScreenPosition(handle, force: true);
            }, DispatcherPriority.Background);
        }
        catch
        {
            // Ignore shutdown races.
        }
    }

    public void NotifyOwnerActivationChanged(bool active)
    {
        if (_currentHandle == IntPtr.Zero || _ownerMinimized || _modalDialogSuppressionCount != 0) return;
        NotifyChildActive(_currentHandle, active);
        if (active) SyncChildScreenPosition(_currentHandle);
    }

    private void SyncChildScreenPosition(IntPtr handle, bool force = false)
    {
        if (handle == IntPtr.Zero || handle != _currentHandle
            || _hostHandle == IntPtr.Zero
            || !_hostedWindows.TryGetValue(handle, out var state) || !state.IsChildHosted
            || _ownerMinimized || _modalDialogSuppressionCount != 0
            || !NativeMethods.IsWindow(handle) || IsClientHung(handle, "sync-wm-move")
            || IsParkedOffScreen(handle))
            return;
        // Read the synchronous host container's screen origin instead of the async-moved
        // child HWND so WeChat Qt's cached screen geometry (used to center image viewers,
        // context menus, and emoji popups) never lags behind SWP_ASYNCWINDOWPOS.
        var origin = new NativeMethods.POINT();
        if (!NativeMethods.ClientToScreen(_hostHandle, ref origin)) return;
        var pos = (origin.X, origin.Y);
        if (!force && _lastChildScreenPos.TryGetValue(handle, out var prev) && prev == pos) return;
        _lastChildScreenPos[handle] = pos;
        NativeMethods.PostMessage(handle, NativeMethods.WM_MOVE, IntPtr.Zero,
            ChildEmbedPolicy.PackScreenPoint(pos.X, pos.Y));
    }

    public void SetTaskbarAnchorHandle(IntPtr anchorHandle)
        => _taskbarAnchorHandle = anchorHandle;

    private IntPtr GetClientOwnerRoot()
        => _taskbarAnchorHandle != IntPtr.Zero && NativeMethods.IsWindow(_taskbarAnchorHandle)
            ? _taskbarAnchorHandle
            : GetOwnerRoot();

    public ExternalWindowHost()
    {
        _winEventCallback = OnHostedWindowEvent;
        _windowLockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1000)
        };
        _windowLockTimer.Tick += (_, _) => EnforceHostedWindows();
        _locationTrailingTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _locationTrailingTimer.Tick += FlushTrailingLocationRechecks;
    }

    public bool IsReady => _hostHandle != IntPtr.Zero;
    public bool Contains(IntPtr handle) => _hostedWindows.ContainsKey(handle);

    // Observe WPF's per-monitor DPI transition without taking over native
    // ownership or changing the established 100%/200% cold-start behavior.
    public void ObserveOwnerDpiTransition(uint targetDpi)
    {
        var generation = ++_ownerDpiChangeGeneration;
        DiagnosticLogService.WriteActivityEvent($"host-dpi-change target={targetDpi}");
        RecordDpiGeometry("message");
        _ = ObserveDpiSettleAsync(generation, targetDpi);
    }

    private async Task ObserveDpiSettleAsync(int generation, uint targetDpi)
    {
        try
        {
            await Task.Delay(250);
            if (generation != _ownerDpiChangeGeneration || _hostHandle == IntPtr.Zero) return;
            RecordDpiGeometry("250ms");
            await Task.Delay(450);
            if (generation != _ownerDpiChangeGeneration || _hostHandle == IntPtr.Zero) return;
            RecordDpiGeometry("700ms");
            if (!ExperimentalDpiRecalibration || _ownerMinimized
                || _modalDialogSuppressionCount != 0)
                return;

            // Recalibrate all hosted windows on runtime DPI change (T11 / R6 / S6):
            // defer advancing _lastOwnerDpi until recalibration actually executes so a
            // superseded/cancelled pass never drops a scaling hop; retry unstable overlay
            // measurements up to 2 times.
            var ownerRoot = GetOwnerRoot();
            var previousDpi = _lastOwnerDpi;
            if (previousDpi == 0 && ownerRoot != IntPtr.Zero)
            {
                previousDpi = NativeMethods.GetDpiForWindow(ownerRoot);
                DiagnosticLogService.WriteActivityEvent(
                    $"host-dpi-first-hop-fallback fallbackDpi={previousDpi} target={targetDpi}");
            }
            var scaleRatio = (previousDpi > 0 && targetDpi > 0 && previousDpi != targetDpi)
                ? (double)targetDpi / previousDpi
                : 1.0;

            var stableOverlays = new Dictionary<IntPtr, NativeMethods.RECT>();
            var pendingOverlays = _hostedWindows.ToArray()
                .Where(pair => !pair.Value.IsChildHosted && NativeMethods.IsWindow(pair.Key))
                .Select(pair => pair.Key)
                .ToList();
            for (var attempt = 0; attempt < 3 && pendingOverlays.Count > 0; attempt++)
            {
                var firstRects = new Dictionary<IntPtr, (NativeMethods.RECT Rect, NativeMethods.RECT Frame)>();
                foreach (var h in pendingOverlays)
                {
                    if (NativeMethods.IsWindow(h)
                        && NativeMethods.GetWindowRect(h, out var r1)
                        && NativeMethods.TryGetExtendedFrameBounds(h, out var f1))
                    {
                        firstRects[h] = (r1, f1);
                    }
                }
                if (firstRects.Count == 0) break;

                await Task.Delay(120);
                if (generation != _ownerDpiChangeGeneration || _hostHandle == IntPtr.Zero
                    || _ownerMinimized || _modalDialogSuppressionCount != 0)
                    return;

                var nextPending = new List<IntPtr>();
                foreach (var pair in firstRects)
                {
                    var h = pair.Key;
                    if (!NativeMethods.IsWindow(h)) continue;
                    if (NativeMethods.GetWindowRect(h, out var r2)
                        && NativeMethods.TryGetExtendedFrameBounds(h, out var f2)
                        && SameSize(pair.Value.Rect, r2) && SameSize(pair.Value.Frame, f2))
                    {
                        stableOverlays[h] = r2;
                    }
                    else
                    {
                        nextPending.Add(h);
                    }
                }
                pendingOverlays = nextPending;
            }

            foreach (var pair in _hostedWindows.ToArray())
            {
                var h = pair.Key;
                var st = pair.Value;
                if (!NativeMethods.IsWindow(h)) continue;
                var updated = st;
                if (st.CenterInHost && Math.Abs(scaleRatio - 1.0) > 0.01)
                {
                    var scaledW = Math.Max(200, (int)Math.Round(st.Rect.Width * scaleRatio));
                    var scaledH = Math.Max(200, (int)Math.Round(st.Rect.Height * scaleRatio));
                    var (clampedL, clampedT) = ClampRestoreOrigin(h, st.Rect.Left, st.Rect.Top, scaledW, scaledH);
                    updated = updated with
                    {
                        Rect = new NativeMethods.RECT
                        {
                            Left = clampedL,
                            Top = clampedT,
                            Right = clampedL + scaledW,
                            Bottom = clampedT + scaledH
                        }
                    };
                }
                if (!st.IsChildHosted && stableOverlays.TryGetValue(h, out var stableRect))
                {
                    var measured = CalculateHostInsets(h, stableRect);
                    if (measured != updated.Insets)
                    {
                        updated = updated with { Insets = measured };
                    }
                }
                if (!updated.Equals(st))
                {
                    _hostedWindows[h] = updated;
                }
            }

            _lastOwnerDpi = targetDpi > 0 ? targetDpi : previousDpi;
            _lastClientClipKey = default;
            if (_currentHandle != IntPtr.Zero && NativeMethods.IsWindow(_currentHandle))
            {
                ResizeCurrentWindow();
                DiagnosticLogService.WriteActivityEvent(
                    $"host-dpi-recalibrated target={targetDpi} prev={previousDpi} count={_hostedWindows.Count} unstable={pendingOverlays.Count}");
            }
        }
        catch (Exception error)
        {
            DiagnosticLogService.WriteErrorEvent("host-dpi-observation", error);
        }
    }

    private static bool SameSize(NativeMethods.RECT a, NativeMethods.RECT b)
        => a.Width == b.Width && a.Height == b.Height;

    private void RecordDpiGeometry(string phase)
    {
        if (!DiagnosticLogService.IsDetailedTraceEnabled) return;
        if (!IsReady || _currentHandle == IntPtr.Zero
            || !_hostedWindows.TryGetValue(_currentHandle, out var state)
            || !NativeMethods.IsWindow(_currentHandle))
            return;
        var hwnd = _currentHandle;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var hasRect = NativeMethods.GetWindowRect(hwnd, out var rect);
        var hasFrame = NativeMethods.TryGetExtendedFrameBounds(hwnd, out var frame);
        var hasHostRect = NativeMethods.GetClientRect(_hostHandle, out var hostRect);
        var regionKind = NativeMethods.GetWindowRgnBox(hwnd, out var region);
        var root = GetOwnerRoot();
        var hostDpi = root == IntPtr.Zero ? 0 : NativeMethods.GetDpiForWindow(root);
        DiagnosticLogService.WriteDebugEvent(
            $"host-dpi-snapshot phase={phase} hostDpi={hostDpi} clientDpi={NativeMethods.GetDpiForWindow(hwnd)} " +
            $"rect={(hasRect ? FormatRect(rect) : "unavailable")} frame={(hasFrame ? FormatRect(frame) : "unavailable")} " +
            $"host={(hasHostRect ? FormatRect(hostRect) : "unavailable")} regionKind={regionKind} " +
            $"region={FormatRect(region)} cachedInsets={state.Insets} parked={IsParkedOffScreen(hwnd)}", (int)pid);
    }

    private static string FormatRect(NativeMethods.RECT rect)
        => $"{rect.Left},{rect.Top},{rect.Right},{rect.Bottom}";

    private void FlushTrailingLocationRechecks(object? sender, EventArgs e)
    {
        _locationTrailingTimer.Stop();
        Volatile.Write(ref _trailingTimerQueued, 0);
        foreach (var hwnd in _trailingLocationRechecks.Keys.ToArray())
        {
            _trailingLocationRechecks.TryRemove(hwnd, out _);
            if (!_hostedWindows.ContainsKey(hwnd) || !NativeMethods.IsWindow(hwnd)) continue;
            try { EnforceHostedWindow(hwnd); }
            catch (Exception error)
            {
                DiagnosticLogService.WriteErrorEvent("host-location-trailing", error);
            }
        }
        if (!_trailingLocationRechecks.IsEmpty) _locationTrailingTimer.Start();
    }

    public void SetCenterInHost(IntPtr handle, bool centerInHost)
    {
        if (!_hostedWindows.TryGetValue(handle, out var state) || state.CenterInHost == centerInHost) return;
        _hostedWindows[handle] = state with { CenterInHost = centerInHost };
        _lastClientClipKey = default;
        if (_currentHandle == handle) ResizeCurrentWindow();
    }

    /// <summary>
    /// True only while the manager itself or its displayed native client owns
    /// the foreground. Background overlays must not compete with Chrome or
    /// another unrelated application for global Z order.
    /// </summary>
    private bool IsManagerForegroundWindow(IntPtr foreground, IntPtr clientHandle)
    {
        if (foreground == IntPtr.Zero) return false;
        if (clientHandle != IntPtr.Zero && foreground == clientHandle) return true;
        var root = GetOwnerRoot();
        if (root != IntPtr.Zero && foreground == root) return true;
        return _taskbarAnchorHandle != IntPtr.Zero && foreground == _taskbarAnchorHandle;
    }

    public bool IsManagerContextForeground
        => IsManagerForegroundWindow(NativeMethods.GetForegroundWindow(), _currentHandle);

    public void EnsureShellAboveClient()
    {
        if (_ownerMinimized || _modalDialogSuppressionCount != 0 || IsZOrderSuppressed) return;
        var ownerRoot = GetOwnerRoot();
        if (ownerRoot == IntPtr.Zero || !NativeMethods.IsWindow(ownerRoot)) return;
        if (_currentHandle != IntPtr.Zero && NativeMethods.IsWindow(_currentHandle)
            && IsHolePunchActiveFor(_currentHandle))
        {
            if (IsClientHung(_currentHandle, "ensure-shell")) return;
            ApplyHolePunchShell(_currentHandle);
            NativeMethods.SetWindowPos(ownerRoot, NativeMethods.HWND_TOP, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            NativeMethods.SetWindowPos(_currentHandle, ownerRoot, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        else
        {
            NativeMethods.SetWindowPos(ownerRoot, NativeMethods.HWND_TOP, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    private readonly FailureThrottle _hungWindowThrottle = new(TimeSpan.FromSeconds(15));

    private bool IsClientHung(IntPtr handle, string operation)
    {
        if (handle == IntPtr.Zero || !NativeMethods.IsHungAppWindow(handle))
            return false;
        if (_hungWindowThrottle.ShouldReport($"{operation}:{handle.ToInt64():X}", DateTime.UtcNow))
        {
            NativeMethods.GetWindowThreadProcessId(handle, out var pid);
            DiagnosticLogService.WriteActivityEvent($"host-client-hung operation={operation} hwnd=0x{handle.ToInt64():X}", (int)pid);
        }
        return true;
    }

    public bool AttachWindow(IntPtr handle, bool makeActive, bool disableMaximize = false, bool centerInHost = false)
    {
        if (ReconnectDiagnostics.Active) ReconnectDiagnostics.Write($"host attach request hwnd=0x{handle.ToInt64():X} ready={IsReady} makeActive={makeActive} valid={NativeMethods.IsWindow(handle)}");
        if (!IsReady || handle == IntPtr.Zero || !NativeMethods.IsWindow(handle) || IsClientHung(handle, "attach"))
        {
            return false;
        }

        var newlyHosted = !_hostedWindows.ContainsKey(handle);
        var previousHandle = _currentHandle;
        if (newlyHosted)
        {
            var originalOwner = NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER);
            var originalParent = NativeMethods.GetParent(handle);
            var originalStyle = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_STYLE);
            var originalExStyle = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE);
            var wasMinimized = (originalStyle.ToInt64() & NativeMethods.WS_MINIMIZE) != 0;
            NativeMethods.RECT originalRect;
            if (wasMinimized)
            {
                var placement = new NativeMethods.WINDOWPLACEMENT { length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
                if (NativeMethods.GetWindowPlacement(handle, ref placement)
                    && placement.rcNormalPosition.Width > 0 && placement.rcNormalPosition.Height > 0)
                    originalRect = placement.rcNormalPosition;
                else if (!NativeMethods.GetWindowRect(handle, out originalRect))
                    return false;
            }
            else if (!NativeMethods.GetWindowRect(handle, out originalRect))
            {
                return false;
            }

            var nativeChrome = NativeMethods.CaptureNativeChromeState(handle);
            var ownerRoot = GetClientOwnerRoot();
            var backgroundShowCommand = wasMinimized
                ? NativeMethods.SW_SHOWNOACTIVATE : NativeMethods.SW_SHOWNA;
            var prevForeground = !makeActive ? NativeMethods.GetForegroundWindow() : IntPtr.Zero;

            var insetReferenceRect = originalRect;
            // Measure top-level DWM frame insets BEFORE SetParent so both window rect
            // and extended frame bounds share the exact same desktop coordinate system (T4).
            var measuredInsets = CalculateHostInsets(handle, insetReferenceRect);

            // Attempt true cross-process SetParent + WS_CHILD embedding first (no floating overlay,
            // no hole-punching). Strip WS_MINIMIZE via ChildEmbedPolicy BEFORE reparenting so a
            // minimized background client restores cleanly without stealing foreground focus.
            var childEmbedded = false;
            var childStyle = ChildEmbedPolicy.CreateChildStyle(originalStyle);
            var childExStyle = ChildEmbedPolicy.CreateChildExtendedStyle(originalExStyle);
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_STYLE, childStyle);
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, childExStyle);
            NativeMethods.SetParent(handle, _hostHandle);
            if (NativeMethods.GetParent(handle) == _hostHandle)
            {
                childEmbedded = true;
                TryEnableDwmNcDisabled(handle, disable: true);
                NativeMethods.SetWindowRgn(handle, IntPtr.Zero, true);
                NativeMethods.SetWindowPos(
                    handle,
                    IntPtr.Zero,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                    | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE
                    | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW);
                if (!makeActive && prevForeground != IntPtr.Zero && NativeMethods.IsWindow(prevForeground)
                    && NativeMethods.GetForegroundWindow() != prevForeground)
                {
                    NativeMethods.SetForegroundWindow(prevForeground);
                }
                DiagnosticLogService.WriteActivityEvent($"host-child-embed-ok hwnd=0x{handle.ToInt64():X}");
            }
            else
            {
                // Roll back style and fall back to legacy top-level overlay hosting.
                NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_STYLE, originalStyle);
                NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, originalExStyle);
                if (!makeActive && ownerRoot != IntPtr.Zero)
                    NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWLP_HWNDPARENT, ownerRoot);
                NativeMethods.ShowWindow(handle, makeActive ? NativeMethods.SW_RESTORE : backgroundShowCommand);
                if (wasMinimized && NativeMethods.GetWindowRect(handle, out var restoredRect)
                    && restoredRect.Width > 0 && restoredRect.Height > 0)
                {
                    insetReferenceRect = restoredRect;
                    measuredInsets = CalculateHostInsets(handle, insetReferenceRect);
                }
            }

            var state = new HostedWindowState(
                originalOwner,
                originalStyle,
                originalExStyle,
                originalRect,
                measuredInsets,
                nativeChrome,
                disableMaximize,
                centerInHost,
                childEmbedded,
                originalParent);

            if (!childEmbedded)
            {
                NativeMethods.ApplyNativeChromeState(handle, nativeChrome);
                NativeMethods.SetWindowLongPtr(
                    handle,
                    NativeMethods.GWL_STYLE,
                    CreateOverlayStyle(state.Style, isVisible: true, disableMaximize: state.DisableMaximize));
                NativeMethods.SetWindowLongPtr(
                    handle,
                    NativeMethods.GWL_EXSTYLE,
                    CreateOverlayExtendedStyle(state.ExtendedStyle));
                if (makeActive && ownerRoot != IntPtr.Zero)
                {
                    NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWLP_HWNDPARENT, ownerRoot);
                }
                var attachZOrderFlags = !IsZOrderSuppressed
                    && IsManagerForegroundWindow(NativeMethods.GetForegroundWindow(), handle)
                    ? 0u
                    : NativeMethods.SWP_NOZORDER;
                NativeMethods.SetWindowPos(
                    handle,
                    NativeMethods.HWND_TOP,
                    0,
                    0,
                    0,
                    0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                    | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED | attachZOrderFlags);
                NativeMethods.SetWindowRgn(handle, IntPtr.Zero, true);
            }
            if (!_hostedWindows.TryAdd(handle, state)) return false;
        }

        var displayed = makeActive ? ShowOnly(handle) : ParkWindowOffScreen(handle);
        if (displayed && VerifyHostedWindow(handle, makeActive)) return true;

        TraceTransitionFailure(handle, "attach-verification");
        if (newlyHosted)
        {
            // Do not report an invisible/off-screen client as attached. Restore its
            // desktop state before forgetting it, and retain it for shutdown retry
            // if the restoration itself fails.
            DetachWindow(handle, bringToFront: false);
            if (previousHandle != IntPtr.Zero && NativeMethods.IsWindow(previousHandle))
                ShowOnly(previousHandle);
        }
        return false;
    }

    public bool ShowOnly(IntPtr handle)
    {
        if (!_hostedWindows.ContainsKey(handle) || !NativeMethods.IsWindow(handle))
        {
            return false;
        }
        // Check hung state BEFORE mutating _currentHandle or parking the currently
        // active window so a hung target never blanks out the healthy window (T12).
        if (IsClientHung(handle, "show")) return false;

        if (_holePunchOwnerTarget != IntPtr.Zero && _holePunchOwnerTarget != handle)
        {
            RestoreSolidShell();
        }

        var ownerRoot = GetOwnerRoot();
        ParkHostedWindows(exceptHandle: handle);

        var previousCurrent = _currentHandle;
        _currentHandle = handle;
        if (_hostedWindows.TryGetValue(handle, out var showState) && showState.IsChildHosted)
        {
            RestoreSolidShell();
            if (!_ownerMinimized && _modalDialogSuppressionCount == 0)
            {
                var alreadyActiveAndVisible = previousCurrent == handle
                    && NativeMethods.GetParent(handle) == _hostHandle
                    && NativeMethods.IsWindowVisible(handle)
                    && !IsParkedOffScreen(handle);
                if (!alreadyActiveAndVisible)
                {
                    _lastChildScreenPos.TryRemove(handle, out _);
                    ResizeCurrentWindow();
                    NativeMethods.ShowWindowAsync(handle, NativeMethods.SW_SHOW);
                    NotifyChildActive(handle, active: true);
                    SyncChildScreenPosition(handle, force: true);
                    ScheduleChildActiveReinforcement(handle);
                    ScheduleChildHostVerification(handle, expectActive: true);
                }
                RestoreOwnedLoginDialog(handle);
            }
            return NativeMethods.IsWindow(handle) && NativeMethods.GetParent(handle) == _hostHandle;
        }
        if (!_ownerMinimized && _modalDialogSuppressionCount == 0)
        {
            _lastClientClipKey = default;
            ResizeCurrentWindow();
            NativeMethods.GetWindowThreadProcessId(handle, out var showPid);
            var showStarted = Stopwatch.GetTimestamp();
            NativeMethods.ShowWindow(handle, NativeMethods.SW_SHOW);
            LogSlowNativeCall("selected-show", showStarted, (int)showPid);
            var insertAfter = IsHolePunchActiveFor(handle) && ownerRoot != IntPtr.Zero
                ? ownerRoot
                : NativeMethods.HWND_TOP;
            var zOrderFlags = IsHolePunchActiveFor(handle) || ShouldPromoteCurrentWindow()
                ? 0u
                : NativeMethods.SWP_NOZORDER;
            var positionStarted = Stopwatch.GetTimestamp();
            NativeMethods.SetWindowPos(handle, insertAfter, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW | zOrderFlags);
            LogSlowNativeCall("selected-position", positionStarted, (int)showPid);
            ScheduleActivation(handle);
            RestoreOwnedLoginDialog(handle);
        }
        var visible = RefreshHostedWindow(handle, skipResizeAndShow: true);
        if (!visible) TraceTransitionFailure(handle, "show-verification");
        return visible;
    }

    public bool RefreshHostedWindow(IntPtr handle) => RefreshHostedWindow(handle, skipResizeAndShow: false);

    private bool RefreshHostedWindow(IntPtr handle, bool skipResizeAndShow)
    {
        if (!_hostedWindows.ContainsKey(handle) || !NativeMethods.IsWindow(handle)
            || _hostHandle == IntPtr.Zero || _currentHandle != handle
            || IsClientHung(handle, "refresh"))
        {
            return false;
        }

        if (_hostedWindows.TryGetValue(handle, out var refreshState) && refreshState.IsChildHosted)
        {
            if (!_ownerMinimized && _modalDialogSuppressionCount == 0)
            {
                if (!skipResizeAndShow)
                {
                    ResizeCurrentWindow();
                    NativeMethods.ShowWindowAsync(handle, NativeMethods.SW_SHOW);
                }
                NotifyChildActive(handle, active: true);
                SyncChildScreenPosition(handle, force: true);
            }
            return NativeMethods.IsWindow(handle) && NativeMethods.GetParent(handle) == _hostHandle;
        }
        if (!_ownerMinimized && _modalDialogSuppressionCount == 0)
        {
            NativeMethods.GetWindowThreadProcessId(handle, out var refreshPid);
            if (!skipResizeAndShow)
            {
                ResizeCurrentWindow();
                var showStarted = Stopwatch.GetTimestamp();
                NativeMethods.ShowWindow(handle, NativeMethods.SW_SHOW);
                LogSlowNativeCall("refresh-show", showStarted, (int)refreshPid);
            }
            var redrawStarted = Stopwatch.GetTimestamp();
            var redrawn = NativeMethods.RedrawWindow(handle, IntPtr.Zero, IntPtr.Zero,
                NativeMethods.RDW_INVALIDATE | NativeMethods.RDW_ERASE
                | NativeMethods.RDW_FRAME);
            LogSlowNativeCall("refresh-redraw", redrawStarted, (int)refreshPid);
            if (!redrawn) TraceTransitionFailure(handle, "redraw-failed");
            // Redraw of Qt's top-level HWND can clear a previously valid region.
            RepairSelectedClipIfNeeded(handle);
            return redrawn && VerifyHostedWindow(handle, active: true);
        }
        return true;
    }

    private void ParkHostedWindows(IntPtr exceptHandle = default)
    {
        var clientOwnerRoot = GetClientOwnerRoot();
        var popupSnapshot = _hostedWindows.Count > 1 ? CapturePopupWindowSnapshot() : null;
        foreach (var hostedHandle in _hostedWindows.Keys)
        {
            if (hostedHandle == exceptHandle || !NativeMethods.IsWindow(hostedHandle)) continue;
            if (IsClientHung(hostedHandle, "park")) continue;
            if (_hostedWindows.TryGetValue(hostedHandle, out var parkState) && parkState.IsChildHosted)
            {
                NotifyChildActive(hostedHandle, active: false);
                ParkWindowOffScreen(hostedHandle, popupSnapshot);
                continue;
            }
            if (clientOwnerRoot != IntPtr.Zero
                && NativeMethods.GetWindow(hostedHandle, NativeMethods.GW_OWNER) != clientOwnerRoot)
            {
                NativeMethods.SetWindowLongPtr(hostedHandle, NativeMethods.GWLP_HWNDPARENT, clientOwnerRoot);
            }
            ParkWindowOffScreen(hostedHandle, popupSnapshot);
        }
    }

    public bool RecoverAfterSessionUnlock(IntPtr handle)
    {
        if (handle != _currentHandle || _ownerMinimized || _modalDialogSuppressionCount != 0
            || !_hostedWindows.ContainsKey(handle) || !NativeMethods.IsWindow(handle)
            || IsClientHung(handle, "unlock-recover")) return false;
        // A long Windows session lock can leave the clipped native surface stale.
        // Rebuild only the selected window's region after WPF has laid out the host.
        // The cached clip key must be dropped or ResizeCurrentWindow would skip re-applying it.
        _lastClientClipKey = default;
        if (!NativeMethods.SetWindowRgn(handle, IntPtr.Zero, true))
        {
            TraceTransitionFailure(handle, "unlock-region-clear");
            return false;
        }
        return RefreshHostedWindow(handle);
    }

    public void ActivateCurrentWindow()
    {
        if (_currentHandle != IntPtr.Zero && !_ownerMinimized
            && _modalDialogSuppressionCount == 0
            && _hostedWindows.TryGetValue(_currentHandle, out var state)
            && NativeMethods.IsWindow(_currentHandle))
        {
            if (state.IsChildHosted)
            {
                NotifyChildActive(_currentHandle, active: true);
                SyncChildScreenPosition(_currentHandle);
                return;
            }
            ActivateHostedWindow(_currentHandle);
        }
    }

    public void UpdateOverlayBounds() => ResizeCurrentWindow();

    public void HandleOwnerWindowStateChanged(bool minimized)
    {
        _ownerMinimized = minimized;
        if (minimized)
        {
            RestoreSolidShell();
            ParkHostedWindows();
            return;
        }

        if (_modalDialogSuppressionCount == 0
            && _currentHandle != IntPtr.Zero && NativeMethods.IsWindow(_currentHandle)
            && !IsClientHung(_currentHandle, "minimize-restore"))
        {
            if (_hostedWindows.TryGetValue(_currentHandle, out var restoreState) && restoreState.IsChildHosted)
            {
                _lastChildScreenPos.TryRemove(_currentHandle, out _);
                ResizeCurrentWindow();
                NativeMethods.ShowWindowAsync(_currentHandle, NativeMethods.SW_SHOW);
                NotifyChildActive(_currentHandle, active: true);
                SyncChildScreenPosition(_currentHandle);
                RestoreOwnedLoginDialog(_currentHandle, "minimize-restore");
                return;
            }
            _lastClientClipKey = default;
            ResizeCurrentWindow();
            NativeMethods.ShowWindow(_currentHandle, NativeMethods.SW_SHOW);
            RestoreOwnedLoginDialog(_currentHandle, "minimize-restore");
            ScheduleActivation(_currentHandle);
        }
    }

    public void HideAll()
    {
        RestoreSolidShell();
        ParkHostedWindows();
        _currentHandle = IntPtr.Zero;
    }

    public void SuspendForModalDialog()
    {
        _modalDialogSuppressionCount++;
        if (_modalDialogSuppressionCount != 1) return;

        RestoreSolidShell();
        ParkHostedWindows();
    }

    public void ResumeAfterModalDialog()
    {
        if (_modalDialogSuppressionCount == 0) return;

        _modalDialogSuppressionCount--;
        if (_modalDialogSuppressionCount != 0 || _ownerMinimized
            || _currentHandle == IntPtr.Zero || !NativeMethods.IsWindow(_currentHandle)
            || IsClientHung(_currentHandle, "modal-resume")) return;

        if (_hostedWindows.TryGetValue(_currentHandle, out var resumeState) && resumeState.IsChildHosted)
        {
            _lastChildScreenPos.TryRemove(_currentHandle, out _);
            ResizeCurrentWindow();
            NativeMethods.ShowWindowAsync(_currentHandle, NativeMethods.SW_SHOW);
            NotifyChildActive(_currentHandle, active: true);
            SyncChildScreenPosition(_currentHandle);
            RestoreOwnedLoginDialog(_currentHandle, "modal-resume");
            return;
        }

        _lastClientClipKey = default;
        ResizeCurrentWindow();
        NativeMethods.ShowWindow(_currentHandle, NativeMethods.SW_SHOW);
        var ownerRoot = GetOwnerRoot();
        var insertAfter = IsHolePunchActiveFor(_currentHandle) && ownerRoot != IntPtr.Zero
            ? ownerRoot
            : NativeMethods.HWND_TOP;
        var zOrderFlags = IsHolePunchActiveFor(_currentHandle) || ShouldPromoteCurrentWindow()
            ? 0u
            : NativeMethods.SWP_NOZORDER;
        NativeMethods.SetWindowPos(_currentHandle, insertAfter, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
            | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW | zOrderFlags);
        ScheduleActivation(_currentHandle);
        RestoreOwnedLoginDialog(_currentHandle, "modal-resume");
    }

    /// <summary>
    /// 临时抑制嵌入窗口的置顶与激活（用于宿主弹出自有对话框的场景）。
    /// 若不抑制，窗口锁定定时器会在对话框弹出期间反复把客户端窗口 SetWindowPos(HWND_TOP)，
    /// 导致对话框被顶到嵌入窗口之下。
    /// </summary>
    public bool IsHostedWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        return _hostedWindows.ContainsKey(root);
    }

    public void SuspendOverlayZOrder() => _zOrderSuppressionCount++;

    public void ResumeOverlayZOrder()
    {
        if (_zOrderSuppressionCount == 0) return;
        _zOrderSuppressionCount--;
    }

    private bool IsZOrderSuppressed => _zOrderSuppressionCount > 0;

    private bool ShouldPromoteCurrentWindow()
        => !IsZOrderSuppressed
           && IsManagerForegroundWindow(NativeMethods.GetForegroundWindow(), _currentHandle);

    public bool DetachWindow(IntPtr handle, bool bringToFront = true)
    {
        if (!_hostedWindows.TryGetValue(handle, out var state)) return false;
        if (_holePunchOwnerTarget == handle || _currentHandle == handle)
        {
            RestoreSolidShell();
        }
        if (!NativeMethods.IsWindow(handle))
        {
            RemoveHostedTracking(handle);
            return true;
        }

        var width = Math.Max(720, state.Rect.Width);
        var height = Math.Max(560, state.Rect.Height);
        var (left, top) = ClampRestoreOrigin(handle, state.Rect.Left, state.Rect.Top, width, height);

        if (IsClientHung(handle, "detach"))
        {
            // Never block JNest shutdown or detach on a hung client thread, but DO detach
            // WS_CHILD parentship via SetParent (T2 / R1). If reparent verification succeeds
            // (stillChild == false), remove tracking and return true so EnforceHostedWindow
            // never re-embeds or parks the popped-out window when the client unfreezes.
            var detached = false;
            if (state.IsChildHosted)
            {
                TryEnableDwmNcDisabled(handle, disable: false);
                var restoredStyle = ChildEmbedPolicy.CreateRestoredTopLevelStyle(state.Style);
                NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, state.ExtendedStyle);
                NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_STYLE, restoredStyle);
                var targetParent = state.OriginalParent != IntPtr.Zero && NativeMethods.IsWindow(state.OriginalParent)
                    ? state.OriginalParent
                    : IntPtr.Zero;
                _ = NativeMethods.SetParent(handle, targetParent);
                var stillChild = NativeMethods.IsChild(_hostHandle, handle)
                    || NativeMethods.GetParent(handle) == _hostHandle;
                detached = !stillChild;
                DiagnosticLogService.WriteActivityEvent(
                    $"host-detach-hung-reparent hwnd=0x{handle.ToInt64():X} stillChild={stillChild} detached={detached}");
            }
            else
            {
                NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWLP_HWNDPARENT, state.Owner);
                NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_STYLE, state.Style);
                NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, state.ExtendedStyle);
                const long volatileStyle = NativeMethods.WS_VISIBLE | NativeMethods.WS_MINIMIZE
                    | NativeMethods.WS_MAXIMIZE;
                var ownerRestored = NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER) == state.Owner;
                var exStyleRestored = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE) == state.ExtendedStyle;
                var styleRestored = ((NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_STYLE).ToInt64()
                    ^ state.Style.ToInt64()) & ~volatileStyle) == 0;
                detached = ownerRestored && exStyleRestored && styleRestored;
                DiagnosticLogService.WriteActivityEvent(
                    $"host-detach-hung-overlay hwnd=0x{handle.ToInt64():X} ownerRestored={ownerRestored} styleRestored={styleRestored} exStyleRestored={exStyleRestored} detached={detached}");
            }
            NativeMethods.SetWindowPos(handle, IntPtr.Zero, left, top, width, height,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE
                | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW
                | NativeMethods.SWP_ASYNCWINDOWPOS);
            NativeMethods.ShowWindowAsync(handle, NativeMethods.SW_SHOWNOACTIVATE);
            ReleaseOwnedLoginDialog(handle, asyncShow: true);
            if (detached)
            {
                RemoveHostedTracking(handle);
                return true;
            }
            DiagnosticLogService.WriteActivityEvent(
                $"host-detach-hung-retained hwnd=0x{handle.ToInt64():X} childHosted={state.IsChildHosted} detached=False");
            return false;
        }

        if (state.IsChildHosted)
        {
            // Restore top-level classic style BEFORE detaching SetParent so the
            // child HWND is never destroyed when the host container closes.
            TryEnableDwmNcDisabled(handle, disable: false);
            var restoredStyle = ChildEmbedPolicy.CreateRestoredTopLevelStyle(state.Style);
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, state.ExtendedStyle);
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_STYLE, restoredStyle);
            var targetParent = state.OriginalParent != IntPtr.Zero && NativeMethods.IsWindow(state.OriginalParent)
                ? state.OriginalParent
                : IntPtr.Zero;
            NativeMethods.SetParent(handle, targetParent);
            NativeMethods.SetWindowRgn(handle, IntPtr.Zero, true);
            NativeMethods.ApplyNativeChromeState(handle, state.ChromeState);
            NativeMethods.ShowWindow(handle,
                bringToFront ? NativeMethods.SW_RESTORE : NativeMethods.SW_SHOWNOACTIVATE);
            NativeMethods.SetWindowPos(handle,
                bringToFront ? NativeMethods.HWND_TOP : IntPtr.Zero,
                left, top, width, height,
                (bringToFront ? 0u : NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE)
                | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW);
            ReleaseOwnedLoginDialog(handle);
            var detached = !NativeMethods.IsChild(_hostHandle, handle)
                && NativeMethods.GetParent(handle) != _hostHandle;
            if (!detached)
            {
                TraceTransitionFailure(handle, "detach-child-reparent");
                return false;
            }
            RemoveHostedTracking(handle);
            if (bringToFront) NativeMethods.SetForegroundWindow(handle);
            return true;
        }

        NativeMethods.ShowWindow(handle, NativeMethods.SW_HIDE);
        var regionCleared = NativeMethods.SetWindowRgn(handle, IntPtr.Zero, true);
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWLP_HWNDPARENT, state.Owner);
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_STYLE, state.Style);
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, state.ExtendedStyle);
        NativeMethods.ApplyNativeChromeState(handle, state.ChromeState);

        NativeMethods.ShowWindow(handle,
            bringToFront ? NativeMethods.SW_RESTORE : NativeMethods.SW_SHOWNOACTIVATE);
        var positioned = NativeMethods.SetWindowPos(handle,
            bringToFront ? NativeMethods.HWND_TOP : IntPtr.Zero,
            left, top, width, height,
            (bringToFront ? 0u : NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE)
            | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW);
        if (!regionCleared || !positioned || !VerifyStandaloneWindow(handle, state))
        {
            TraceTransitionFailure(handle, "detach-verification");
            ReleaseOwnedLoginDialog(handle);
            // Retain tracking on failure so caller can retry or shutdown can force-recover (T3).
            return false;
        }

        ReleaseOwnedLoginDialog(handle);
        RemoveHostedTracking(handle);
        if (bringToFront) NativeMethods.SetForegroundWindow(handle);
        return true;
    }

    private void RemoveHostedTracking(IntPtr handle)
    {
        _hostedWindows.TryRemove(handle, out _);
        _lastLocationEventTicks.TryRemove(handle, out _);
        _lastClipRepairTicks.TryRemove(handle, out _);
        _trailingLocationRechecks.TryRemove(handle, out _);
        _lastChildScreenPos.TryRemove(handle, out _);
        if (_currentHandle == handle) _currentHandle = IntPtr.Zero;
    }

    private static (int Left, int Top) ClampRestoreOrigin(IntPtr handle, int left, int top, int width, int height)
    {
        var anchorX = left < -10000 ? 120 : left;
        var anchorY = top < -10000 ? 120 : top;
        var monitor = NativeMethods.MonitorFromPoint(
            new NativeMethods.POINT { X = anchorX + Math.Min(width, 200) / 2, Y = anchorY + Math.Min(height, 200) / 2 },
            NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
            monitor = NativeMethods.MonitorFromWindow(handle, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            var work = info.rcWork;
            var maxLeft = Math.Max(work.Left, work.Right - Math.Min(width, work.Width));
            var maxTop = Math.Max(work.Top, work.Bottom - Math.Min(height, work.Height));
            anchorX = Math.Clamp(anchorX, work.Left, maxLeft);
            anchorY = Math.Clamp(anchorY, work.Top, maxTop);
        }
        return (anchorX, anchorY);
    }

    /// <summary>Forget a dead or reused HWND without changing the window now using that handle.</summary>
    public bool ForgetWindow(IntPtr handle)
    {
        if (_holePunchOwnerTarget == handle || _currentHandle == handle)
        {
            RestoreSolidShell();
        }
        if (!_hostedWindows.TryRemove(handle, out _)) return false;
        _lastLocationEventTicks.TryRemove(handle, out _);
        _lastClipRepairTicks.TryRemove(handle, out _);
        _trailingLocationRechecks.TryRemove(handle, out _);
        if (_currentHandle == handle) _currentHandle = IntPtr.Zero;
        return true;
    }

    public void DetachAll()
    {
        RestoreSolidShell();
        foreach (var handle in _hostedWindows.Keys.ToArray()) DetachWindow(handle, false);
        foreach (var owner in _hiddenDialogs.Keys.ToArray()) ReleaseOwnedLoginDialog(owner);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        var style = unchecked((int)(NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE
            | NativeMethods.WS_CLIPCHILDREN | NativeMethods.WS_CLIPSIBLINGS));
        _hostHandle = NativeMethods.CreateWindowEx(0, "static", string.Empty, style,
            0, 0, 1, 1, hwndParent.Handle, IntPtr.Zero,
            NativeMethods.GetModuleHandle(null), IntPtr.Zero);
        if (_hostHandle == IntPtr.Zero) throw new InvalidOperationException("无法创建本地窗口容器。");
        var ownerDpi = NativeMethods.GetDpiForWindow(hwndParent.Handle);
        if (ownerDpi > 0) _lastOwnerDpi = ownerDpi;
        StartWindowLockMonitoring();
        return new HandleRef(this, _hostHandle);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        StopWindowLockMonitoring();
        DetachAll();
        if (hwnd.Handle != IntPtr.Zero) NativeMethods.DestroyWindow(hwnd.Handle);
        _hostHandle = IntPtr.Zero;
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        ResizeCurrentWindow();
    }

    private void ResizeCurrentWindow()
    {
        if (_modalDialogSuppressionCount != 0 || _ownerMinimized
            || _hostHandle == IntPtr.Zero || _currentHandle == IntPtr.Zero
            || !NativeMethods.IsWindow(_currentHandle)
            || IsClientHung(_currentHandle, "resize")
            || !NativeMethods.GetClientRect(_hostHandle, out var hostRect)
            || !_hostedWindows.TryGetValue(_currentHandle, out var state)) return;

        var origin = new NativeMethods.POINT();
        if (!NativeMethods.ClientToScreen(_hostHandle, ref origin)) return;

        if (state.IsChildHosted)
        {
            RestoreSolidShell();
            if (NativeMethods.IsIconic(_currentHandle) || NativeMethods.IsZoomed(_currentHandle))
            {
                NativeMethods.ShowWindowAsync(_currentHandle, NativeMethods.SW_RESTORE);
            }
            if (state.CenterInHost)
            {
                var childW = Math.Max(1, Math.Min(state.Rect.Width, hostRect.Width));
                var childH = Math.Max(1, Math.Min(state.Rect.Height, hostRect.Height));
                var childX = Math.Max(0, (hostRect.Width - childW) / 2);
                var childY = Math.Max(0, (hostRect.Height - childH) / 2);
                NativeMethods.SetWindowPos(
                    _currentHandle,
                    IntPtr.Zero,
                    childX,
                    childY,
                    childW,
                    childH,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_ASYNCWINDOWPOS);
            }
            else
            {
                // Compensate for WeChat Qt's own non-client invisible resize frame (typically
                // ~7px on left/right/bottom even under WS_CHILD), matching FocusWindow's
                // nc_insets() expansion. Do NOT fall back to cached top-level state.Insets when
                // MeasureChildNcInsets returns all-zero (zero-border clients like WhatsApp, T4).
                var ins = GetChildHostInsets(_currentHandle);
                var childX = -ins.Left;
                var childY = -ins.Top;
                var childW = Math.Max(1, hostRect.Width + ins.Left + ins.Right);
                var childH = Math.Max(1, hostRect.Height + ins.Top + ins.Bottom);
                // Pure async SetWindowPos without SWP_FRAMECHANGED prevents cross-process
                // SetParent resize deadlocks with WeChat Qt / Electron message loops.
                NativeMethods.SetWindowPos(
                    _currentHandle,
                    IntPtr.Zero,
                    childX,
                    childY,
                    childW,
                    childH,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_ASYNCWINDOWPOS);
            }
            SyncChildScreenPosition(_currentHandle);
            return;
        }

        var target = CalculateHostedBounds(state, hostRect, origin);
        var zOrderFlags = ShouldPromoteCurrentWindow() ? 0u : NativeMethods.SWP_NOZORDER;
        if (state.CenterInHost)
        {
            RestoreSolidShell();
            var ownerRootCentered = GetOwnerRoot();
            if (ownerRootCentered != IntPtr.Zero
                && NativeMethods.GetWindow(_currentHandle, NativeMethods.GW_OWNER) != ownerRootCentered)
            {
                NativeMethods.SetWindowLongPtr(_currentHandle, NativeMethods.GWLP_HWNDPARENT, ownerRootCentered);
            }
            // Compact WeChat login windows have native size constraints.
            // Never request workspace-sized dimensions or crop this dialog.
            NativeMethods.SetWindowPos(_currentHandle, NativeMethods.HWND_TOP,
                target.Left, target.Top, target.Width, target.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED
                | NativeMethods.SWP_SHOWWINDOW | zOrderFlags);
            // Login windows retain their natural size. If WeChat grows/repositions the
            // HWND during login-to-main, never let its unmanaged surface escape the host.
            // Measure the actual native window bounds after SetWindowPos so min-track
            // size overrides are clipped accurately.
            var actual = NativeMethods.GetWindowRect(_currentHandle, out var measured)
                && measured.Width > 0 && measured.Height > 0
                ? measured : target;
            var visibleLeft = Math.Max(0, origin.X - actual.Left);
            var visibleTop = Math.Max(0, origin.Y - actual.Top);
            var visibleRight = Math.Min(actual.Width, origin.X + hostRect.Width - actual.Left);
            var visibleBottom = Math.Min(actual.Height, origin.Y + hostRect.Height - actual.Top);
            if (visibleLeft == 0 && visibleTop == 0
                && visibleRight == actual.Width && visibleBottom == actual.Height)
            {
                NativeMethods.SetWindowRgn(_currentHandle, IntPtr.Zero, true);
            }
            else if (visibleRight > visibleLeft && visibleBottom > visibleTop)
            {
                var region = NativeMethods.CreateRectRgn(
                    visibleLeft, visibleTop, visibleRight, visibleBottom);
                if (region != IntPtr.Zero
                    && !NativeMethods.SetWindowRgn(_currentHandle, region, true))
                    NativeMethods.DeleteObject(region);
            }
            return;
        }

        // Hole-punch shell: keep MainWindow physically ABOVE the active client with
        // a rectangular cutout over ClientArea so client DWM shadows are occluded.
        ApplyHolePunchShell(_currentHandle);
        var insets = state.Insets;
        var clipKey = (_currentHandle, hostRect.Width, hostRect.Height, insets);
        var clipChanged = clipKey != _lastClientClipKey;
        if (clipChanged)
        {
            NativeMethods.ApplySquareCornersForHolePunch(_currentHandle);
        }
        var width = Math.Max(1, hostRect.Width + insets.Left + insets.Right);
        var height = Math.Max(1, hostRect.Height + insets.Top + insets.Bottom);
        var ownerRoot = GetOwnerRoot();
        var insertAfter = ownerRoot != IntPtr.Zero ? ownerRoot : NativeMethods.HWND_TOP;
        var swpFlags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW
            | (clipChanged ? NativeMethods.SWP_FRAMECHANGED : 0u);
        NativeMethods.SetWindowPos(_currentHandle, insertAfter,
            origin.X - insets.Left, origin.Y - insets.Top, width, height, swpFlags);
        if (clipChanged)
        {
            ApplyClipRegion(_currentHandle, hostRect.Width, hostRect.Height, insets);
            _lastClientClipKey = clipKey;
        }
    }

    private bool IsHolePunchActiveFor(IntPtr handle)
        => !_ownerMinimized && _modalDialogSuppressionCount == 0
           && handle != IntPtr.Zero && handle == _currentHandle
           && _hostedWindows.TryGetValue(handle, out var state)
           && !state.IsChildHosted
           && !state.CenterInHost;

    private bool HasExpectedOwnership(IntPtr handle, bool selected, HostedWindowState state)
    {
        var ownerRoot = GetOwnerRoot();
        var clientOwnerRoot = GetClientOwnerRoot();
        if (ownerRoot == IntPtr.Zero || clientOwnerRoot == IntPtr.Zero) return false;
        if (selected && !_ownerMinimized && _modalDialogSuppressionCount == 0)
        {
            if (state.CenterInHost)
            {
                var solidOwner = _taskbarAnchorHandle != IntPtr.Zero && NativeMethods.IsWindow(_taskbarAnchorHandle)
                    ? _taskbarAnchorHandle
                    : IntPtr.Zero;
                return NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER) == ownerRoot
                    && NativeMethods.GetWindow(ownerRoot, NativeMethods.GW_OWNER) == solidOwner;
            }
            var expectedClientOwner = _taskbarAnchorHandle != IntPtr.Zero ? clientOwnerRoot : IntPtr.Zero;
            return NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER) == expectedClientOwner
                && NativeMethods.GetWindow(ownerRoot, NativeMethods.GW_OWNER) == handle;
        }
        return NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER) == clientOwnerRoot;
    }

    private void RestoreSolidShell()
    {
        var ownerRoot = GetOwnerRoot();
        if (ownerRoot == IntPtr.Zero || !NativeMethods.IsWindow(ownerRoot))
        {
            _holePunchOwnerTarget = IntPtr.Zero;
            _lastOwnerHoleKey = default;
            return;
        }

        var solidOwner = _taskbarAnchorHandle != IntPtr.Zero && NativeMethods.IsWindow(_taskbarAnchorHandle)
            ? _taskbarAnchorHandle
            : IntPtr.Zero;
        if (NativeMethods.GetWindow(ownerRoot, NativeMethods.GW_OWNER) != solidOwner)
        {
            NativeMethods.SetWindowLongPtr(ownerRoot, NativeMethods.GWLP_HWNDPARENT, solidOwner);
        }
        if (_holePunchOwnerTarget != IntPtr.Zero || _lastOwnerHoleKey != default)
        {
            NativeMethods.SetWindowRgn(ownerRoot, IntPtr.Zero, true);
        }
        _holePunchOwnerTarget = IntPtr.Zero;
        _lastOwnerHoleKey = default;
        _lastClientClipKey = default;
    }

    private void ApplyHolePunchShell(IntPtr clientHandle)
    {
        var ownerRoot = GetOwnerRoot();
        if (ownerRoot == IntPtr.Zero || _hostHandle == IntPtr.Zero
            || !NativeMethods.IsWindow(ownerRoot) || !NativeMethods.IsWindow(clientHandle))
        {
            RestoreSolidShell();
            return;
        }

        // 3-layer acyclic ownership chain:
        //   Anchor (GW_OWNER=0, taskbar) <- Client (WS_EX_TOOLWINDOW) <- MainWindow (hole-punch shell)
        var expectedClientOwner = _taskbarAnchorHandle != IntPtr.Zero && NativeMethods.IsWindow(_taskbarAnchorHandle)
            ? _taskbarAnchorHandle
            : IntPtr.Zero;
        if (NativeMethods.GetWindow(clientHandle, NativeMethods.GW_OWNER) != expectedClientOwner)
        {
            NativeMethods.SetWindowLongPtr(clientHandle, NativeMethods.GWLP_HWNDPARENT, expectedClientOwner);
        }
        if (NativeMethods.GetWindow(ownerRoot, NativeMethods.GW_OWNER) != clientHandle)
        {
            NativeMethods.SetWindowLongPtr(ownerRoot, NativeMethods.GWLP_HWNDPARENT, clientHandle);
        }
        _holePunchOwnerTarget = clientHandle;

        if (!NativeMethods.GetWindowRect(ownerRoot, out var ownerRect)
            || !NativeMethods.GetWindowRect(_hostHandle, out var hostRect))
        {
            return;
        }

        var holeL = Math.Clamp(hostRect.Left - ownerRect.Left, 0, ownerRect.Width);
        var holeT = Math.Clamp(hostRect.Top - ownerRect.Top, 0, ownerRect.Height);
        var holeR = Math.Clamp(hostRect.Right - ownerRect.Left, holeL, ownerRect.Width);
        var holeB = Math.Clamp(hostRect.Bottom - ownerRect.Top, holeT, ownerRect.Height);
        var isMaximized = (NativeMethods.GetWindowLongPtr(ownerRoot, NativeMethods.GWL_STYLE).ToInt64()
            & NativeMethods.WS_MAXIMIZE) != 0;
        var dpi = NativeMethods.GetDpiForWindow(ownerRoot);
        var key = (ownerRect.Width, ownerRect.Height, holeL, holeT, holeR, holeB, isMaximized, dpi);
        if (key == _lastOwnerHoleKey)
        {
            return;
        }

        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var cornerDiameter = isMaximized ? 0 : Math.Max(2, (int)Math.Round(20.0 * scale));
        var outerRgn = cornerDiameter > 0
            ? NativeMethods.CreateRoundRectRgn(0, 0, ownerRect.Width + 1, ownerRect.Height + 1, cornerDiameter, cornerDiameter)
            : NativeMethods.CreateRectRgn(0, 0, ownerRect.Width, ownerRect.Height);
        if (outerRgn == IntPtr.Zero) return;

        // Inset the cutout by the 1-DIP anti-aliased WPF border so the GDI region edge
        // sits cleanly behind the smooth rounded stroke (outer radius 8 DIP -> inner radius 7 DIP).
        var borderPx = Math.Max(1, (int)Math.Round(1.0 * scale));
        var innerL = Math.Min(holeR, holeL + borderPx);
        var innerT = Math.Min(holeB, holeT + borderPx);
        var innerR = Math.Max(innerL + 1, holeR - borderPx);
        var innerB = Math.Max(innerT + 1, holeB - borderPx);
        var innerDiameter = Math.Max(2, (int)Math.Round(14.0 * scale));
        var holeRgn = NativeMethods.CreateRoundRectRgn(
            innerL, innerT, innerR + 1, innerB + 1, innerDiameter, innerDiameter);
        if (holeRgn == IntPtr.Zero)
        {
            NativeMethods.DeleteObject(outerRgn);
            return;
        }

        var combined = NativeMethods.CombineRgn(outerRgn, outerRgn, holeRgn, NativeMethods.RGN_DIFF);
        NativeMethods.DeleteObject(holeRgn);
        if (combined == 0 || !NativeMethods.SetWindowRgn(ownerRoot, outerRgn, true))
        {
            NativeMethods.DeleteObject(outerRgn);
            return;
        }

        _lastOwnerHoleKey = key;
    }

    /// <summary>
    /// 裁剪窗口区域：裁掉超出容器客户区的不可见缩放边框与 DWM 阴影，避免溢出。
    /// </summary>
    private static void ApplyClipRegion(
        IntPtr handle,
        int clientWidth,
        int clientHeight,
        HostInsets insets)
    {
        var width = Math.Max(1, clientWidth + insets.Left + insets.Right);
        var height = Math.Max(1, clientHeight + insets.Top + insets.Bottom);
        var right = Math.Max(insets.Left + 1, width - insets.Right);
        var bottom = Math.Max(insets.Top + 1, height - insets.Bottom);
        var region = NativeMethods.CreateRectRgn(insets.Left, insets.Top, right, bottom);
        if (region == IntPtr.Zero || !NativeMethods.SetWindowRgn(handle, region, true))
        {
            if (region != IntPtr.Zero) NativeMethods.DeleteObject(region);
        }
    }

    private void EnforceHostedWindows()
    {
        if (_hostHandle == IntPtr.Zero) return;
        var tickStart = Stopwatch.GetTimestamp();
        // Only enumerate desktop windows for popup hiding when at least one non-selected
        // hosted window is not yet parked off-screen; idle parked windows skip 1s EnumWindows.
        var needsPopupSnapshot = false;
        if (_hostedWindows.Count > 1)
        {
            foreach (var h in _hostedWindows.Keys)
            {
                var isSelected = _currentHandle == h && !_ownerMinimized && _modalDialogSuppressionCount == 0;
                if (!isSelected && NativeMethods.IsWindow(h) && !IsParkedOffScreen(h))
                {
                    needsPopupSnapshot = true;
                    break;
                }
            }
        }
        var popupSnapshot = needsPopupSnapshot ? CapturePopupWindowSnapshot() : null;
        foreach (var handle in _hostedWindows.Keys)
        {
            if (!NativeMethods.IsWindow(handle))
            {
                if (_holePunchOwnerTarget == handle || _currentHandle == handle) RestoreSolidShell();
                _hostedWindows.TryRemove(handle, out _);
                _lastLocationEventTicks.TryRemove(handle, out _);
                _lastClipRepairTicks.TryRemove(handle, out _);
                _trailingLocationRechecks.TryRemove(handle, out _);
                if (_currentHandle == handle) _currentHandle = IntPtr.Zero;
                continue;
            }
            EnforceHostedWindow(handle, popupSnapshot);
        }
        LogSlowNativeCall("enforce-tick", tickStart);
    }

    private static PopupWindowSnapshot? CapturePopupWindowSnapshot()
    {
        var snapshot = new PopupWindowSnapshot();
        var started = Stopwatch.GetTimestamp();
        var enumerated = NativeMethods.EnumWindows((handle, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(handle, out var processId);
            snapshot.Add(handle, processId);
            return true;
        }, IntPtr.Zero);
        LogSlowNativeCall("popup-enumerate", started);
        // If the shared capture failed, preserve the old live per-owner scan.
        return enumerated ? snapshot : null;
    }

    private static void LogSlowNativeCall(string operation, long started, int processId = 0)
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
        if (elapsed >= TimeSpan.FromMilliseconds(100))
        {
            DiagnosticLogService.WriteActivityEvent(
                $"host-native-slow operation={operation} elapsedMs={elapsed.TotalMilliseconds:F0}", processId);
        }
    }

    private void EnforceHostedWindow(IntPtr handle, PopupWindowSnapshot? popupSnapshot = null)
    {
        if (!_hostedWindows.TryGetValue(handle, out var state) || !NativeMethods.IsWindow(handle)) return;
        if (IsClientHung(handle, "enforce")) return;
        var selected = _currentHandle == handle && !_ownerMinimized
            && _modalDialogSuppressionCount == 0;
        if (state.IsChildHosted)
        {
            if (!selected)
            {
                if (!IsParkedOffScreen(handle))
                {
                    NotifyChildActive(handle, active: false);
                    ParkWindowOffScreen(handle, popupSnapshot);
                }
                return;
            }
            if (NativeMethods.GetParent(handle) != _hostHandle)
            {
                NativeMethods.SetParent(handle, _hostHandle);
            }
            // CaptionOverlayWindow handles all top-right Minimize / Maximize / Close / Pin
            // clicks directly. Never let passive child state changes (IsIconic / IsZoomed /
            // !IsWindowVisible during re-attach, login-card close, or tray clicks) minimize
            // or hide JNest to tray.
            if (NativeMethods.IsIconic(handle) || NativeMethods.IsZoomed(handle))
            {
                NativeMethods.ShowWindowAsync(handle, NativeMethods.SW_RESTORE);
            }
            if (!NativeMethods.IsWindowVisible(handle))
            {
                // Let centered login cards close/exit naturally when the user clicks
                // their own X button instead of forcing SW_SHOW (white flash).
                if (state.CenterInHost)
                {
                    return;
                }
                NativeMethods.ShowWindowAsync(handle, NativeMethods.SW_SHOW);
            }
            // Only re-issue SetWindowPos when the child actually drifted from the host
            // container, and NEVER spam WM_ACTIVATE every second (which resets WebView2 /
            // WhatsApp keyboard focus out of input boxes).
            if (IsParkedOffScreen(handle) || ChildNeedsRefit(handle, state))
            {
                ResizeCurrentWindow();
            }
            return;
        }
        // 托管窗口统一保持 WS_VISIBLE：选中的在容器内显示，非选中的停靠到屏幕外。
        // 若按 selected 清除 WS_VISIBLE，非选中窗口会被"隐藏"，其标题栏无法闪烁，
        // FlashWindowEx/HSHELL_FLASH 来消息通知会失效。真正的显隐区分交给停靠位置。
        var expectedStyle = CreateOverlayStyle(state.Style, isVisible: true, disableMaximize: state.DisableMaximize);
        if (NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_STYLE) != expectedStyle)
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_STYLE, expectedStyle);
        var expectedExStyle = CreateOverlayExtendedStyle(state.ExtendedStyle);
        if (NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE) != expectedExStyle)
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, expectedExStyle);
        var clientOwnerRoot = GetClientOwnerRoot();
        if (selected && !state.CenterInHost)
        {
            ApplyHolePunchShell(handle);
        }
        else if (selected && state.CenterInHost)
        {
            RestoreSolidShell();
            var ownerRootCentered = GetOwnerRoot();
            if (ownerRootCentered != IntPtr.Zero
                && NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER) != ownerRootCentered)
            {
                NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWLP_HWNDPARENT, ownerRootCentered);
            }
        }
        else if (clientOwnerRoot != IntPtr.Zero && NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER) != clientOwnerRoot)
        {
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWLP_HWNDPARENT, clientOwnerRoot);
        }
        if (!selected)
        {
            // 非选中窗口不 SW_HIDE，而是停靠到屏幕外并保持显示：SW_HIDE 会让窗口
            // 失去标题栏与任务栏按钮，客户端调用 FlashWindowEx 时无法闪烁，也就收不到
            // HSHELL_FLASH 来消息通知。屏幕外停靠后窗口对系统仍是"可见"的，标题栏闪烁
            // 能正常触发通知，而用户看不到它（屏幕外 + 最小化窗口栏外）。
            if (!IsParkedOffScreen(handle))
                ParkWindowOffScreen(handle, popupSnapshot);
            return;
        }
        if (!NativeMethods.IsWindowVisible(handle)) NativeMethods.ShowWindow(handle, NativeMethods.SW_SHOW);
        // 仅在窗口位置/尺寸偏离期望时强制归位（防微信自绘或拖拽破坏布局）；
        // ResizeCurrentWindow 使用接入时记录的 insets 并重设裁剪区域；
        // 运行中改变 DPI 后，这些 insets 不会随之重新测量。
        if (!TryGetExpectedBounds(state, out var expected) || !NativeMethods.GetWindowRect(handle, out var actual)
            || actual.Left != expected.Left || actual.Top != expected.Top
            || actual.Width != expected.Width || actual.Height != expected.Height)
        {
            ResizeCurrentWindow();
        }
        // Geometry may stay correct while Qt discards only the SetWindowRgn
        // clip. The old enforcement loop never repaired that state.
        RepairSelectedClipIfNeeded(handle);
    }

    private void RepairSelectedClipIfNeeded(IntPtr handle)
    {
        if (_currentHandle != handle || _ownerMinimized || _modalDialogSuppressionCount != 0
            || _hostHandle == IntPtr.Zero || !NativeMethods.IsWindow(handle)
            || !_hostedWindows.TryGetValue(handle, out var state) || state.CenterInHost
            || !NativeMethods.GetClientRect(_hostHandle, out var hostRect))
            return;

        var regionKind = NativeMethods.GetWindowRgnBox(handle, out var actualRegion);
        var expectedRegion = new NativeMethods.RECT
        {
            Left = state.Insets.Left,
            Top = state.Insets.Top,
            Right = state.Insets.Left + Math.Max(1, hostRect.Width),
            Bottom = state.Insets.Top + Math.Max(1, hostRect.Height)
        };
        if (HostedWindowHealthPolicy.HasExpectedClip(regionKind, actualRegion, expectedRegion))
        {
            _lastClipRepairTicks.TryRemove(handle, out _);
            return;
        }

        if (_lastClipRepairTicks.TryGetValue(handle, out var lastAttempt)
            && Stopwatch.GetElapsedTime(lastAttempt) < TimeSpan.FromSeconds(2))
            return;
        _lastClipRepairTicks[handle] = Stopwatch.GetTimestamp();
        ApplyClipRegion(handle, hostRect.Width, hostRect.Height, state.Insets);

        var afterKind = NativeMethods.GetWindowRgnBox(handle, out var afterRegion);
        NativeMethods.GetWindowThreadProcessId(handle, out var processId);
        DiagnosticLogService.WriteDebugEvent(
            () => $"host-clip-repair before={regionKind} after={afterKind} "
                + $"expected={FormatRect(expectedRegion)} actual={FormatRect(afterRegion)}",
            (int)processId);
    }

    // Distinguish failed clipping from a missing/disconnected native window.
    // This is deliberately restricted to a visible selected HWND with valid
    // ownership, extended style and exact host geometry, and only no-region.
    // A mismatched owner, HWND, style or position is still an attach failure.
    public bool IsSelectedWindowVisibleWithMissingClip(IntPtr handle)
    {
        if (_currentHandle != handle || _ownerMinimized || _modalDialogSuppressionCount != 0
            || !_hostedWindows.TryGetValue(handle, out var state) || state.CenterInHost
            || !NativeMethods.IsWindow(handle) || !NativeMethods.IsWindowVisible(handle)
            || !HasExpectedOwnership(handle, selected: true, state)
            || NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE)
                != CreateOverlayExtendedStyle(state.ExtendedStyle)
            || !NativeMethods.GetWindowRect(handle, out var actual)
            || !TryGetExpectedBounds(state, out var expected)
            || actual.Left != expected.Left || actual.Top != expected.Top
            || actual.Width != expected.Width || actual.Height != expected.Height)
            return false;
        var regionKind = NativeMethods.GetWindowRgnBox(handle, out _);
        return HostedWindowHealthPolicy.IsClipOnlyFailure(true, regionKind);
    }

    private static NativeMethods.RECT CalculateHostedBounds(
        HostedWindowState state, NativeMethods.RECT host, NativeMethods.POINT origin)
    {
        var insets = state.Insets;
        var winW = state.CenterInHost ? Math.Max(1, state.Rect.Width) :
            Math.Max(1, host.Width + insets.Left + insets.Right);
        var winH = state.CenterInHost ? Math.Max(1, state.Rect.Height) :
            Math.Max(1, host.Height + insets.Top + insets.Bottom);
        var x = state.CenterInHost ? origin.X + Math.Max(0, (host.Width - winW) / 2) : origin.X - insets.Left;
        var y = state.CenterInHost ? origin.Y + Math.Max(0, (host.Height - winH) / 2) : origin.Y - insets.Top;
        return new NativeMethods.RECT { Left = x, Top = y, Right = x + winW, Bottom = y + winH };
    }

    private bool TryGetExpectedBounds(HostedWindowState state, out NativeMethods.RECT bounds)
    {
        bounds = default;
        if (!NativeMethods.GetClientRect(_hostHandle, out var hostRect)) return false;
        var origin = new NativeMethods.POINT();
        if (!NativeMethods.ClientToScreen(_hostHandle, ref origin)) return false;
        bounds = CalculateHostedBounds(state, hostRect, origin);
        return true;
    }

    private bool VerifyHostedWindow(IntPtr handle, bool active)
    {
        if (!NativeMethods.IsWindow(handle)
            || !_hostedWindows.TryGetValue(handle, out var state)) return false;
        if (state.IsChildHosted)
        {
            // Child positioning and parking use SWP_ASYNCWINDOWPOS to prevent cross-process
            // message-loop deadlocks, so immediate synchronous GetWindowRect checks would
            // race with the client thread. Confirmed SetParent ownership is the synchronous
            // invariant; delayed verification confirms actual visibility / parking (R8).
            var parentOk = NativeMethods.GetParent(handle) == _hostHandle;
            if (parentOk) ScheduleChildHostVerification(handle, expectActive: active);
            return parentOk;
        }
        if (!NativeMethods.IsWindowVisible(handle)
            || !HasExpectedOwnership(handle, active, state)
            || NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE)
                != CreateOverlayExtendedStyle(state.ExtendedStyle)
            || !NativeMethods.GetWindowRect(handle, out var actual)) return false;
        if (!active) return IsParkedOffScreen(handle);
        if (_ownerMinimized || _modalDialogSuppressionCount != 0) return true;
        if (!TryGetExpectedBounds(state, out var expected)
            || actual.Left != expected.Left || actual.Top != expected.Top
            || actual.Width != expected.Width || actual.Height != expected.Height) return false;
        if (state.CenterInHost) return true;
        if (!NativeMethods.GetClientRect(_hostHandle, out var hostRect)) return false;
        var regionKind = NativeMethods.GetWindowRgnBox(handle, out var region);
        var expectedRegion = new NativeMethods.RECT
        {
            Left = state.Insets.Left,
            Top = state.Insets.Top,
            Right = state.Insets.Left + Math.Max(1, hostRect.Width),
            Bottom = state.Insets.Top + Math.Max(1, hostRect.Height)
        };
        return HostedWindowHealthPolicy.HasExpectedClip(regionKind, region, expectedRegion);
    }

    private void ScheduleChildHostVerification(IntPtr handle, bool expectActive)
    {
        if (handle == IntPtr.Zero || _hostHandle == IntPtr.Zero) return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await Task.Delay(180);
                if (_hostHandle == IntPtr.Zero
                    || !_hostedWindows.TryGetValue(handle, out var state)
                    || !state.IsChildHosted
                    || !NativeMethods.IsWindow(handle))
                {
                    return;
                }

                var parentOk = NativeMethods.GetParent(handle) == _hostHandle;
                var isSelected = _currentHandle == handle;
                var stateOk = expectActive && isSelected && !_ownerMinimized && _modalDialogSuppressionCount == 0
                    ? parentOk && NativeMethods.IsWindowVisible(handle) && !IsParkedOffScreen(handle)
                    : !expectActive && !isSelected
                        ? parentOk && IsParkedOffScreen(handle)
                        : parentOk;
                if (!stateOk)
                {
                    NativeMethods.GetWindowThreadProcessId(handle, out var pid);
                    var corrected = false;
                    if (parentOk && !IsClientHung(handle, "child-verify-correct"))
                    {
                        if (expectActive && isSelected && !_ownerMinimized && _modalDialogSuppressionCount == 0)
                        {
                            ResizeCurrentWindow();
                            NativeMethods.ShowWindowAsync(handle, NativeMethods.SW_SHOW);
                            corrected = true;
                        }
                        else if (!expectActive && !isSelected && !IsParkedOffScreen(handle))
                        {
                            ParkWindowOffScreen(handle);
                            corrected = true;
                        }
                    }
                    DiagnosticLogService.WriteActivityEvent(
                        $"host-child-verify-delayed-failed hwnd=0x{handle.ToInt64():X} expectActive={expectActive} parentOk={parentOk} visible={NativeMethods.IsWindowVisible(handle)} parked={IsParkedOffScreen(handle)} corrected={corrected}",
                        (int)pid);
                }
            }
            catch
            {
                // Best-effort delayed verification; never disrupt UI thread.
            }
        }, DispatcherPriority.Background);
    }

    private static bool VerifyStandaloneWindow(IntPtr handle, HostedWindowState state)
    {
        if (!NativeMethods.IsWindow(handle) || !NativeMethods.IsWindowVisible(handle)
            || NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER) != state.Owner
            || NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE) != state.ExtendedStyle
            || NativeMethods.GetWindowRgnBox(handle, out _) != 0
            || !NativeMethods.GetWindowRect(handle, out var rect)) return false;
        const long volatileStyle = NativeMethods.WS_VISIBLE | NativeMethods.WS_MINIMIZE
            | NativeMethods.WS_MAXIMIZE;
        if (((NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_STYLE).ToInt64()
            ^ state.Style.ToInt64()) & ~volatileStyle) != 0) return false;
        var monitor = NativeMethods.MonitorFromWindow(handle, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };
        return monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info)
            && Math.Min(rect.Right, info.rcWork.Right) - Math.Max(rect.Left, info.rcWork.Left) >= 50
            && Math.Min(rect.Bottom, info.rcWork.Bottom) - Math.Max(rect.Top, info.rcWork.Top) >= 50;
    }

    private static void TraceTransitionFailure(IntPtr handle, string action)
    {
        NativeMethods.GetWindowThreadProcessId(handle, out var pid);
        var hasRect = NativeMethods.GetWindowRect(handle, out var rect);
        var regionType = NativeMethods.GetWindowRgnBox(handle, out var region);
        var owner = NativeMethods.GetWindow(handle, NativeMethods.GW_OWNER);
        DiagnosticLogService.WriteActivityEvent(
            $"host-{action} hwnd=0x{handle.ToInt64():X} owner=0x{owner.ToInt64():X} "
            + $"visible={NativeMethods.IsWindowVisible(handle)} "
            + $"rect={(hasRect ? $"{rect.Left},{rect.Top},{rect.Right},{rect.Bottom}" : "unavailable")} "
            + $"region={regionType}:{region.Left},{region.Top},{region.Right},{region.Bottom} "
            + $"style=0x{NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_STYLE).ToInt64():X} "
            + $"exstyle=0x{NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64():X} "
            + $"dpi={NativeMethods.GetDpiForWindow(handle)}", (int)pid);
    }

    private void StartWindowLockMonitoring()
    {
        _moveSizeHook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_MOVESIZESTART,
            NativeMethods.EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero, _winEventCallback, 0, 0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        _locationHook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
            NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, _winEventCallback, 0, 0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        _dialogShowHook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_OBJECT_SHOW, NativeMethods.EVENT_OBJECT_HIDE,
            IntPtr.Zero, _winEventCallback, 0, 0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        PopupTrace(() => $"wechat-popup-hook-installed handle={_dialogShowHook} valid={_dialogShowHook != IntPtr.Zero} lastError={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        _windowLockTimer.Start();
    }

    private void StopWindowLockMonitoring()
    {
        ++_ownerDpiChangeGeneration;
        _windowLockTimer.Stop();
        _locationTrailingTimer.Stop();
        Volatile.Write(ref _trailingTimerQueued, 0);
        _trailingLocationRechecks.Clear();
        _lastLocationEventTicks.Clear();
        _lastChildScreenPos.Clear();
        _centeredPopups.Clear();
        if (_dialogShowHook != IntPtr.Zero) { NativeMethods.UnhookWinEvent(_dialogShowHook); _dialogShowHook = IntPtr.Zero; }
        foreach (var owner in _hiddenDialogs.Keys.ToArray()) ReleaseOwnedLoginDialog(owner);
        if (_moveSizeHook != IntPtr.Zero) { NativeMethods.UnhookWinEvent(_moveSizeHook); _moveSizeHook = IntPtr.Zero; }
        if (_locationHook != IntPtr.Zero) { NativeMethods.UnhookWinEvent(_locationHook); _locationHook = IntPtr.Zero; }
    }

    private void OnHostedWindowEvent(IntPtr hook, uint eventType, IntPtr window, int objectId,
        int childId, uint eventThread, uint eventTime)
    {
        if (window == IntPtr.Zero) return;
        if (eventType == NativeMethods.EVENT_OBJECT_SHOW)
        {
            if (objectId != NativeMethods.OBJID_WINDOW || childId != NativeMethods.CHILDID_SELF)
                return;
            if (_hiddenDialogs.Count > 0 && _hiddenDialogs.Values.Any(record => record.Hwnd == window))
            {
                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Send,
                        new Action(() => SuppressBackgroundDialogShow(window)));
                return;
            }
            // Center newly shown top-level child-process dialogs (e.g. WeChat Settings,
            // Chat Files, Image Viewer) that Qt otherwise places near (0,0) because the
            // embedded main HWND is WS_CHILD.
            if (_currentHandle != IntPtr.Zero && window != _currentHandle
                && !_ownerMinimized && !_hostedWindows.ContainsKey(window)
                && !_centeredPopups.ContainsKey(window)
                && _hostedWindows.TryGetValue(_currentHandle, out var activeState) && activeState.IsChildHosted)
            {
                NativeMethods.GetWindowThreadProcessId(window, out var popupPid);
                NativeMethods.GetWindowThreadProcessId(_currentHandle, out var currentPid);
                if (popupPid != 0 && popupPid == currentPid
                    && (NativeMethods.GetWindowLongPtr(window, NativeMethods.GWL_STYLE).ToInt64() & NativeMethods.WS_CHILD) == 0
                    && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                        new Action(() => TryCenterClientPopup(window)));
                }
            }
            return;
        }
        if (eventType == NativeMethods.EVENT_OBJECT_HIDE)
        {
            if (objectId == NativeMethods.OBJID_WINDOW && childId == NativeMethods.CHILDID_SELF)
            {
                _centeredPopups.TryRemove(window, out _);
            }
            return;
        }
        if (!_hostedWindows.ContainsKey(window)) return;
        if (eventType == NativeMethods.EVENT_OBJECT_LOCATIONCHANGE
            && (objectId != NativeMethods.OBJID_WINDOW || childId != NativeMethods.CHILDID_SELF))
        {
            return;
        }
        if (eventType == NativeMethods.EVENT_SYSTEM_MOVESIZESTART)
        {
            NativeMethods.PostMessage(window, NativeMethods.WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero);
            NativeMethods.PostMessage(window, NativeMethods.WM_EXITSIZEMOVE, IntPtr.Zero, IntPtr.Zero);
            if (_hostedWindows.TryGetValue(window, out var dragState) && dragState.IsChildHosted
                && window == _currentHandle
                && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Send,
                    new Action(() => ChildRequestedDragMove?.Invoke()));
            }
        }

        // EVENT_OBJECT_LOCATIONCHANGE 是全局高频事件，客户端窗口内部的控件动画、
        // 重绘、光标移动都会触发。对同一窗口做 200ms 节流，避免把 UI 线程淹没在
        // BeginInvoke + EnforceHostedWindow 的队列里（窗口重排时 GC 压力的主要来源）。
        if (eventType == NativeMethods.EVENT_OBJECT_LOCATIONCHANGE)
        {
            var now = Environment.TickCount64;
            if (_lastLocationEventTicks.TryGetValue(window, out var last) && now - last < 200)
            {
                _trailingLocationRechecks.TryAdd(window, 0);
                if (Interlocked.Exchange(ref _trailingTimerQueued, 1) == 0
                    && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Background,
                        new Action(() =>
                        {
                            if (!_locationTrailingTimer.IsEnabled)
                                _locationTrailingTimer.Start();
                        }));
                }
                return;
            }
            _lastLocationEventTicks[window] = now;
        }

        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => EnforceHostedWindow(window)));
    }

    private static IntPtr CreateOverlayStyle(IntPtr originalStyle, bool isVisible, bool disableMaximize)
    {
        var style = unchecked((long)(uint)originalStyle.ToInt64());
        // 保留 WS_CAPTION/WS_THICKFRAME：微信 4.x 与 WhatsApp 都是自绘窗口，原生标题栏
        // 并不会渲染出来，但 DWM 依赖这些位来计算 Extended Frame Bounds 与阴影。移除后
        // 反而会导致内容尺寸错位（悬浮感）与阴影溢出。真正的边界对齐交给 insets + SetWindowRgn。
        style &= ~(NativeMethods.WS_CHILD | NativeMethods.WS_MINIMIZE);
        if (disableMaximize) style &= ~NativeMethods.WS_MAXIMIZEBOX;
        if (isVisible) style |= NativeMethods.WS_VISIBLE;
        else style &= ~NativeMethods.WS_VISIBLE;
        return new IntPtr(style);
    }

    private static IntPtr CreateOverlayExtendedStyle(IntPtr originalExtendedStyle)
    {
        var style = unchecked((long)(uint)originalExtendedStyle.ToInt64());
        return new IntPtr(style & ~NativeMethods.WS_EX_APPWINDOW);
    }

    private void ScheduleActivation(IntPtr handle)
    {
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                var eligible = _currentHandle == handle && !_ownerMinimized
                    && _modalDialogSuppressionCount == 0 && !IsZOrderSuppressed;
                if (ReconnectDiagnostics.Active) ReconnectDiagnostics.Write($"activation queued hwnd=0x{handle.ToInt64():X} eligible={eligible} current=0x{_currentHandle.ToInt64():X} suppressed={IsZOrderSuppressed} foreground=0x{NativeMethods.GetForegroundWindow().ToInt64():X}");
                if (eligible) ActivateHostedWindow(handle);
            }));
    }

    private void ActivateHostedWindow(IntPtr handle)
    {
        if (IsZOrderSuppressed || IsClientHung(handle, "activate")) return;
        var root = GetOwnerRoot();
        var foreground = NativeMethods.GetForegroundWindow();
        var permitted = IsManagerForegroundWindow(foreground, handle);
        if (ReconnectDiagnostics.Active) ReconnectDiagnostics.Write($"activate hwnd=0x{handle.ToInt64():X} owner=0x{root.ToInt64():X} foreground=0x{foreground.ToInt64():X} permitted={permitted}");
        if (!permitted) return;
        // Avoid cross-process AttachThreadInput + synchronous SetActiveWindow/SetFocus:
        // coupling input queues lets a stalled client freeze JNest's UI thread.
        // Because JNest or the hosted client already owns foreground, SetForegroundWindow suffices.
        NativeMethods.SetForegroundWindow(handle);
    }

    private IntPtr GetOwnerRoot() => _hostHandle == IntPtr.Zero
        ? IntPtr.Zero : NativeMethods.GetAncestor(_hostHandle, NativeMethods.GA_ROOT);

    // 把非选中窗口"停靠"到屏幕外（-32000,-32000）并保持显示，而不是 SW_HIDE。
    // SW_HIDE 会移除窗口的标题栏与任务栏按钮，导致客户端 FlashWindowEx 无法闪烁、
    // HSHELL_FLASH 永远不触发；停靠后窗口对系统仍"可见"，标题栏闪烁能正常产生来消息通知。
    private bool ParkWindowOffScreen(IntPtr handle, PopupWindowSnapshot? popupSnapshot = null)
    {
        if (!NativeMethods.IsWindow(handle) || IsClientHung(handle, "park")) return false;
        NativeMethods.GetWindowThreadProcessId(handle, out var parkPid);
        PopupTrace(() => $"wechat-popup-park-enter hwnd={handle} pid={parkPid} current={_currentHandle} minimized={_ownerMinimized}", (int)parkPid);
        HideOwnedLoginDialog(handle, popupSnapshot);
        if (IsParkedOffScreen(handle)) return true;
        // 先移动到屏幕外再显示，避免窗口在原始（屏幕内）位置短暂闪现。
        var moveStarted = Stopwatch.GetTimestamp();
        var isChild = _hostedWindows.TryGetValue(handle, out var parkState) && parkState.IsChildHosted;
        var parkFlags = NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER
            | (isChild ? NativeMethods.SWP_ASYNCWINDOWPOS : 0u);
        var moved = NativeMethods.SetWindowPos(handle, IntPtr.Zero, -32000, -32000, 0, 0, parkFlags);
        LogSlowNativeCall("park-move", moveStarted, (int)parkPid);
        var showStarted = Stopwatch.GetTimestamp();
        if (isChild)
            NativeMethods.ShowWindowAsync(handle, NativeMethods.SW_SHOWNOACTIVATE);
        else
            NativeMethods.ShowWindow(handle, NativeMethods.SW_SHOWNOACTIVATE);
        LogSlowNativeCall("park-show", showStarted, (int)parkPid);
        return moved && (isChild || IsParkedOffScreen(handle));
    }

    // Only the verified compact Qt duplicate-login prompt owned by this HWND.
    // The main WeChat HWND remains visible so taskbar flash notifications work.
    private void HideOwnedLoginDialog(IntPtr owner, PopupWindowSnapshot? popupSnapshot = null)
    {
        if (_updatingDialogs || !NativeMethods.IsWindow(owner))
        {
            PopupTrace(() => $"wechat-popup-scan-skipped owner={owner} updating={_updatingDialogs} valid={NativeMethods.IsWindow(owner)}");
            return;
        }
        if (_hiddenDialogs.TryGetValue(owner, out var saved))
        {
            if (!IsValidOwnedDialog(saved))
                _hiddenDialogs.Remove(owner);
            else
            {
                // ParkWindowOffScreen explicitly means this owner is entering
                // background; do not consult the stale _currentHandle.
                if (NativeMethods.IsWindowVisible(saved.Hwnd))
                {
                    _updatingDialogs = true;
                    try
                    {
                        HideWithTrace(saved.Hwnd, "park-existing", saved.Pid);
                        LogLoginDialog("hide-park-existing", saved);
                    }
                    finally { _updatingDialogs = false; }
                }
                return;
            }
        }

        NativeMethods.GetWindowThreadProcessId(owner, out var ownerPid);
        int candidates = 0;
        bool InspectPopup(IntPtr popup, IntPtr _)
        {
            if (popup == owner) return true;
            NativeMethods.GetWindowThreadProcessId(popup, out var popupPid);
            if (popupPid != ownerPid) return true;
            candidates++;
            var actualOwner = NativeMethods.GetWindow(popup, NativeMethods.GW_OWNER);
            var visible = NativeMethods.IsWindowVisible(popup);
            var len = NativeMethods.GetWindowTextLength(popup);
            var titleBuffer = new System.Text.StringBuilder(Math.Clamp(len + 2, 2, 256));
            NativeMethods.GetWindowText(popup, titleBuffer, titleBuffer.Capacity);
            var title = titleBuffer.ToString().Trim();
            var classBuffer = new System.Text.StringBuilder(128);
            NativeMethods.GetClassName(popup, classBuffer, classBuffer.Capacity);
            var cls = classBuffer.ToString();
            var gotRect = NativeMethods.GetWindowRect(popup, out var bounds);
            // Compare the compact-dialog signature in 96-DPI units. Keep the
            // original RECT for later physical-coordinate restoration.
            var dpi = NativeMethods.GetDpiForWindow(popup);
            var scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var logicalWidth = bounds.Width / scale;
            var logicalHeight = bounds.Height / scale;
            var reason = actualOwner != owner ? "owner-mismatch"
                : !visible ? "not-visible"
                : len is < 1 or > 16 || title != "Weixin" ? "title-mismatch"
                : cls != "Qt51514QWindowIcon" ? "class-mismatch"
                : !gotRect || logicalWidth < 130 || logicalWidth >= 600
                    || logicalHeight < 80 || logicalHeight >= 400 ? "size-mismatch" : "MATCH";
            PopupTrace(() => $"wechat-popup-candidate hwnd={popup} pid={popupPid} gwOwner={actualOwner} expectedOwner={owner} title={title} class={cls} size={bounds.Width}x{bounds.Height} dpi={dpi} logicalSize={logicalWidth:F1}x{logicalHeight:F1} visible={visible} decision={reason}", (int)popupPid);
            if (reason != "MATCH") return true;
            var record = new HiddenDialogRecord(popup, (int)popupPid, owner, bounds);
            _hiddenDialogs[owner] = record;
            _updatingDialogs = true;
            try
            {
                HideWithTrace(popup, "park-new", record.Pid);
                LogLoginDialog("hide-park-new", record);
            }
            finally { _updatingDialogs = false; }
            return false;
        }

        if (popupSnapshot is null)
        {
            var started = Stopwatch.GetTimestamp();
            NativeMethods.EnumWindows(InspectPopup, IntPtr.Zero);
            LogSlowNativeCall("popup-enumerate-live", started, (int)ownerPid);
        }
        else
        {
            foreach (var popup in popupSnapshot.ForProcess(ownerPid))
            {
                if (!InspectPopup(popup, IntPtr.Zero)) break;
            }
        }
        PopupTrace(() => $"wechat-popup-scan-done owner={owner} pid={ownerPid} samePidCandidates={candidates}", (int)ownerPid);
    }

    private bool IsValidOwnedDialog(HiddenDialogRecord record)
    {
        if (!NativeMethods.IsWindow(record.OwnerHwnd) || !NativeMethods.IsWindow(record.Hwnd)
            || NativeMethods.GetWindow(record.Hwnd, NativeMethods.GW_OWNER) != record.OwnerHwnd)
            return false;
        NativeMethods.GetWindowThreadProcessId(record.Hwnd, out var pid);
        NativeMethods.GetWindowThreadProcessId(record.OwnerHwnd, out var ownerPid);
        return pid == (uint)record.Pid && ownerPid == pid;
    }

    private void SuppressBackgroundDialogShow(IntPtr popup)
    {
        NativeMethods.GetWindowThreadProcessId(popup, out var hookPid);
        var inRecords = _hiddenDialogs.Values.Any(v => v.Hwnd == popup);
        PopupTrace(() => $"wechat-popup-hook-show hwnd={popup} pid={hookPid} recorded={inRecords} updating={_updatingDialogs}", (int)hookPid);
        if (_updatingDialogs)
        {
            PopupTrace(() => $"wechat-popup-hook-result hwnd={popup} action=ignored-updating", (int)hookPid);
            return;
        }
        foreach (var pair in _hiddenDialogs.ToArray())
        {
            var record = pair.Value;
            if (record.Hwnd != popup) continue;
            if (!IsValidOwnedDialog(record))
            {
                _hiddenDialogs.Remove(pair.Key);
                return;
            }
            // Both conditions required: recorded and still owned, AND owner is background.
            if (_currentHandle == record.OwnerHwnd && !_ownerMinimized && _modalDialogSuppressionCount == 0) { PopupTrace(() => $"wechat-popup-hook-result hwnd={popup} action=ignored-foreground", record.Pid); return; }
            if (!NativeMethods.IsWindowVisible(popup)) { PopupTrace(() => $"wechat-popup-hook-result hwnd={popup} action=ignored-invisible", record.Pid); return; }
            _updatingDialogs = true;
            try
            {
                HideWithTrace(popup, "hook", record.Pid);
                LogLoginDialog("hide-hook", record);
            }
            finally { _updatingDialogs = false; }
            PopupTrace(() => $"wechat-popup-hook-result hwnd={popup} action=rehidden", record.Pid);
            return;
        }
        PopupTrace(() => $"wechat-popup-hook-result hwnd={popup} action=ignored-unrecorded", (int)hookPid);
    }

    private void RestoreOwnedLoginDialog(IntPtr owner, string reason = "switch-back")
    {
        PopupTrace(() => $"wechat-popup-restore-enter owner={owner} reason={reason} recorded={_hiddenDialogs.ContainsKey(owner)}");
        if (!_hiddenDialogs.Remove(owner, out var record) || !IsValidOwnedDialog(record)) return;
        _updatingDialogs = true;
        try
        {
            var showStarted = Stopwatch.GetTimestamp();
            var wasVisible = IsClientHung(record.Hwnd, "dialog-restore")
                ? NativeMethods.ShowWindowAsync(record.Hwnd, NativeMethods.SW_SHOW)
                : NativeMethods.ShowWindow(record.Hwnd, NativeMethods.SW_SHOW);
            LogSlowNativeCall("dialog-restore-show", showStarted, record.Pid);
            PopupTrace(() => $"wechat-popup-show-result hwnd={record.Hwnd} owner={owner} reason={reason} previousVisible={wasVisible} nowVisible={NativeMethods.IsWindowVisible(record.Hwnd)}", record.Pid);
            LogLoginDialog("show-restore", record);
            if (!NativeMethods.GetWindowRect(record.Hwnd, out var now)
                || !NativeMethods.GetWindowRect(owner, out var hostBounds)) return;
            // Snapshot remains a reference, not an absolute coordinate to restore.
            var drifted = now.Left < hostBounds.Left - 30 || now.Top < hostBounds.Top - 30
                || now.Right > hostBounds.Right + 30 || now.Bottom > hostBounds.Bottom + 30;
            if (drifted)
            {
                var x = hostBounds.Left + (hostBounds.Width - now.Width) / 2;
                var y = hostBounds.Top + (hostBounds.Height - now.Height) / 2;
                NativeMethods.SetWindowPos(record.Hwnd, IntPtr.Zero, x, y, 0, 0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER
                    | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }
        }
        finally { _updatingDialogs = false; }
    }

    private void ReleaseOwnedLoginDialog(IntPtr owner, bool asyncShow = false)
    {
        if (!_hiddenDialogs.Remove(owner, out var record) || !IsValidOwnedDialog(record)) return;
        if (asyncShow)
            NativeMethods.ShowWindowAsync(record.Hwnd, NativeMethods.SW_SHOW);
        else
            NativeMethods.ShowWindow(record.Hwnd, NativeMethods.SW_SHOW);
        LogLoginDialog("show-release", record);
    }

    private static void PopupTrace(Func<string> createMessage, int pid = 0)
        => DiagnosticLogService.WriteDebugEvent(createMessage, pid);

    private static void HideWithTrace(IntPtr hwnd, string cause, int pid)
    {
        var hideStarted = Stopwatch.GetTimestamp();
        var previousVisible = NativeMethods.IsHungAppWindow(hwnd)
            ? NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_HIDE)
            : NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
        LogSlowNativeCall("dialog-hide", hideStarted, pid);
        PopupTrace(() => $"wechat-popup-hide-result hwnd={hwnd} reason={cause} previousVisible={previousVisible} nowVisible={NativeMethods.IsWindowVisible(hwnd)}", pid);
    }

    private static void LogLoginDialog(string action, HiddenDialogRecord record)
    {
        DiagnosticLogService.WriteActivityEvent(
            $"wechat-popup-{action} hwnd={record.Hwnd} owner={record.OwnerHwnd} pid={record.Pid}",
            record.Pid);
    }

    private static bool IsParkedOffScreen(IntPtr handle)
    {
        // WS_CHILD windows parked at client (-32000, -32000) report screen coordinates of
        // (hostOrigin.X - 32000, hostOrigin.Y - 32000), which can exceed -32000 on positive
        // monitor coordinates. Use -16000 as the off-screen threshold for both child and top-level.
        return NativeMethods.GetWindowRect(handle, out var rect) && rect.Left <= -16000 && rect.Top <= -16000;
    }

    private bool ChildNeedsRefit(IntPtr handle, HostedWindowState state)
    {
        if (_hostHandle == IntPtr.Zero || !NativeMethods.GetClientRect(_hostHandle, out var hostRect)
            || !NativeMethods.GetWindowRect(handle, out var childRect))
            return false;
        if (state.CenterInHost) return false;
        var ins = GetChildHostInsets(handle);
        var expectedW = Math.Max(1, hostRect.Width + ins.Left + ins.Right);
        var expectedH = Math.Max(1, hostRect.Height + ins.Top + ins.Bottom);
        if (Math.Abs(childRect.Width - expectedW) > 2 || Math.Abs(childRect.Height - expectedH) > 2)
            return true;
        // Also verify child origin matches host screen origin minus insets (T12).
        var origin = new NativeMethods.POINT { X = 0, Y = 0 };
        if (NativeMethods.ClientToScreen(_hostHandle, ref origin))
        {
            var expectedLeft = origin.X - ins.Left;
            var expectedTop = origin.Y - ins.Top;
            if (Math.Abs(childRect.Left - expectedLeft) > 2 || Math.Abs(childRect.Top - expectedTop) > 2)
                return true;
        }
        return false;
    }

    private void TryCenterClientPopup(IntPtr popup)
    {
        if (popup == IntPtr.Zero || !NativeMethods.IsWindow(popup) || !NativeMethods.IsWindowVisible(popup)
            || _centeredPopups.ContainsKey(popup) || _ownerMinimized || _currentHandle == IntPtr.Zero)
            return;
        var ownerRoot = GetOwnerRoot();
        if (ownerRoot == IntPtr.Zero || !NativeMethods.GetWindowRect(ownerRoot, out var ownerRect)
            || !NativeMethods.GetWindowRect(popup, out var popupRect))
            return;
        // Convert to logical DIPs so high-DPI popup menus (e.g. WeChat's bottom-left
        // 155x200 DIP menu at 200% scaling) are never mistaken for large dialogs.
        var dpi = NativeMethods.GetDpiForWindow(popup);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var logicalW = popupRect.Width / scale;
        var logicalH = popupRect.Height / scale;
        if (logicalW < 360 || logicalH < 300)
            return;
        if (_centeredPopups.Count > 32)
        {
            foreach (var stale in _centeredPopups.Keys.ToArray())
            {
                if (!NativeMethods.IsWindow(stale)) _centeredPopups.TryRemove(stale, out _);
            }
        }
        _centeredPopups[popup] = 0;

        var ownerCenterX = ownerRect.Left + ownerRect.Width / 2;
        var ownerCenterY = ownerRect.Top + ownerRect.Height / 2;
        var popupCenterX = popupRect.Left + popupRect.Width / 2;
        var popupCenterY = popupRect.Top + popupRect.Height / 2;
        var driftedTopLeft = popupRect.Left < ownerRect.Left - 20 || popupRect.Top < ownerRect.Top - 20
            || Math.Abs(popupCenterX - ownerCenterX) > 140 || Math.Abs(popupCenterY - ownerCenterY) > 140;
        if (!driftedTopLeft) return;

        var targetX = ownerCenterX - popupRect.Width / 2;
        var targetY = ownerCenterY - popupRect.Height / 2;
        var monitor = NativeMethods.MonitorFromWindow(ownerRoot, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            var work = info.rcWork;
            targetX = Math.Clamp(targetX, work.Left, Math.Max(work.Left, work.Right - popupRect.Width));
            targetY = Math.Clamp(targetY, work.Top, Math.Max(work.Top, work.Bottom - popupRect.Height));
        }
        NativeMethods.SetWindowPos(popup, IntPtr.Zero, targetX, targetY, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_ASYNCWINDOWPOS);
    }

    // Trim 6 DIP past the measured non-client left inset only for WeChat or clients with
    // non-zero left insets (S7), so WeChat 4.x's internal client-edge HTLEFT resize strip
    // stays clipped while zero-border clients (e.g. WhatsApp) remain left/right symmetrical.
    private static HostInsets GetChildHostInsets(IntPtr handle)
    {
        var ins = MeasureChildNcInsets(handle);
        if (ins.Left <= 0 && !IsWeChatChildWindow(handle))
            return ins;
        var dpi = NativeMethods.GetDpiForWindow(handle);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var extraLeftTrimPx = (int)Math.Ceiling(6.0 * scale);
        return ins with { Left = ins.Left + extraLeftTrimPx };
    }

    private static bool IsWeChatChildWindow(IntPtr handle)
    {
        var className = NativeMethods.GetWindowClassName(handle);
        return className.Contains("WeChat", StringComparison.OrdinalIgnoreCase)
            || className.Contains("Weixin", StringComparison.OrdinalIgnoreCase)
            || className.Contains("Qt5", StringComparison.OrdinalIgnoreCase)
            || className.Contains("Qt6", StringComparison.OrdinalIgnoreCase);
    }

    private static HostInsets MeasureChildNcInsets(IntPtr handle)
    {
        if (!NativeMethods.GetWindowRect(handle, out var wr)
            || !NativeMethods.GetClientRect(handle, out var cr))
            return default;
        var origin = new NativeMethods.POINT();
        if (!NativeMethods.ClientToScreen(handle, ref origin))
            return default;
        return new HostInsets(
            Math.Clamp(origin.X - wr.Left, 0, 32),
            Math.Clamp(origin.Y - wr.Top, 0, 32),
            Math.Clamp(wr.Right - (origin.X + cr.Right), 0, 32),
            Math.Clamp(wr.Bottom - (origin.Y + cr.Bottom), 0, 32));
    }

    // 计算顶层窗口四周不可见的 DWM 缩放边框宽度（Extended Frame Bounds 与窗口矩形之差）。
    // 按窗口实际 DPI 动态放宽上限，适配 200%-300% 高分屏边框厚度。
    private static HostInsets CalculateHostInsets(IntPtr handle, NativeMethods.RECT originalRect)
    {
        if (!NativeMethods.TryGetExtendedFrameBounds(handle, out var frame)) return new HostInsets(0, 0, 0, 0);
        var dpi = NativeMethods.GetDpiForWindow(handle);
        var maxInset = Math.Max(20, (int)Math.Ceiling(20.0 * (dpi > 0 ? dpi : 96u) / 96.0));
        return new HostInsets(
            Math.Clamp(frame.Left - originalRect.Left, 0, maxInset),
            Math.Clamp(frame.Top - originalRect.Top, 0, maxInset),
            Math.Clamp(originalRect.Right - frame.Right, 0, maxInset),
            Math.Clamp(originalRect.Bottom - frame.Bottom, 0, maxInset));
    }

    private readonly record struct HostInsets(int Left, int Top, int Right, int Bottom);

    private sealed record HostedWindowState(
        IntPtr Owner,
        IntPtr Style,
        IntPtr ExtendedStyle,
        NativeMethods.RECT Rect,
        HostInsets Insets,
        NativeMethods.DwmChromeState ChromeState,
        bool DisableMaximize,
        bool CenterInHost = false,
        bool IsChildHosted = false,
        IntPtr OriginalParent = default);
}
