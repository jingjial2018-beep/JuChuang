using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using JuChuang.Services;

namespace JuChuang;

/// <summary>
/// Experimental non-SetParent Sidecar Dock presentation for JNest.
/// When active, JNest collapses into a sleek docked sidebar aligned magnetically
/// to the left edge of the active WeChat/WhatsApp top-level window—no duplicate
/// title bar, no hole-punching, no client clipping, and native dragging stays free.
/// </summary>
public partial class MainWindow
{
    private const double SidecarCollapsedWidthDip = 76;
    private const double SidecarExpandedWidthDip = 220;
    private const double SidecarGapDip = 6;
    private const double StandardShellWidthDip = 1115;
    private const double StandardShellHeightDip = 752;
    private const double StandardShellMinWidthDip = 960;
    private const double StandardShellMinHeightDip = 752;

    private bool _isSidecarVisualActive;
    private IntPtr _sidecarOwnedClientHandle;
    private bool _isDraggingSidecarTogether;
    private NativeMethods.POINT _sidecarDragLastScreenPt;
    private bool _sidecarHiddenForClientMinimize;

    private bool IsSidecarModeEnabled => _settings.UseSidecarDockMode && !_isPreviewMode && !_isClientSelfTestMode;

    private bool ShouldPresentAsSidecar
        => IsSidecarModeEnabled
           && !IsJNestProtected
           && SelectedEntry is { IsAttached: true } entry
           && entry.Handle != IntPtr.Zero
           && NativeMethods.IsWindow(entry.Handle);

    private void InitializeSidecarDock()
    {
        SidecarModeMenuItem.IsChecked = _settings.UseSidecarDockMode;
        WindowHost.SetSidecarDockMode(IsSidecarModeEnabled);
        WindowHost.SidecarClientBoundsChanged += OnSidecarClientBoundsChanged;
        WindowHost.SidecarClientMinimizedChanged += OnSidecarClientMinimizedChanged;
    }

    private void CleanupSidecarDock()
    {
        WindowHost.SidecarClientBoundsChanged -= OnSidecarClientBoundsChanged;
        WindowHost.SidecarClientMinimizedChanged -= OnSidecarClientMinimizedChanged;
        ClearSidecarOwnership();
    }

    private void ToggleSidecarMode_Click(object sender, RoutedEventArgs e)
    {
        if (IsJNestProtected || _isClosing) return;
        var next = !_settings.UseSidecarDockMode;
        _settings.UseSidecarDockMode = next;
        _settings.Save();
        SidecarModeMenuItem.IsChecked = next;

        WindowHost.SetSidecarDockMode(IsSidecarModeEnabled);
        UpdateSidecarPresentation();

        if (!IsSidecarModeEnabled && SelectedEntry is { IsAttached: true } entry)
        {
            ShowSelectedEntry();
        }
        ShowTemporaryStatus(next
            ? "已切换为贴边伴生模式（试验）：可直接拖动客户端窗口"
            : "已切回传统窗口模式");
    }

