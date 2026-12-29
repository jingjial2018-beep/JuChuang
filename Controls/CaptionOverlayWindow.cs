using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using JuChuang.Services;

namespace JuChuang.Controls;

/// <summary>
/// Near-transparent owned overlay aligned to the embedded client's top-right caption
/// buttons (Pin/Topmost, Minimize, Maximize/Restore, Close). When hosting WhatsApp
/// (which has no native draggable titlebar under WS_CHILD), expands across the full
/// top strip of the workspace so the user can drag the window or double-click to maximize.
/// </summary>
internal sealed class CaptionOverlayWindow : Window
{
    private const double ButtonWidthDip = 44;
    private const double ButtonHeightDip = 32;
    private const double ButtonsStripWidthDip = ButtonWidthDip * 4;
    private static readonly Brush HitBrush = CreateFrozenBrush(Color.FromArgb(1, 0, 0, 0));
    private static readonly Brush TransparentPill = Brushes.Transparent;
    private static readonly Brush HoverPill = CreateFrozenBrush(Color.FromArgb(20, 0, 0, 0));
    private static readonly Brush CloseHoverPill = CreateFrozenBrush(Color.FromArgb(46, 232, 17, 35));
    private static readonly Brush PinnedActivePill = CreateFrozenBrush(Color.FromArgb(30, 18, 183, 106));
    private static readonly Brush GlyphStroke = CreateFrozenBrush(Color.FromRgb(52, 64, 84));
    private static readonly Brush PinnedGlyphStroke = CreateFrozenBrush(Color.FromRgb(18, 150, 90));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private readonly Grid _dragStrip;
    private readonly Border[] _pills = new Border[4];
    private readonly Path[] _glyphs = new Path[4];
    private bool _isPinned;

    public event Action? PinToggleRequested;
    public event Action? MinimizeRequested;
    public event Action? MaximizeToggleRequested;
    public event Action? CloseRequested;
    public event Action? DragMoveRequested;

    public CaptionOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Width = ButtonsStripWidthDip;
        Height = ButtonHeightDip;

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ButtonsStripWidthDip) });

        _dragStrip = new Grid { Background = HitBrush, Cursor = System.Windows.Input.Cursors.Arrow };
        Grid.SetColumn(_dragStrip, 0);
        _dragStrip.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (e.ClickCount == 2)
                MaximizeToggleRequested?.Invoke();
            else
                DragMoveRequested?.Invoke();
        };
        root.Children.Add(_dragStrip);

        var buttonsGrid = new Grid();
        Grid.SetColumn(buttonsGrid, 1);
        for (var i = 0; i < 4; i++)
            buttonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ButtonWidthDip) });

        buttonsGrid.Children.Add(CreateZone(0, "M 4,2 H 10 L 9,6 L 11,8 H 7.5 V 12.5 L 7,13 L 6.5,12.5 V 8 H 3 L 5,6 Z",
            HoverPill, () => PinToggleRequested?.Invoke()));
        buttonsGrid.Children.Add(CreateZone(1, "M 1,6 H 11",
            HoverPill, () => MinimizeRequested?.Invoke()));
        buttonsGrid.Children.Add(CreateZone(2, "M 2,1.5 H 10 Q 11,1.5 11,2.5 V 9.5 Q 11,10.5 10,10.5 H 2 Q 1,10.5 1,9.5 V 2.5 Q 1,1.5 2,1.5 Z",
            HoverPill, () => MaximizeToggleRequested?.Invoke()));
        buttonsGrid.Children.Add(CreateZone(3, "M 2,2 L 10,10 M 10,2 L 2,10",
            CloseHoverPill, () => CloseRequested?.Invoke()));
        root.Children.Add(buttonsGrid);
        Content = root;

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

    private Grid CreateZone(int column, string glyphData, Brush hoverBrush, Action onClick)
    {
        var hitSurface = new Grid { Background = HitBrush, Cursor = System.Windows.Input.Cursors.Arrow };
        Grid.SetColumn(hitSurface, column);

        var pill = new Border
        {
            Margin = new Thickness(4, 3, 4, 3),
            CornerRadius = new CornerRadius(7),
            Background = TransparentPill
        };
        var glyph = new Path
        {
            Data = Geometry.Parse(glyphData),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            Stroke = GlyphStroke,
            StrokeThickness = 1.25,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        pill.Child = glyph;
        hitSurface.Children.Add(pill);

        _pills[column] = pill;
        _glyphs[column] = glyph;

        hitSurface.MouseEnter += (_, _) => pill.Background = hoverBrush;
        hitSurface.MouseLeave += (_, _) => ResetPill(column);
        hitSurface.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            ResetAllPills();
            onClick();
        };
        return hitSurface;
    }

    private void ResetPill(int index)
    {
        if (index == 0 && _isPinned)
            _pills[0].Background = PinnedActivePill;
        else
            _pills[index].Background = TransparentPill;
    }

    private void ResetAllPills()
    {
        for (var i = 0; i < _pills.Length; i++) ResetPill(i);
    }

    public void UpdateVisualState(bool isPinned, bool showGlyphs)
    {
        _isPinned = isPinned;
        _dragStrip.Visibility = showGlyphs ? Visibility.Visible : Visibility.Collapsed;
        for (var i = 0; i < _glyphs.Length; i++)
        {
            _glyphs[i].Visibility = showGlyphs ? Visibility.Visible : Visibility.Collapsed;
            _glyphs[i].Stroke = (i == 0 && isPinned) ? PinnedGlyphStroke : GlyphStroke;
        }
        ResetAllPills();
    }

    public void SyncToHost(FrameworkElement clientArea, bool visible, bool isPinned, bool showGlyphs)
    {
        if (!visible || !clientArea.IsVisible || clientArea.ActualWidth < ButtonsStripWidthDip || clientArea.ActualHeight < Height)
        {
            if (IsVisible) Hide();
            return;
        }
        try
        {
            UpdateVisualState(isPinned, showGlyphs);
            var targetWidthDip = showGlyphs
                ? Math.Max(ButtonsStripWidthDip, clientArea.ActualWidth)
                : ButtonsStripWidthDip;
            Width = targetWidthDip;

            var source = PresentationSource.FromVisual(clientArea);
            if (source?.CompositionTarget is null) return;
            var toDevice = source.CompositionTarget.TransformToDevice;
            var fromDevice = source.CompositionTarget.TransformFromDevice;
            var topRightPx = clientArea.PointToScreen(new Point(clientArea.ActualWidth, 0));
            var topRightDip = fromDevice.Transform(topRightPx);
            Left = topRightDip.X - targetWidthDip;
            Top = topRightDip.Y;
            if (!IsVisible) Show();

            var overlayHwnd = new WindowInteropHelper(this).Handle;
            if (overlayHwnd != IntPtr.Zero)
            {
                var wPx = Math.Max(1, (int)Math.Round(targetWidthDip * toDevice.M11));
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
