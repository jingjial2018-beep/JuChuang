using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using JuChuang.Services;

namespace JuChuang;

// Keep hosted native HWNDs visible during modal dialogs. Prevent background
// client input while the dialog is open, without using global Topmost.
// Both dialogs share identical positioning and input restrictions.
public partial class MainWindow
{
    private static void LogModalZOrder(string text)
        => DiagnosticLogService.WriteDebugEvent("modal-zorder:" + text);

    private void CenterHostedModalDialog(Window dialog)
    {
        var dialogWidth = double.IsFinite(dialog.Width) && dialog.Width > 0 ? dialog.Width : dialog.ActualWidth;
        var dialogHeight = double.IsFinite(dialog.Height) && dialog.Height > 0 ? dialog.Height : dialog.ActualHeight;
        if (dialogWidth <= 0 || dialogHeight <= 0) return;

        var ownerHwnd = new WindowInteropHelper(this).Handle;
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        double ownerLeft = Left;
        double ownerTop = Top;
        double ownerWidth = ActualWidth;
        double ownerHeight = ActualHeight;
        if (ownerHwnd != IntPtr.Zero && NativeMethods.GetWindowRect(ownerHwnd, out var ownerRect)
            && ownerRect.Right > ownerRect.Left && ownerRect.Bottom > ownerRect.Top)
        {
            ownerLeft = ownerRect.Left / scaleX;
            ownerTop = ownerRect.Top / scaleY;
            ownerWidth = (ownerRect.Right - ownerRect.Left) / scaleX;
            ownerHeight = (ownerRect.Bottom - ownerRect.Top) / scaleY;
        }
        if (ownerWidth <= 0 || ownerHeight <= 0) return;

        var targetLeft = ownerLeft + (ownerWidth - dialogWidth) / 2;
        var targetTop = ownerTop + (ownerHeight - dialogHeight) / 2;

        if (ownerHwnd != IntPtr.Zero)
        {
            var work = System.Windows.Forms.Screen.FromHandle(ownerHwnd).WorkingArea;
            var workLeft = work.Left / scaleX;
            var workTop = work.Top / scaleY;
            var workRight = work.Right / scaleX;
            var workBottom = work.Bottom / scaleY;
            targetLeft = Math.Max(workLeft, Math.Min(targetLeft, workRight - dialogWidth));
            targetTop = Math.Max(workTop, Math.Min(targetTop, workBottom - dialogHeight));
        }

        dialog.Left = Math.Round(targetLeft);
        dialog.Top = Math.Round(targetTop);
    }

    private void ShowHostedModalDialog(Window dialog)
    {
        WindowHost.SuspendOverlayZOrder();
        // If MainWindow is pinned (Topmost), temporarily demote it while the modal is open
        // so the modal is neither dragged into system-wide HWND_TOPMOST nor hidden behind
        // its own topmost owner (T18).
        var wasTopmost = Topmost;
        if (wasTopmost)
        {
            Topmost = false;
        }
        var guardPushed = false;
        try
        {
            dialog.Owner = this;
            LogModalZOrder($"open dialog={dialog.GetType().Name} owner=0x{new WindowInteropHelper(this).Handle.ToInt64():X}");
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.SourceInitialized += (_, _) =>
            {
                CenterHostedModalDialog(dialog);

                if (PresentationSource.FromVisual(dialog) is HwndSource hwnd)
                    hwnd.AddHook((IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                    {
                        const int wmWindowPosChanging = 0x0046;
                        if (message == wmWindowPosChanging && lParam != IntPtr.Zero)
                        {
                            var pos = Marshal.PtrToStructure<NativeMethods.WINDOWPOS>(lParam);
                            if ((pos.flags & NativeMethods.SWP_NOZORDER) == 0 &&
                                pos.hwndInsertAfter == NativeMethods.HWND_TOPMOST)
                            {
                                LogModalZOrder($"intercept hwnd=0x{window.ToInt64():X} insert=TOPMOST flags=0x{pos.flags:X}");
                                pos.hwndInsertAfter = NativeMethods.HWND_TOP;
                                Marshal.StructureToPtr(pos, lParam, false);
                            }
                        }
                        const int wmNcLButtonDown = 0x00A1;
                        const int wmNcLButtonDblClk = 0x00A3;
                        const int wmSysCommand = 0x0112;
                        const int htCaption = 2;
                        const int scMove = 0xF010;
                        if ((message == wmNcLButtonDown || message == wmNcLButtonDblClk)
                            && wParam.ToInt64() == htCaption)
                        {
                            handled = true;
                            return IntPtr.Zero;
                        }
                        if (message == wmSysCommand && ((wParam.ToInt64() & 0xFFF0) == scMove))
                        {
                            handled = true;
                            return IntPtr.Zero;
                        }
                        return IntPtr.Zero;
                    });
                if (PresentationSource.FromVisual(dialog) is HwndSource modalSource)
                {
                    var dialogHwnd = modalSource.Handle;
                    var exStyle = NativeMethods.GetWindowLongPtr(dialogHwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
                    LogModalZOrder($"created dialog={dialog.GetType().Name} hwnd=0x{dialogHwnd.ToInt64():X} exstyle=0x{exStyle:X} topmost={(exStyle & NativeMethods.WS_EX_TOPMOST) != 0}");
                    if ((exStyle & NativeMethods.WS_EX_TOPMOST) != 0)
                    {
                        var ok = NativeMethods.SetWindowPos(dialogHwnd, NativeMethods.HWND_NOTOPMOST,
                            0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                        LogModalZOrder($"initial-notopmost hwnd=0x{dialogHwnd.ToInt64():X} success={ok}");
                    }
                }
                BeginModalInputGuard(dialog);
                guardPushed = true;
            };
            // ShowDialog disables the other UI-thread windows. Create the
            // native hit-test shield after that transition, not before it.
            // Also re-center SizeToContent dialogs once ActualHeight is measured.
            dialog.Loaded += (_, _) =>
            {
                CenterHostedModalDialog(dialog);
                _ = Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    new Action(EnsureModalClickShield));
            };
            dialog.Closed += (_, _) =>
            {
                LogModalZOrder($"closed dialog={dialog.GetType().Name}");
                if (guardPushed)
                {
                    guardPushed = false;
                    EndModalInputGuard(dialog);
                }
            };
            dialog.ShowDialog();
        }
        finally
        {
            if (guardPushed)
            {
                EndModalInputGuard(dialog);
            }
            if (wasTopmost && !_isClosing)
            {
                Topmost = true;
            }
            WindowHost.ResumeOverlayZOrder();
            WindowHost.EnsureShellAboveClient();
            _ = Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Input,
                new Action(() => WindowHost.EnsureShellAboveClient()));
        }
    }
}
