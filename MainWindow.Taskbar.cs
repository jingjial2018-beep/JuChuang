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
    // Retained as IntPtr.Zero solely for read-only compatibility with MainWindow.NativeCaptionGuard.cs (T18/R12).
    // Cleanup condition: remove once MainWindow.NativeCaptionGuard.cs is cleared for modification/removal.
    private readonly IntPtr _taskbarAnchorHandle = IntPtr.Zero;

    private bool IsManagerMinimizedOrHidden
        => WindowState == WindowState.Minimized || !IsVisible;

    private IntPtr GetTaskbarWindowHandle()
        => new WindowInteropHelper(this).Handle;

    private void InitializeTaskbarAnchor()
    {
        // Under true SetParent + WS_CHILD single-window hosting, MainWindow itself is the
        // sole top-level window. Using MainWindow directly as the taskbar window restores
        // real Windows DWM live taskbar thumbnail previews and native Win11 animations.
        ShowInTaskbar = true;
        TaskbarItemInfo ??= new TaskbarItemInfo();
    }

    private void SyncTaskbarAnchorBounds(bool ignoreVisibility = false) { }

    private void MinimizeManagerWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && IsVisible)
        {
            NativeMethods.PostMessage(hwnd, NativeMethods.WM_SYSCOMMAND,
                new IntPtr(NativeMethods.SC_MINIMIZE), IntPtr.Zero);
            return;
        }
        WindowState = WindowState.Minimized;
    }

    private void CloseTaskbarAnchor() { }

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

                // Load large taskbar icon from embedded Assets/taskbar.ico resource with fallback to app.ico (T18).
                try
                {
                    var taskbarUri = new Uri("pack://application:,,,/Assets/taskbar.ico");
                    using var taskbarStream = Application.GetResourceStream(taskbarUri)?.Stream;
                    if (taskbarStream is not null)
                    {
                        using var tbBuf = new MemoryStream();
                        taskbarStream.CopyTo(tbBuf);
                        tbBuf.Position = 0;
                        _taskbarIconLarge = new System.Drawing.Icon(tbBuf);
                    }
                    else
                    {
                        _taskbarIconLarge = new System.Drawing.Icon(original, new System.Drawing.Size(32, 32));
                    }
                }
                catch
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

        TaskbarItemInfo ??= new TaskbarItemInfo();
        TaskbarItemInfo.Overlay = Entries.Any(entry =>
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
