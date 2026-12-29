using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using JuChuang.Services;

namespace JuChuang.Controls;

/// <summary>
/// Near-transparent owned overlay aligned to the embedded WeChat caption buttons
/// (-, square, X) at the top-right corner. Uses MA_NOACTIVATE + PreviewMouseLeftButtonDown
/// and explicit Win32 SetWindowPos(HWND_TOP) synchronization so clicks never drop across
/// cross-process focus transitions or Z-order changes.
/// </summary>
internal sealed class CaptionOverlayWindow : Window
{
    private const double ButtonWidthDip = 44;
    private const double ButtonHeightDip = 40;
    private static readonly Brush HitBrush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

    public event Action? MinimizeRequested;
    public event Action? MaximizeToggleRequested;
    public event Action? CloseRequested;

    public CaptionOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Width = ButtonWidthDip * 3;
        Height = ButtonHeightDip;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ButtonWidthDip) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ButtonWidthDip) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ButtonWidthDip) });

        grid.Children.Add(CreateZone(0, () => MinimizeRequested?.Invoke()));
        grid.Children.Add(CreateZone(1, () => MaximizeToggleRequested?.Invoke()));
        grid.Children.Add(CreateZone(2, () => CloseRequested?.Invoke()));
        Content = grid;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE,
                new IntPtr(unchecked((nint)(exStyle | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW))));
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        };
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(NativeMethods.MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    private static Border CreateZone(int column, Action onClick)
    {
        var border = new Border
        {
            Background = HitBrush,
            Cursor = System.Windows.Input.Cursors.Arrow
        };
        Grid.SetColumn(border, column);
        border.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return border;
    }

    public void SyncToHost(FrameworkElement clientArea, bool visible)
    {
        if (!visible || !clientArea.IsVisible || clientArea.ActualWidth < Width || clientArea.ActualHeight < Height)
        {
            if (IsVisible) Hide();
            return;
        }
        try
        {
            var source = PresentationSource.FromVisual(clientArea);
            if (source?.CompositionTarget is null) return;
            var toDevice = source.CompositionTarget.TransformToDevice;
            var fromDevice = source.CompositionTarget.TransformFromDevice;
            var topRightPx = clientArea.PointToScreen(new Point(clientArea.ActualWidth, 0));
            var topRightDip = fromDevice.Transform(topRightPx);
            Left = topRightDip.X - Width;
            Top = topRightDip.Y;
            if (!IsVisible) Show();

            var overlayHwnd = new WindowInteropHelper(this).Handle;
            if (overlayHwnd != IntPtr.Zero)
            {
                var wPx = Math.Max(1, (int)Math.Round(Width * toDevice.M11));
                var hPx = Math.Max(1, (int)Math.Round(Height * toDevice.M22));
                var xPx = (int)Math.Round(topRightPx.X) - wPx;
                var yPx = (int)Math.Round(topRightPx.Y);
                NativeMethods.SetWindowPos(
                    overlayHwnd,
                    NativeMethods.HWND_TOP,
                    xPx,
                    yPx,
                    wPx,
                    hPx,
                    NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }
        }
        catch
        {
            // Ignore transient visual-tree disconnect during shutdown.
        }
    }
}