    private void SidecarMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (MainMenuPopup is null) return;
        SidecarModeMenuItem.IsChecked = _settings.UseSidecarDockMode;
        MainMenuPopup.PlacementTarget = SidecarMenuButton;
        MainMenuPopup.IsOpen = true;
    }

    private void SidecarHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isSidecarVisualActive || e.ChangedButton != MouseButton.Left) return;
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep))
            return;

        if (!NativeMethods.GetCursorPos(out _sidecarDragLastScreenPt)) return;
        _isDraggingSidecarTogether = true;
        SidebarHeaderGrid.CaptureMouse();
        SidebarHeaderGrid.MouseMove += SidecarHeader_MouseMove;
        SidebarHeaderGrid.MouseLeftButtonUp += SidecarHeader_MouseLeftButtonUp;
        SidebarHeaderGrid.LostMouseCapture += SidecarHeader_LostMouseCapture;
        e.Handled = true;
    }

    private static bool IsInsideButton(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase) return true;
            if (current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D)
            {
                current = System.Windows.Media.VisualTreeHelper.GetParent(current);
            }
            else if (current is ContentElement ce)
            {
                current = ContentOperations.GetParent(ce) ?? LogicalTreeHelper.GetParent(ce);
            }
            else
            {
                current = LogicalTreeHelper.GetParent(current);
            }
        }
        return false;
    }

    private void SidecarHeader_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingSidecarTogether || e.LeftButton != MouseButtonState.Pressed) return;
        if (!NativeMethods.GetCursorPos(out var cur)) return;
        var dx = cur.X - _sidecarDragLastScreenPt.X;
        var dy = cur.Y - _sidecarDragLastScreenPt.Y;
        if (dx == 0 && dy == 0) return;
        _sidecarDragLastScreenPt = cur;
        WindowHost.MoveActiveSidecarClientBy(dx, dy);
    }

    private void SidecarHeader_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => EndSidecarHeaderDrag();

    private void SidecarHeader_LostMouseCapture(object sender, MouseEventArgs e)
        => EndSidecarHeaderDrag();

    private void EndSidecarHeaderDrag()
    {
        if (!_isDraggingSidecarTogether) return;
        _isDraggingSidecarTogether = false;
        SidebarHeaderGrid.MouseMove -= SidecarHeader_MouseMove;
        SidebarHeaderGrid.MouseLeftButtonUp -= SidecarHeader_MouseLeftButtonUp;
        SidebarHeaderGrid.LostMouseCapture -= SidecarHeader_LostMouseCapture;
        if (SidebarHeaderGrid.IsMouseCaptured) SidebarHeaderGrid.ReleaseMouseCapture();
    }

    private void UpdateSidecarPresentation()
    {
        if (_isClosing) return;
        if (ShouldPresentAsSidecar)
        {
            EnterSidecarVisualMode();
            if (WindowHost.TryGetCurrentSidecarFrame(out var frame)
                && SelectedEntry is { Handle: var h } && h != IntPtr.Zero)
            {
                DockSidecarToClient(h, frame);
            }
        }
        else
        {
            ExitSidecarVisualMode();
        }
    }

    private void EnterSidecarVisualMode()
    {
        if (_isSidecarVisualActive)
        {
            UpdateSidecarHeaderLayout();
            return;
        }
        _isSidecarVisualActive = true;
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;

        TitleBarRow.Height = new GridLength(0);
        TitleBarBorder.Visibility = Visibility.Collapsed;
        StatusBarRow.Height = new GridLength(0);
        StatusBarBorder.Visibility = Visibility.Collapsed;
        WorkspaceColumn.Width = new GridLength(0);
        WorkspacePanel.Visibility = Visibility.Collapsed;
        SidebarWeChatVersionFooter.Visibility = Visibility.Collapsed;

        MinWidth = SidecarCollapsedWidthDip;
        MinHeight = 320;
        UpdateSidecarHeaderLayout();
    }

    private void ExitSidecarVisualMode()
    {
        EndSidecarHeaderDrag();
        ClearSidecarOwnership();
        _sidecarHiddenForClientMinimize = false;

        if (!_isSidecarVisualActive) return;
        _isSidecarVisualActive = false;

        TitleBarRow.Height = new GridLength(44);
        TitleBarBorder.Visibility = Visibility.Visible;
        StatusBarRow.Height = new GridLength(32);
        StatusBarBorder.Visibility = Visibility.Visible;
        WorkspaceColumn.Width = new GridLength(1, GridUnitType.Star);
        WorkspacePanel.Visibility = Visibility.Visible;
        SidecarMenuButton.Visibility = Visibility.Collapsed;
        SidebarHeading.Margin = new Thickness(20, 0, 48, 0);
        SidebarHeading.Visibility = IsSidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        SidebarWeChatVersionFooter.Visibility = IsSidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        SidebarColumn.Width = new GridLength(IsSidebarCollapsed ? 64 : 230);
        SidebarToggleButton.HorizontalAlignment = IsSidebarCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        SidebarToggleButton.Margin = IsSidebarCollapsed ? new Thickness(0) : new Thickness(0, 0, 10, 0);

        MinWidth = StandardShellMinWidthDip;
        MinHeight = StandardShellMinHeightDip;
        Width = StandardShellWidthDip;
        Height = StandardShellHeightDip;

        if (!IsVisible && !_isClosing) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
    }

    private void UpdateSidecarHeaderLayout()
    {
        if (!_isSidecarVisualActive) return;
        var collapsed = IsSidebarCollapsed;
        SidebarColumn.Width = new GridLength(collapsed ? SidecarCollapsedWidthDip : SidecarExpandedWidthDip);
        SidecarMenuButton.Visibility = Visibility.Visible;
        if (collapsed)
        {
            SidebarHeading.Visibility = Visibility.Collapsed;
            SidecarMenuButton.HorizontalAlignment = HorizontalAlignment.Left;
            SidecarMenuButton.Margin = new Thickness(6, 0, 0, 0);
            SidebarToggleButton.Width = 30;
            SidebarToggleButton.Height = 30;
            SidebarToggleButton.HorizontalAlignment = HorizontalAlignment.Right;
            SidebarToggleButton.Margin = new Thickness(0, 0, 6, 0);
        }
        else
        {
            SidebarHeading.Visibility = Visibility.Visible;
            SidebarHeading.Margin = new Thickness(52, 0, 48, 0);
            SidecarMenuButton.HorizontalAlignment = HorizontalAlignment.Left;
            SidecarMenuButton.Margin = new Thickness(10, 0, 0, 0);
            SidebarToggleButton.Width = 34;
            SidebarToggleButton.Height = 34;
            SidebarToggleButton.HorizontalAlignment = HorizontalAlignment.Right;
            SidebarToggleButton.Margin = new Thickness(0, 0, 10, 0);
        }
    }

    private void OnSidecarClientBoundsChanged(IntPtr clientHandle, SidecarDockPolicy.PixelRect clientFrame)
    {
        if (!_isSidecarVisualActive || _isClosing || IsJNestProtected) return;
        if (SelectedEntry is not { IsAttached: true } entry || entry.Handle != clientHandle) return;
        if (_sidecarHiddenForClientMinimize)
        {
            _sidecarHiddenForClientMinimize = false;
            if (!IsVisible) Show();
        }
        DockSidecarToClient(clientHandle, clientFrame);
    }

    private void OnSidecarClientMinimizedChanged(IntPtr clientHandle, bool minimized)
    {
        if (!_isSidecarVisualActive || _isClosing || IsJNestProtected) return;
        if (SelectedEntry is not { IsAttached: true } entry || entry.Handle != clientHandle) return;
        if (minimized)
        {
            _sidecarHiddenForClientMinimize = true;
            if (IsVisible) Hide();
        }
        else
        {
            _sidecarHiddenForClientMinimize = false;
            if (!IsVisible) Show();
            if (WindowHost.TryGetCurrentSidecarFrame(out var frame))
            {
                DockSidecarToClient(clientHandle, frame);
            }
        }
    }

    private void DockSidecarToClient(IntPtr clientHandle, SidecarDockPolicy.PixelRect clientFrame)
    {
        var selfHwnd = new WindowInteropHelper(this).Handle;
        if (selfHwnd == IntPtr.Zero || !NativeMethods.IsWindow(selfHwnd) || !NativeMethods.IsWindow(clientHandle))
            return;

        // Establish owned relationship to the active client so the sidecar stays
        // paired in Z-order with the chat window (never floats over Chrome/Word,
        // never blocks the client's own context menus or emoji popups).
        if (_sidecarOwnedClientHandle != clientHandle)
        {
            NativeMethods.SetWindowLongPtr(selfHwnd, NativeMethods.GWLP_HWNDPARENT, clientHandle);
            _sidecarOwnedClientHandle = clientHandle;
        }

        var dpi = NativeMethods.GetDpiForWindow(clientHandle);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var widthDip = IsSidebarCollapsed ? SidecarCollapsedWidthDip : SidecarExpandedWidthDip;
        var widthPx = Math.Max(64, (int)Math.Round(widthDip * scale));
        var gapPx = Math.Max(4, (int)Math.Round(SidecarGapDip * scale));
        var minHeightPx = Math.Max(320, (int)Math.Round(360 * scale));

        var workArea = GetMonitorWorkAreaFor(clientHandle, clientFrame);
        var dockRect = SidecarDockPolicy.ComputeDockBounds(clientFrame, widthPx, gapPx, workArea, minHeightPx);

        NativeMethods.SetWindowPos(
            selfHwnd,
            NativeMethods.HWND_TOP,
            dockRect.Left,
            dockRect.Top,
            dockRect.Width,
            dockRect.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_SHOWWINDOW);
    }

    private void ClearSidecarOwnership()
    {
        if (_sidecarOwnedClientHandle == IntPtr.Zero) return;
        var selfHwnd = new WindowInteropHelper(this).Handle;
        if (selfHwnd != IntPtr.Zero && NativeMethods.IsWindow(selfHwnd))
        {
            NativeMethods.SetWindowLongPtr(selfHwnd, NativeMethods.GWLP_HWNDPARENT, IntPtr.Zero);
        }
        _sidecarOwnedClientHandle = IntPtr.Zero;
    }

    private static SidecarDockPolicy.PixelRect GetMonitorWorkAreaFor(IntPtr hwnd, SidecarDockPolicy.PixelRect fallback)
    {
        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return new SidecarDockPolicy.PixelRect(
                info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
        }
        return new SidecarDockPolicy.PixelRect(
            fallback.Left - 400, Math.Max(0, fallback.Top - 200),
            fallback.Right + 400, fallback.Bottom + 200);
    }
}
