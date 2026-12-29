using System.Windows;
using System.IO;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Interop;
using JuChuang.Services;
using JuChuang.Models;

namespace JuChuang;

public partial class MainWindow
{
    private static readonly ImageSource UnreadTaskbarOverlay = CreateUnreadTaskbarOverlay();
    private System.Drawing.Icon? _taskbarIconSmall;
    private System.Drawing.Icon? _taskbarIconLarge;
    private Window? _taskbarAnchor;
    private IntPtr _taskbarAnchorHandle;
    private bool _anchorClosingByHost;
    private bool _isAnchorMinimized;
    private bool _wasMaximizedBeforeAnchorMinimize;
    private bool _hasSavedShellPos;
    private int _savedShellLeft;
    private int _savedShellTop;

    private bool IsManagerMinimizedOrHidden
        => _isAnchorMinimized || WindowState == WindowState.Minimized || !IsVisible;

    private IntPtr GetTaskbarWindowHandle()
        => _taskbarAnchorHandle != IntPtr.Zero
            ? _taskbarAnchorHandle
            : new WindowInteropHelper(this).Handle;

    private void InitializeTaskbarAnchor()
    {
        // Under true SetParent + WS_CHILD single-window hosting, MainWindow itself is the
        // sole top-level window. Skipping the legacy transparent 1x1/blank taskbar anchor
        // restores real Windows DWM live taskbar thumbnail previews and native Win11
        // minimize/maximize/restore transition animations.
        ShowInTaskbar = true;
        TaskbarItemInfo ??= new TaskbarItemInfo();
        return;

        if (_taskbarAnchor is not null || _isClosing) return;

        var anchor = new Window
        {
            Title = "JNest",
            Icon = Icon,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.CanMinimize,
            ShowInTaskbar = true,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = Left,
            Top = Top,
            Width = ActualWidth > 0 ? ActualWidth : Width,
            Height = ActualHeight > 0 ? ActualHeight : Height,
            TaskbarItemInfo = new TaskbarItemInfo()
        };

        anchor.SourceInitialized += (_, _) =>
        {
            _taskbarAnchorHandle = new WindowInteropHelper(anchor).Handle;
            if (_taskbarAnchorHandle == IntPtr.Zero) return;
            EnsureTaskbarButtonStyle(_taskbarAnchorHandle);
            ApplyJNestTaskbarIconTo(_taskbarAnchorHandle);
            // Disable the anchor's standalone DWM minimize/restore transition so the
            // invisible taskbar anchor never animates separately from MainWindow + Client.
            var disableTransitions = 1;
            NativeMethods.DwmSetWindowAttribute(
                _taskbarAnchorHandle,
                NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED,
                ref disableTransitions,
                sizeof(int));
        };

        anchor.StateChanged += (_, _) => HandleTaskbarAnchorStateChanged();
        anchor.Activated += (_, _) =>
        {
            if (_isClosing || _isAnchorMinimized || !IsVisible) return;
            if (IsJNestProtected)
            {
                Activate();
                LockPasswordInput.Focus();
                return;
            }
            if (GetTopmostHostedModal() is not null)
            {
                RestoreHostedModalFromUserClick();
                return;
            }
            WindowHost.EnsureShellAboveClient();
            TriggerForegroundBadgeCalibration();
            if (SelectedEntry is { IsAttached: true })
                WindowHost.ActivateCurrentWindow();
            else
                Activate();
        };
        anchor.Closing += (_, e) =>
        {
            if (_anchorClosingByHost || _isClosing) return;
            e.Cancel = true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        };

        _taskbarAnchor = anchor;
        anchor.Show();
        _taskbarAnchorHandle = new WindowInteropHelper(anchor).Handle;
        if (_taskbarAnchorHandle == IntPtr.Zero) return;

        // Keep MainWindow out of the taskbar; Anchor is the sole stable taskbar button.
        ShowInTaskbar = false;
        var shellHandle = new WindowInteropHelper(this).Handle;
        if (shellHandle != IntPtr.Zero)
        {
            long exStyle = NativeMethods.GetWindowLongPtr(shellHandle, NativeMethods.GWL_EXSTYLE).ToInt64();
            long desired = (exStyle | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW;
            if (desired != exStyle)
            {
                NativeMethods.SetWindowLongPtr(shellHandle, NativeMethods.GWL_EXSTYLE, new IntPtr(desired));
                NativeMethods.SetWindowPos(shellHandle, IntPtr.Zero, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                    | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE
                    | NativeMethods.SWP_FRAMECHANGED);
            }
            NativeMethods.SetWindowLongPtr(shellHandle, NativeMethods.GWLP_HWNDPARENT, _taskbarAnchorHandle);
        }

        WindowHost.SetTaskbarAnchorHandle(_taskbarAnchorHandle);
        SyncTaskbarAnchorBounds(ignoreVisibility: true);
        UpdateTaskbarUnreadOverlay();
    }

    private void HandleTaskbarAnchorStateChanged()
    {
        if (_taskbarAnchor is null || _isClosing) return;
        if (_taskbarAnchor.WindowState == WindowState.Maximized)
        {
            _taskbarAnchor.WindowState = WindowState.Normal;
        }
        var isMinimized = _taskbarAnchor.WindowState == WindowState.Minimized;
        if (isMinimized == _isAnchorMinimized) return;
        _isAnchorMinimized = isMinimized;

        var shellHandle = new WindowInteropHelper(this).Handle;
        if (isMinimized)
        {
            _clockTimer.Stop();
            WindowHost.HandleOwnerWindowStateChanged(true);
            if (WindowState == WindowState.Maximized)
            {
                // Avoid SetWindowPos(-32000) on a WS_MAXIMIZE window, which can corrupt
                // Windows 11 maximized work-area alignment or WPF RestoreBounds.
                _wasMaximizedBeforeAnchorMinimize = true;
                _hasSavedShellPos = false;
                if (shellHandle != IntPtr.Zero)
                    NativeMethods.ShowWindow(shellHandle, NativeMethods.SW_HIDE);
                else
                    Hide();
            }
            else if (shellHandle != IntPtr.Zero && NativeMethods.GetWindowRect(shellHandle, out var rect)
                && rect.Left > -20000 && rect.Top > -20000)
            {
                // Park Normal MainWindow off-screen so WPF/DWM keeps its GPU surface warm:
                // zero black flash and zero 1-frame lag on restore.
                _wasMaximizedBeforeAnchorMinimize = false;
                _savedShellLeft = rect.Left;
                _savedShellTop = rect.Top;
                _hasSavedShellPos = true;
                NativeMethods.SetWindowPos(shellHandle, IntPtr.Zero, -32000, -32000, 0, 0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER);
            }
            else
            {
                _wasMaximizedBeforeAnchorMinimize = false;
                Hide();
            }
            RefreshViewedBadgeEntry();
            return;
        }

        if (!IsVisible) Show();
        if (shellHandle != IntPtr.Zero)
        {
            if (_wasMaximizedBeforeAnchorMinimize)
            {
                _wasMaximizedBeforeAnchorMinimize = false;
                NativeMethods.ShowWindow(shellHandle, NativeMethods.SW_SHOWNOACTIVATE);
                NativeMethods.SetWindowPos(shellHandle, NativeMethods.HWND_TOP, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                    | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                if (WindowState != WindowState.Maximized) WindowState = WindowState.Maximized;
            }
            else if (_hasSavedShellPos)
            {
                NativeMethods.SetWindowPos(shellHandle, NativeMethods.HWND_TOP,
                    _savedShellLeft, _savedShellTop, 0, 0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                _hasSavedShellPos = false;
            }
            else
            {
                NativeMethods.SetWindowPos(shellHandle, NativeMethods.HWND_TOP, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                    | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }
        }
        SyncTaskbarAnchorBounds();
        WindowHost.HandleOwnerWindowStateChanged(false);
        UpdateLocalClock();
        _clockTimer.Start();
        RefreshViewedBadgeEntry();
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (_isClosing || _isAnchorMinimized) return;
            SyncTaskbarAnchorBounds();
            WindowHost.UpdateOverlayBounds();
            if (_windowsUnlockRecoveryPending) QueueWindowsSessionUnlockRecovery();
            if (IsJNestProtected)
            {
                Activate();
                LockPasswordInput.Focus();
            }
            else if (GetTopmostHostedModal() is not null)
            {
                RestoreHostedModalFromUserClick();
            }
            else if (!_isTitleBarInteraction && !_exitChoicePending)
            {
                WindowHost.ActivateCurrentWindow();
            }
        }));
    }

    private void SyncTaskbarAnchorBounds(bool ignoreVisibility = false)
    {
        if (_taskbarAnchor is null || _taskbarAnchorHandle == IntPtr.Zero
            || _isAnchorMinimized || (!ignoreVisibility && !IsVisible))
        {
            return;
        }
        var shellHandle = new WindowInteropHelper(this).Handle;
        if (shellHandle == IntPtr.Zero || !NativeMethods.GetWindowRect(shellHandle, out var rect))
        {
            return;
        }
        NativeMethods.SetWindowPos(
            _taskbarAnchorHandle,
            IntPtr.Zero,
            rect.Left,
            rect.Top,
            rect.Width,
            rect.Height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private void MinimizeManagerWindow()
    {
        if (_taskbarAnchor is not null)
        {
            _taskbarAnchor.WindowState = WindowState.Minimized;
            return;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && IsVisible)
        {
            NativeMethods.PostMessage(hwnd, NativeMethods.WM_SYSCOMMAND,
                new IntPtr(NativeMethods.SC_MINIMIZE), IntPtr.Zero);
            return;
        }
        WindowState = WindowState.Minimized;
    }

    private void CloseTaskbarAnchor()
    {
        if (_taskbarAnchor is null) return;
        _anchorClosingByHost = true;
        try
        {
            _taskbarAnchor.Close();
        }
        catch
        {
            // Ignore shutdown races when closing the anchor window.
        }
        _taskbarAnchor = null;
        _taskbarAnchorHandle = IntPtr.Zero;
    }

    // Explicitly apply the same embedded app.ico to both native taskbar icon sizes.
    // Keep icon objects alive: WM_SETICON does not take ownership of their handles.
    private void ApplyJNestTaskbarIcon()
        => ApplyJNestTaskbarIconTo(GetTaskbarWindowHandle());

    private void ApplyJNestTaskbarIconTo(IntPtr hwnd)
    {
        if (_taskbarIconSmall is null || _taskbarIconLarge is null)
        {
            try
            {
                var uri = new Uri("pack://application:,,,/Assets/app.ico");
                using var source = Application.GetResourceStream(uri)?.Stream;
                if (source is null) return;
                using var buffer = new MemoryStream();
                source.CopyTo(buffer);
                buffer.Position = 0;
                using var original = new System.Drawing.Icon(buffer);
                _taskbarIconSmall = new System.Drawing.Icon(original, new System.Drawing.Size(16, 16));

                // Optional custom large taskbar/Alt+Tab icon override (Assets\taskbar.ico).
                var customTaskbarPath = Path.Combine(AppContext.BaseDirectory, "Assets", "taskbar.ico");
                if (File.Exists(customTaskbarPath))
                {
                    try
                    {
                        _taskbarIconLarge = new System.Drawing.Icon(customTaskbarPath);
                    }
                    catch
                    {
                        _taskbarIconLarge = new System.Drawing.Icon(original, new System.Drawing.Size(32, 32));
                    }
                }
                else
                {
                    _taskbarIconLarge = new System.Drawing.Icon(original, new System.Drawing.Size(32, 32));
                }
            }
            catch
            {
                _taskbarIconSmall?.Dispose();
                _taskbarIconLarge?.Dispose();
                _taskbarIconSmall = null;
                _taskbarIconLarge = null;
                return; // The normal WPF Icon property remains the fallback.
            }
        }

        if (hwnd == IntPtr.Zero) return;
        NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON,
            new IntPtr(NativeMethods.ICON_SMALL), _taskbarIconSmall.Handle);
        NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON,
            new IntPtr(NativeMethods.ICON_BIG), _taskbarIconLarge.Handle);
    }

    private void ReleaseJNestTaskbarIcon()
    {
        _taskbarIconSmall?.Dispose();
        _taskbarIconLarge?.Dispose();
        _taskbarIconSmall = null;
        _taskbarIconLarge = null;
    }

    // Keep the taskbar owner HWND visible to the Windows taskbar independently of hosted clients.
    private void EnsureMainWindowTaskbarButton()
    {
        if (_isClosing) return;
        if (_taskbarAnchor is not null && _taskbarAnchorHandle != IntPtr.Zero)
        {
            _taskbarAnchor.ShowInTaskbar = true;
            EnsureTaskbarButtonStyle(_taskbarAnchorHandle);
            return;
        }

        ShowInTaskbar = true;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            EnsureTaskbarButtonStyle(handle);
        }
    }

    private static void EnsureTaskbarButtonStyle(IntPtr handle)
    {
        long exStyle = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64();
        long desired = (exStyle | NativeMethods.WS_EX_APPWINDOW) & ~NativeMethods.WS_EX_TOOLWINDOW;
        if (desired == exStyle) return;
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, new IntPtr(desired));
        NativeMethods.SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_FRAMECHANGED);
    }

    private void UpdateTaskbarUnreadOverlay()
    {
        if (_isClosing) return;

        var target = _taskbarAnchor ?? this;
        target.TaskbarItemInfo ??= new TaskbarItemInfo();
        target.TaskbarItemInfo.Overlay = Entries.Any(entry =>
            entry.AlertDisplayMode == AlertDisplayMode.Count
            || (entry.Kind != ClientKind.WeChat && entry.AlertDisplayMode == AlertDisplayMode.Dot))
            ? UnreadTaskbarOverlay : null;
    }

    private static ImageSource CreateUnreadTaskbarOverlay()
    {
        var circle = new EllipseGeometry(new Point(8, 8), 6, 6);
        var drawing = new GeometryDrawing(
            Brushes.OrangeRed,
            new Pen(Brushes.White, 1.5),
            circle);
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }
}
