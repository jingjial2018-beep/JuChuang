using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using JuChuang.Models;
using JuChuang.Services;

namespace JuChuang;

public partial class MainWindow
{
    private enum ExitChoice { Cancel, JNestOnly, All }

    private bool _exitChoicePending;

    private void RequestExitChoice(bool fromTray)
    {
        if (_isClosing || _clientExitInProgress || _allExitInProgress
            || _exitChoiceApproved || _exitAllCompleted
            || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

        if (_exitChoicePending)
        {
            RestoreHostedModalFromUserClick();
            return;
        }

        _exitChoicePending = true;
        _trayExitRequested = fromTray;
        // ShowDialog pumps messages. Let WPF finish any cancelled Closing
        // event before showing the dialog or allowing another close.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ConfirmExitChoice));
    }

    private void ConfirmExitChoice()
    {
        try
        {
            if (_isClosing || _clientExitInProgress || _allExitInProgress
                || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished
                || IsJNestProtected) return;

            if (GetTopmostHostedModal() is not null)
            {
                RestoreHostedModalFromUserClick();
                return;
            }

            RestoreManagerWindow();
            var choice = ShowExitChoice();
            if (choice == ExitChoice.Cancel) return;

            _exitChoiceApproved = true;
            _exitAllClients = choice == ExitChoice.All;
            Close();
        }
        catch (Exception exception) when (!_isClosing)
        {
            DiagnosticLogService.WriteErrorEvent("shutdown-choice", exception);
            if (!Dispatcher.HasShutdownStarted)
                ShowTemporaryStatus("退出未完成，请重试");
        }
        finally
        {
            _exitChoicePending = false;
            if (!_isClosing && !_allExitInProgress && !_exitAllCompleted)
            {
                _exitChoiceApproved = false;
                _exitAllClients = false;
                _trayExitRequested = false;
            }
        }
    }

    private Window CreateExitDialog(string title, string message, bool showWarning = true, bool isClientConfirmation = false)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        var layout = ExitDialogLayout.Calculate(
            screen.WorkingArea.Width, screen.WorkingArea.Height, dpi.DpiScaleX, dpi.DpiScaleY);
        var width = layout.Width;
        var height = layout.Height;
        var dialog = new Window
        {
            Title = title, Icon = Icon, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = width, Height = height, MinWidth = width, MaxWidth = width,
            MinHeight = height, MaxHeight = height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Background = Brushes.White, FontFamily = FontFamily,
            UseLayoutRounding = true, SnapsToDevicePixels = true
        };
        TextOptions.SetTextFormattingMode(dialog, TextFormattingMode.Display);
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                e.Handled = true;
                dialog.Close();
            }
        };
        var root = new DockPanel { Margin = new Thickness(18, 12, 18, 14), LastChildFill = true };
        dialog.Content = root;
        // Keep the button row visible while long names and translated text scroll.
        var lines = message.Split('\n', 2);
        var buttonSpan = ExitDialogLayout.ButtonWidth(width) * 2 + ExitDialogLayout.ButtonGap(width);
        var textGroup = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Width = Math.Min(Math.Max(buttonSpan, isClientConfirmation ? 356 : 368), Math.Max(1, width - 40)),
            Margin = new Thickness(0, 2, 0, 10)
        };
        var textScroll = new ScrollViewer
        {
            Content = textGroup,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false
        };
        root.Children.Add(textScroll);
        var titleBrush = new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27));
        var prefixBrush = new SolidColorBrush(Color.FromRgb(0x34, 0x40, 0x54));
        var bodyBrush = new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85));
        textGroup.Children.Add(new TextBlock
        {
            Text = lines[0], TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 16, FontWeight = FontWeights.SemiBold, LineHeight = 24,
            Foreground = titleBrush,
            Margin = new Thickness(0, 0, 0, isClientConfirmation ? 8 : 10)
        });
        if (lines.Length > 1)
        {
            var bodyText = isClientConfirmation ? lines[1].Replace("\n", "") : lines[1];
            var bodyLines = bodyText.Split('\n');
            var hasColonList = !isClientConfirmation && bodyLines.Length > 1
                && bodyLines.All(line => line.IndexOf('：') > 0);
            if (hasColonList)
            {
                var listGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
                listGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                listGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                for (var i = 0; i < bodyLines.Length; i++)
                {
                    listGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var line = bodyLines[i];
                    var colonIndex = line.IndexOf('：');
                    var prefixBlock = new TextBlock
                    {
                        Text = line[..(colonIndex + 1)],
                        FontSize = 13, LineHeight = 22,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = prefixBrush,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 0, 2, i < bodyLines.Length - 1 ? 2 : 0)
                    };
                    var descBlock = new TextBlock
                    {
                        Text = line[(colonIndex + 1)..],
                        FontSize = 13, LineHeight = 22,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = bodyBrush,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 0, 0, i < bodyLines.Length - 1 ? 2 : 0)
                    };
                    Grid.SetRow(prefixBlock, i);
                    Grid.SetColumn(prefixBlock, 0);
                    Grid.SetRow(descBlock, i);
                    Grid.SetColumn(descBlock, 1);
                    listGrid.Children.Add(prefixBlock);
                    listGrid.Children.Add(descBlock);
                }
                textGroup.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xEF)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(14),
                    Padding = new Thickness(14, 9, 14, 9),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = listGrid
                });
            }
            else
            {
                var bodyBlock = new TextBlock
                {
                    TextAlignment = isClientConfirmation ? TextAlignment.Center : TextAlignment.Left,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13, LineHeight = isClientConfirmation ? 20 : 22,
                    Foreground = bodyBrush
                };
                for (var i = 0; i < bodyLines.Length; i++)
                {
                    if (i > 0) bodyBlock.Inlines.Add(new System.Windows.Documents.LineBreak());
                    bodyBlock.Inlines.Add(new System.Windows.Documents.Run(bodyLines[i]) { Foreground = bodyBrush });
                }
                textGroup.Children.Add(bodyBlock);
            }
        }
        return dialog;
    }

    // Use the same template and interaction as the About dialog button.
    private static Button CreateExitButton(string label, bool destructive = false)
    {
        return new Button
        {
            Content = label, Width = 104,
            Height = 36, Margin = new Thickness(0),
            Style = (Style)Application.Current.FindResource(
                destructive ? "JNestDangerDialogButtonStyle" : "JNestDialogButtonStyle")
        };
    }

    private bool ShowExitConfirmation(string name, int pid, int affected)
    {
        var dialog = CreateExitDialog("退出客户端",
            $"确定退出“{name}”？\n退出后该账号将停止运行，未发送的内容可能丢失。"
            + (affected > 1 ? $"该进程关联的 {affected} 个账号将一并退出。" : ""), showWarning: false, isClientConfirmation: true);
        var result = false;
        var stacked = ExitDialogLayout.StackButtons(dialog.Width);
        var buttons = new StackPanel { Orientation = stacked ? Orientation.Vertical : Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        DockPanel.SetDock(buttons, Dock.Bottom);
        ((DockPanel)dialog.Content).Children.Insert(0, buttons);
        var reconsider = CreateExitButton("我再想想");
        reconsider.IsCancel = true;
        reconsider.Margin = stacked ? new Thickness(0, 0, 0, ExitDialogLayout.ButtonGap(dialog.Width)) : new Thickness(0, 0, ExitDialogLayout.ButtonGap(dialog.Width), 0);
        reconsider.Click += (_, _) => dialog.Close();
        var confirm = CreateExitButton("确认退出", destructive: true);
        reconsider.Width = confirm.Width = ExitDialogLayout.ButtonWidth(dialog.Width);
        confirm.Click += (_, _) => { result = true; dialog.Close(); };
        buttons.Children.Add(reconsider);
        buttons.Children.Add(confirm);
        ShowHostedModalDialog(dialog);
        return result;
    }

    private ExitChoice ShowExitChoice()
    {
        var dialog = CreateExitDialog("退出 JNest",
            "请选择退出方式\n仅 JNest：客户端恢复为独立窗口继续运行\n全部退出：关闭本软件及所有已接入客户端", showWarning: false);
        var result = ExitChoice.Cancel;
        var stacked = ExitDialogLayout.StackButtons(dialog.Width);
        var buttons = new StackPanel { Orientation = stacked ? Orientation.Vertical : Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        DockPanel.SetDock(buttons, Dock.Bottom);
        ((DockPanel)dialog.Content).Children.Insert(0, buttons);
        var jnest = CreateExitButton("仅退出 JNest");
        var all = CreateExitButton("全部退出", destructive: true);
        jnest.Width = all.Width = ExitDialogLayout.ButtonWidth(dialog.Width);
        all.Margin = stacked ? new Thickness(0, ExitDialogLayout.ButtonGap(dialog.Width), 0, 0) : new Thickness(ExitDialogLayout.ButtonGap(dialog.Width), 0, 0, 0);
        jnest.Click += (_, _) => { result = ExitChoice.JNestOnly; dialog.Close(); };
        // The exit-choice dialog itself is the confirmation; do not open another prompt.
        all.Click += (_, _) => { result = ExitChoice.All; dialog.Close(); };
        buttons.Children.Add(jnest); buttons.Children.Add(all);
        dialog.Loaded += (_, _) => RestoreHostedModalFromUserClick();
        ShowHostedModalDialog(dialog);
        return result;
    }

    private void ShowExitResults(string message)
    {
        var dialog = CreateExitDialog("全部退出未完成", message);
        var buttons = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        DockPanel.SetDock(buttons, Dock.Bottom);
        ((DockPanel)dialog.Content).Children.Insert(0, buttons);
        var confirm = CreateExitButton("确定");
        confirm.IsDefault = true;
        confirm.IsCancel = true;
        confirm.Width = ExitDialogLayout.ButtonWidth(dialog.Width);
        confirm.Click += (_, _) => dialog.Close();
        buttons.Children.Add(confirm);
        ShowHostedModalDialog(dialog);
    }

    private bool _allExitInProgress;
    private readonly HashSet<int> _exitingClientProcessIds = [];
    private readonly Dictionary<int, int> _processExitVersions = [];

    private int GetProcessExitVersion(int processId)
        => _processExitVersions.GetValueOrDefault(processId);

    private void MarkProcessExitRequested(int processId)
        => _processExitVersions[processId] = GetProcessExitVersion(processId) + 1;

    private bool IsProcessExiting(int processId)
        => _allExitInProgress || processId == _exitingClientProcessId
           || _exitingClientProcessIds.Contains(processId);

    private async Task<bool> TryExitAllHostedClientsAsync()
    {
        // Validate the entire set before terminating any PID: never infer ownership from PID alone.
        var groups = Entries.Where(e => ExitTargetPolicy.IsManaged(e.IsAttached, e.IsManuallyDetached)
                && e.ProcessId > 0)
            .GroupBy(e => e.ProcessId).ToArray();
        var targets = groups.Select(group => group.First()).ToArray();
        ShowTemporaryStatus("正在退出客户端…", TimeSpan.FromHours(1));
        var validated = new List<(Process Process, IntPtr Handle)>();
        var exitRequested = false;
        try
        {
            foreach (var entry in targets)
            {
                if (!entry.ProcessStartUtcTicks.HasValue
                    || !WindowBelongsToProcess(entry.Handle, entry.ProcessId)
                    || TryGetProcessStartUtcTicks(entry.ProcessId) != entry.ProcessStartUtcTicks)
                    throw new InvalidOperationException($"无法验证“{entry.DisplayName}”（PID {entry.ProcessId}）");
                var process = Process.GetProcessById(entry.ProcessId);
                try
                {
                    if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != entry.ProcessStartUtcTicks.Value
                        || !WindowBelongsToProcess(entry.Handle, entry.ProcessId))
                    {
                        process.Dispose();
                        throw new InvalidOperationException($"“{entry.DisplayName}”进程状态已变化（PID {entry.ProcessId}）");
                    }
                    validated.Add((process, entry.Handle));
                }
                catch
                {
                    if (!validated.Any(item => ReferenceEquals(item.Process, process)))
                        process.Dispose();
                    throw;
                }
            }
            foreach (var target in validated)
            {
                _exitingClientProcessIds.Add(target.Process.Id);
                MarkProcessExitRequested(target.Process.Id);
            }
            exitRequested = true;
            var exitTask = ExitBatchService.RunAsync(
                validated.Select(target =>
                    (IExitProcessTarget)new SystemExitProcessTarget(target.Process, target.Handle)).ToArray(),
                TimeSpan.FromMilliseconds(5000),
                TimeSpan.FromSeconds(4));
            // Every client receives WM_CLOSE before the shared grace window. A client
            // still alive afterwards is revalidated by PID/start time/HWND before Kill.
            // Reconcile against the original Process wrappers; never infer exit from a
            // fresh PID lookup that could refer to a reused process identifier.
            var results = (await exitTask).ToArray();
            for (var attempt = 0; attempt < 5; attempt++)
            {
                for (var index = 0; index < results.Length; index++)
                {
                    if (results[index].Confirmed) continue;
                    bool observedExited;
                    try { observedExited = validated[index].Process.HasExited; }
                    catch (Exception exception) when (exception is InvalidOperationException
                        or System.ComponentModel.Win32Exception)
                    {
                        DiagnosticLogService.WriteErrorEvent("exit-all-process-observation", exception);
                        observedExited = false; // Unknown is never assumed exited.
                    }
                    results[index] = ExitCompletionPolicy.Reconcile(results[index], observedExited);
                }
                if (results.All(result => result.Confirmed)) break;
                if (attempt < 4) await Task.Delay(200);
            }
            foreach (var result in results)
            {
                ReconnectDiagnostics.Write($"exit all pid={result.ProcessId} requested={result.Requested} graceful={result.GracefulRequested} kill={result.KillRequested} confirmed={result.Confirmed} error={result.Error ?? "none"}");
            }
            var requested = results.Count(result => result.Requested);
            var graceful = results.Count(result => result.GracefulRequested);
            var forced = results.Count(result => result.KillRequested);
            var confirmed = results.Count(result => result.Confirmed);
            DiagnosticLogService.WriteActivityEvent($"exit-all-confirmation total={targets.Length} requested={requested} graceful={graceful} forced={forced} confirmed={confirmed}");
            if (confirmed == targets.Length) return true;
            var lines = groups.Select((group, index) =>
            {
                var result = results[index];
                var names = string.Join("、", group.Select(entry => entry.DisplayName).Distinct());
                var status = ExitResultPresentation.Status(result);
                return $"{names}：{status}";
            });
            ClearTemporaryStatus();
            ShowExitResults($"共 {targets.Length} 个进程，已确认退出 {confirmed} 个。\n"
                + string.Join("\n", lines)
                + "\nJNest 将保持运行。请求未确认的进程可能仍在完成退出，请先检查状态再重试。");
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or ArgumentException or System.UnauthorizedAccessException)
        {
            ReconnectDiagnostics.Write($"exit all failed phase={(exitRequested ? "execution" : "validation")} total={targets.Length} error={ex.GetType().Name}");
            ClearTemporaryStatus();
            var detail = exitRequested
                ? "全部退出执行过程中发生异常，部分客户端可能已收到退出请求。\nJNest 将保持运行，请检查客户端状态。\n"
                : "全部退出未完成：进程身份验证失败，未请求结束任何进程。\nJNest 将保持运行，请检查客户端状态。\n";
            ShowOwnedMessageBox(
                detail + ex.Message,
                "全部退出未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            ClearTemporaryStatus();
            _exitingClientProcessIds.Clear();
            foreach (var target in validated) target.Process.Dispose();
        }
    }
}
