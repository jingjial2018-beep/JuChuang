using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using JuChuang.Services;

namespace JuChuang.Controls;

/// <summary>
/// Near-transparent owned overlay aligned to the embedded WeChat caption buttons
/// (-, square, X) at the top-right corner. Because it is an owned top-level layered
/// WPF window, clicks are guaranteed to intercept above cross-process DirectComposition
/// child surfaces without stealing focus from the hosted client.
/// </summary>
internal sealed class CaptionOverlayWindow : Window
{
    private const double ButtonWidthDip = 44;
    private const double ButtonHeightDip = 36;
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
        };
    }

    private static Border CreateZone(int column, Action onClick)
    {
        var border = new Border
        {
            Background = HitBrush,
            Cursor = System.Windows.Input.Cursors.Arrow
        };
        Grid.SetColumn(border, column);
        border.MouseLeftButtonUp += (_, e) =>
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
            var topRightPx = clientArea.PointToScreen(new Point(clientArea.ActualWidth, 0));
            var fromDevice = source.CompositionTarget.TransformFromDevice;
            var topRightDip = fromDevice.Transform(topRightPx);
            Left = topRightDip.X - Width;
            Top = topRightDip.Y;
            if (!IsVisible) Show();
        }
        catch
        {
            // Ignore transient visual-tree disconnect during shutdown.
        }
    }
}
