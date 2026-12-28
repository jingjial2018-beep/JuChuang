using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Toolkit.Uwp.Notifications;
using JuChuang;
using JuChuang.Controls;
using JuChuang.Models;
using JuChuang.Services;

internal static class Program
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "jnest-regression-" + Guid.NewGuid().ToString("N"));
    private static int _failures;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--fixture")) { RunFixture(); return 0; }
        if (args.Contains("--session-probe"))
            return !LockCredentialService.IsConfigured && !JNestLockPersistence.IsLocked
                && !LockCredentialService.Verify("abcdef") ? 0 : 1;
        Directory.CreateDirectory(Root);
        LockCredentialService.DirectoryPathOverride = Path.Combine(Root, "credentials");
        JNestLockPersistence.DirectoryPathOverride = Path.Combine(Root, "lock");
        AppSettings.SettingsPathOverride = Path.Combine(Root, "settings.json");
        AppSettings.ProblemNoticeInterval = TimeSpan.Zero;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await Run("Session credential and legacy file cleanup", Credentials);
                await Run("Unlock gate and relock preserve the newer session lock", RelockAndGate);
                await Run("Old restore failure cannot replace a newer lock", StaleRestoreFailure);
                await Run("Settings write failure reports failure and later recovers", SettingsFailure);
                await Run("Parked window detaches and reattaches without losing its desktop state", ParkedDetachAndReattach);
                await Run("Owned primary discovery validates owner, HWND, PID and start", DiscoveryAndAttach);
                await Run("Toast and second launch use complete tray restore", TrayRestore);
                await Run("Toast waits for discovery and rejects a changed locked account", ToastActivationAccountResolution);
                await Run("Viewed accounts discard stale captures and retain fresh unread alerts", StaleToastObservation);
                await Run("Settings dialog shows save failure and retry result", SettingsDialogFailure);
                await Run("DND equal endpoints show all-day warning without changing policy", DndAllDayHint);
                await Run("Main window frame and workspace ratios", MainWindowAspectRatio);
                await Run("Sidebar collapse sizes the frame to a 1.50 client ratio", SidebarCollapseFrame);
                await Run("Sidebar footer shows the detected local WeChat version only while expanded", SidebarWeChatVersionFooter);
                await Run("Sidebar unread badges require a count for WeChat", SidebarUnreadBadgeVisibility);
                await Run("About dialog copy fits without changing its fixed dimensions", AboutDialogContentAndLayout);
                await Run("Status bar shows date and weekday only", StatusClock);
                await Run("Exit dialog buttons share the About dialog interaction style", ExitDialogButtonStyle);
                await Run("Client exit prompt and explanation align left", ClientExitTextAlignment);
                await Run("Password dialog collapses empty error space", PasswordDialogSpacing);
                await Run("Unlock arrow shares the password field and supports keyboard submission", UnlockFieldLayout);
                await Run("Detached account removal leaves its process running", DetachedAccountRemoval);
                await Run("Repeated exit requests show one dialog and cancelling leaves JNest open", ExitChoiceLifecycle);
                await Run("Exit-all queues JNest close after the original Closing event", ExitAllDeferredClose);
                await Run("Main-window save failures never report success and settings retry persists pending changes", MainWindowSettingsFailure);
                await Run("Guarded runner isolates asynchronous event failures", CoverageHarness.GuardedRunnerIsolation);
                await Run("DND policy time-window matrix", CoverageHarness.DndPolicy);
                await Run("WeChat database ownership decision matrix", CoverageHarness.OwnershipDecide);
                await Run("Exit close policy truth tables", CoverageHarness.ExitPolicyTables);
                await Run("Graceful client exit precedes Kill fallback and preserves process identity", CoverageHarness.ExitBatchLifecycle);
                await Run("Settings persistence roundtrip, backup and merge", CoverageHarness.SettingsPersistence);
                await Run("Diagnostic log rotation, retention and bounds", CoverageHarness.LogRotationAndBounds);
                await Run("WeChat launch timeline correlates only its new process", CoverageHarness.WeChatLaunchTimeline);
                await Run("Popup snapshot keeps client processes separate", PopupSnapshotIsolation);
                await Run("Native host refresh distinguishes transient and confirmed failures", HostedWindowHealth);
                await Run("Diagnostic log directory is recreated after removal", CoverageHarness.LogRootRecreation);
                await Run("Disabled detailed trace does not build messages", CoverageHarness.LazyDebugTrace);
                await Run("Existing mutex opener never creates a missing object", ExistingMutexOpen);
                await Run("Locked JNest disables workspace controls and blocks tray exit bypass", LockedTrayExitBlocked);
                await Run("Titlebar menu button is non-focusable and workspace status uses 13 DIP", TitlebarMenuAndStatusChecks);
                await Run("WeChat dot badge does not alert or set taskbar overlay while counted unread does", WeChatDotDoesNotTriggerAlertOrTaskbarOverlay);
            }
            finally
            {
                LockCredentialService.DirectoryPathOverride = null;
                JNestLockPersistence.DirectoryPathOverride = null;
                AppSettings.SettingsPathOverride = null;
                AppSettings.ProblemNoticeInterval = TimeSpan.FromSeconds(60);
                // Root is a unique probe-owned temporary directory.
                try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
                Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            }
        }));
        Dispatcher.Run();
        return _failures == 0 ? 0 : 1;
    }

    private static Task HostedWindowHealth()
    {
        Assert(HostedWindowHealthPolicy.IsVerified(true, false, false),
            "a verified ShowOnly must not be invalidated by later redraw failures");
        Assert(HostedWindowHealthPolicy.IsVerified(false, true, false),
            "a later transient redraw failure must not report a detach");
        Assert(HostedWindowHealthPolicy.IsVerified(false, false, true),
            "recovery on the second refresh must preserve the attached state");
        Assert(!HostedWindowHealthPolicy.IsVerified(false, false, false),
            "two failed refreshes without a verified show must report a real failure");
        Assert(HostedWindowHealthPolicy.IsClipOnlyFailure(true, 0),
            "visible hosted window with missing clip should not be reported detached");
        Assert(!HostedWindowHealthPolicy.IsClipOnlyFailure(false, 0),
            "missing owner or invalid bounds cannot be treated as clip-only");
        Assert(!HostedWindowHealthPolicy.IsClipOnlyFailure(true, 2),
            "an existing region is not a missing-clip fallback");
        var expected = new NativeMethods.RECT { Left = 11, Top = 0, Right = 2011, Bottom = 1450 };
        Assert(HostedWindowHealthPolicy.HasExpectedClip(2, expected, expected),
            "matching native region must pass validation");
        Assert(!HostedWindowHealthPolicy.HasExpectedClip(0, expected, expected),
            "a missing region must fail strict validation");
        Assert(!HostedWindowHealthPolicy.HasExpectedClip(2,
            new NativeMethods.RECT { Left = 11, Top = 0, Right = 2011, Bottom = 1440 }, expected),
            "incorrectly cropped region must fail strict validation");
        return Task.CompletedTask;
    }

    private static Task PopupSnapshotIsolation()
    {
        var snapshot = new PopupWindowSnapshot();
        snapshot.Add(new IntPtr(11), 101);
        snapshot.Add(new IntPtr(22), 202);
        snapshot.Add(new IntPtr(33), 101);
        snapshot.Add(IntPtr.Zero, 101);
        Assert(snapshot.ForProcess(101).SequenceEqual(new[] { new IntPtr(11), new IntPtr(33) }),
            "a desktop snapshot lost order or included another process's dialog");
        Assert(snapshot.ForProcess(202).SequenceEqual(new[] { new IntPtr(22) }),
            "a second client's dialog was mixed into the first client's scan");
        Assert(snapshot.ForProcess(303).Count == 0, "missing process returned unrelated windows");
        return Task.CompletedTask;
    }

    private static Task ExistingMutexOpen()
    {
        var name = "jnest-regression-" + Guid.NewGuid().ToString("N");
        Assert(ClientLauncher.OpenExistingMutex(name) == IntPtr.Zero,
            "opening a missing mutex unexpectedly created it");
        Assert(!Mutex.TryOpenExisting(name, out _),
            "opening a missing mutex left a named object behind");
        using var owned = new Mutex(false, name);
        var handle = ClientLauncher.OpenExistingMutex(name);
        Assert(handle != IntPtr.Zero, "existing mutex could not be opened for DACL work");
        using var opened = new SafeWaitHandle(handle, ownsHandle: true);
        return Task.CompletedTask;
    }

    private static Task Credentials()
    {
        LockCredentialService.SetPassword("abcdef");
        Assert(!Directory.Exists(LockCredentialService.DirectoryPathOverride!), "credential wrote to disk");
        Assert(LockCredentialService.Verify("abcdef"), "valid credential rejected");
        Assert(!LockCredentialService.Verify("wrong"), "wrong password accepted");
        Assert(LockCredentialService.IsRemovalRequest(true, "", ""), "removal request rejected");
        Assert(!LockCredentialService.IsRemovalRequest(false, "", ""), "setup treated as removal");
        AssertThrows<InvalidOperationException>(() => LockCredentialService.SetPassword("another"));
        AssertThrows<UnauthorizedAccessException>(() => LockCredentialService.ChangePassword("wrong", "ghijkl"));
        LockCredentialService.ChangePassword("abcdef", "ghijkl");
        Assert(!LockCredentialService.Verify("abcdef") && LockCredentialService.Verify("ghijkl"), "password change failed");
        JNestLockPersistence.SaveLocked();
        AssertThrows<InvalidOperationException>(() => LockCredentialService.RemovePassword("ghijkl"));
        JNestLockPersistence.SaveUnlocked();
        AssertThrows<UnauthorizedAccessException>(() => LockCredentialService.RemovePassword("wrong"));
        LockCredentialService.RemovePassword("ghijkl");
        Assert(!LockCredentialService.IsConfigured && !LockCredentialService.Verify("ghijkl"), "removal failed");
        LockCredentialService.SetPassword("abcdef");

        var credentialDirectory = LockCredentialService.DirectoryPathOverride!;
        var markerDirectory = JNestLockPersistence.DirectoryPathOverride!;
        Directory.CreateDirectory(credentialDirectory);
        Directory.CreateDirectory(markerDirectory);
        var credentialPath = Path.Combine(credentialDirectory, "lock-credential.json");
        var markerPath = Path.Combine(markerDirectory, "lock-active.marker");
        File.WriteAllText(credentialPath, "{broken");
        File.WriteAllText(markerPath, "locked-v1");
        JNestLockPersistence.SaveLocked();
        using (var probe = StartChild("--session-probe"))
        {
            Assert(probe.WaitForExit(10000) && probe.ExitCode == 0, "new process retained session lock");
        }
        Assert(LockCredentialService.Verify("abcdef") && JNestLockPersistence.IsLocked, "legacy files replaced current session");
        LockCredentialService.DeleteLegacyCredential();
        JNestLockPersistence.DeleteLegacyMarker();
        Assert(!File.Exists(credentialPath) && !File.Exists(markerPath), "legacy files not removed");
        Assert(LockCredentialService.Verify("abcdef") && JNestLockPersistence.IsLocked, "cleanup altered current session");
        JNestLockPersistence.SaveUnlocked();
        return Task.CompletedTask;
    }

    private static async Task RelockAndGate()
    {
        var window = new MainWindow();
        window.LockForReview();
        Assert(JNestLockPersistence.IsLocked, "first session lock missing");
        window.LockPasswordInput.Password = "abcdef";
        var first = window.UnlockForReview();
        Assert(!window.UnlockJNestButton.IsEnabled && !window.LockPasswordInput.IsEnabled, "verification UI not gated");
        for (var i = 0; i < 10; i++)
            Assert(window.UnlockForReview().IsCompletedSuccessfully, "duplicate submission entered verification");
        await window.ScanEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        window.LockForReview();
        Assert(window.ProtectedForReview && JNestLockPersistence.IsLocked, "second lock failed");
        window.ScanCompletion.SetResult();
        await first;
        Assert(window.ProtectedForReview && JNestLockPersistence.IsLocked, "old restore cleared newer lock");
        Assert(window.WindowHost.Suspensions == 1, "relock suspension is unbalanced");
        window.LockPasswordInput.Password = "abcdef";
        await window.UnlockForReview();
        Assert(!window.ProtectedForReview && !JNestLockPersistence.IsLocked, "fresh unlock failed");
        Assert(window.WindowHost.Suspensions == 0, "final suspension is unbalanced");
    }

    private static async Task StaleRestoreFailure()
    {
        var window = new MainWindow();
        window.LockForReview();
        window.LockPasswordInput.Password = "abcdef";
        var first = window.UnlockForReview();
        await window.ScanEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        window.LockForReview();
        window.ScanCompletion.SetException(new IOException("old scan failed"));
        await first;
        Assert(window.ProtectedForReview && JNestLockPersistence.IsLocked, "old failure damaged new lock");
        Assert(window.LockErrorText.Text == "", "old failure overwrote newer UI");
        Assert(window.WindowHost.Suspensions == 1, "old failure duplicated suspension");
        JNestLockPersistence.SaveUnlocked();
    }

    private static Task SettingsFailure()
    {
        var normal = AppSettings.SettingsPathOverride;
        var blocked = Path.Combine(Root, "blocked-settings-directory");
        File.WriteAllText(blocked, "not a directory");
        AppSettings.SettingsPathOverride = Path.Combine(blocked, "settings.json");
        var notices = new List<string>();
        void Notice(string message) => notices.Add(message);
        AppSettings.SaveProblem += Notice;
        try
        {
            var settings = new AppSettings { DndEnabled = true };
            Assert(!settings.Save(), "write failure reported success");
            Assert(notices.Count == 1 && notices[0].Contains("保存失败"), "failure notification missing");
            File.Delete(blocked);
            Assert(settings.Save() && AppSettings.Load().DndEnabled, "retry lost settings");
        }
        finally { AppSettings.SaveProblem -= Notice; AppSettings.SettingsPathOverride = normal; }
        return Task.CompletedTask;
    }

    private static async Task ParkedDetachAndReattach()
    {
        using var fixture = StartFixture();
        var hwnd = new IntPtr(long.Parse((await fixture.StandardOutput.ReadLineAsync()
            .WaitAsync(TimeSpan.FromSeconds(10)))!));
        try
        {
            using var source = new HwndSource(new HwndSourceParameters("JNest detach regression owner")
                { Width = 1, Height = 1, PositionX = -32000, PositionY = -32000,
                    WindowStyle = unchecked((int)0x80000000) });
            using var host = new ExternalWindowHost();
            source.RootVisual = host;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Assert(host.AttachWindow(hwnd, false), "background attach failed");
                Assert(host.DetachWindow(hwnd, bringToFront: false), "parked client did not detach");
                Assert(!host.Contains(hwnd), "detached client remained hosted");
                Assert(NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) == IntPtr.Zero,
                    "detached client retained manager owner");
                Assert(NativeMethods.IsWindowVisible(hwnd), "detached client remained hidden");
                Assert(NativeMethods.GetWindowRect(hwnd, out var rect)
                    && rect.Left > -10000 && rect.Top > -10000,
                    "detached client remained parked off screen");
                Assert(NativeMethods.GetWindowRgnBox(hwnd, out _) == 0,
                    "detached client retained the host clipping region");
            }
            Assert(host.AttachWindow(hwnd, false), "selected client background attach failed");
            Assert(host.ShowOnly(hwnd), "selected client did not reach the host bounds");
            Assert(NativeMethods.IsChild(source.Handle, hwnd) || NativeMethods.GetWindowRgnBox(hwnd, out _) != 0,
                "selected client lost the host containment");
            Assert(host.DetachWindow(hwnd, bringToFront: false),
                "selected client did not return to the desktop");
        }
        finally
        {
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWLP_HWNDPARENT, IntPtr.Zero);
            await fixture.StandardInput.WriteLineAsync("quit");
            await fixture.StandardInput.FlushAsync();
            await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task DiscoveryAndAttach()
    {
        using var fixture = StartFixture();
        var hwnd = new IntPtr(long.Parse((await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!));
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        Assert(pid == fixture.Id, "unexpected fixture owner");
        try
        {
            using var source = new HwndSource(new HwndSourceParameters("JNest regression owner")
                { Width = 1, Height = 1, PositionX = -32000, PositionY = -32000, WindowStyle = unchecked((int)0x80000000) });
            using var host = new ExternalWindowHost();
            source.RootVisual = host;
            Assert(host.IsReady, "host not initialized");
            var start = fixture.StartTime.ToUniversalTime().Ticks;
            var known = new Dictionary<IntPtr, ClientWindowDiscovery.ManagedWindowIdentity>
                { [hwnd] = new(fixture.Id, start) };
            Assert(ClientWindowDiscovery.FindClientWindows(fixture.Id).Any(c => c.Handle == hwnd), "fixture not discoverable");
            var foreground = NativeMethods.GetForegroundWindow();
            Assert(host.AttachWindow(hwnd, false), "background attach failed");
            Assert(NativeMethods.GetForegroundWindow() == foreground, "background attach stole foreground");
            Assert(NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) == source.Handle
                || NativeMethods.IsChild(source.Handle, hwnd), "manager owner/parent missing");
            Assert(!ClientWindowDiscovery.FindClientWindows(fixture.Id).Any(c => c.Handle == hwnd), "ordinary discovery admitted owned window");
            Assert(Find(known, source.Handle), "verified managed primary excluded");
            Assert(Find(known, source.Handle), "managed primary lost on subsequent scan");
            Assert(!Find(known, IntPtr.Zero), "unknown manager owner accepted");
            Assert(!Find(new(), source.Handle), "unregistered owned popup accepted");
            Assert(!Find(new() { [hwnd] = new(fixture.Id, start + 1) }, source.Handle), "stale process start accepted");
            Assert(!Find(new() { [hwnd] = new(fixture.Id + 1, start) }, source.Handle), "wrong PID accepted");
            host.DetachWindow(hwnd, bringToFront: false);
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWLP_HWNDPARENT, IntPtr.Zero);
            NativeMethods.ShowWindow(hwnd, 7); // SW_SHOWMINNOACTIVE: minimize the fixture only.
            var minimizedForeground = NativeMethods.GetForegroundWindow();
            Assert(host.AttachWindow(hwnd, false), "minimized background attach failed");
            Assert((NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64() & NativeMethods.WS_MINIMIZE) == 0,
                "minimized client was not restored");
            var afterMinimizedAttach = NativeMethods.GetForegroundWindow();
            Assert(afterMinimizedAttach == minimizedForeground,
                $"minimized attach changed foreground: before=0x{minimizedForeground:X}, after=0x{afterMinimizedAttach:X}, fixture=0x{hwnd:X}, manager=0x{source.Handle:X}");
            host.DetachWindow(hwnd, bringToFront: false);

            bool Find(Dictionary<IntPtr, ClientWindowDiscovery.ManagedWindowIdentity> identities, IntPtr owner)
                => ClientWindowDiscovery.FindClientWindows(fixture.Id, owner, identities).Any(c => c.Handle == hwnd);
        }
        finally
        {
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWLP_HWNDPARENT, IntPtr.Zero);
            await fixture.StandardInput.WriteLineAsync("quit");
            await fixture.StandardInput.FlushAsync();
            await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static Task TrayRestore()
    {
        EnsureResources();
        // Instantiate the application type, not the linked lock coordinator harness.
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        try
        {
            // Never show/load the actual main window: that would start client discovery.
            window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
                type.GetMethod("Window_Loaded", BindingFlags.Instance | BindingFlags.NonPublic)!);
            window.SourceInitialized -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), window,
                type.GetMethod("Window_SourceInitialized", BindingFlags.Instance | BindingFlags.NonPublic)!);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -32000; window.Top = -32000; window.ShowActivated = false;
            var host = (ExternalWindowHost)type.GetField("WindowHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            foreach (var state in new[] { WindowState.Normal, WindowState.Minimized })
            {
                window.WindowState = state;
                Call(window, "HideToTray");
                Call(window, "ActivateFromToast", "activate");
                Assert(window.ShowInTaskbar && window.IsVisible && window.WindowState != WindowState.Minimized, "second-launch restore incomplete");
                Assert(!(bool)Field(host, "_ownerMinimized")!, "native host left parked");
                Assert(((DispatcherTimer)Field(window, "_clockTimer")!).IsEnabled, "clock not restarted");
            }
            Call(window, "HideToTray");
            Call(window, "ActivateFromToast", "account=missing&pid=0");
            Assert(window.ShowInTaskbar && !(bool)Field(host, "_ownerMinimized")!, "toast restore incomplete");
            Call(window, "LockJNest_Click", window, new RoutedEventArgs());
            Call(window, "HideToTray");
            Call(window, "ActivateFromToast", "account=missing&pid=0");
            Assert(((System.Windows.Controls.Border)Field(window, "LockOverlay")!).Visibility == Visibility.Visible,
                "locked toast restore exposed workspace");
            Assert((int)Field(host, "_modalDialogSuppressionCount")! == 1, "locked restore resumed hosted clients");
            Assert(((DispatcherTimer)Field(window, "_clockTimer")!).IsEnabled, "locked restore left clock stopped for later unlock");
            var lockState = (JNestLockState)Field(window, "_lockState")!;
            Assert(lockState.BeginUnlock(true), "locked restore lost lock state");
            lockState.UnlockCompleted(); // Avoid actual workspace scanning in this isolated UI test.
            JNestLockPersistence.SaveUnlocked();
        }
        finally
        {
            var lockState = (JNestLockState)Field(window, "_lockState")!;
            if (lockState.Current == JNestLockState.Phase.Locked)
            { lockState.BeginUnlock(true); lockState.UnlockCompleted(); }
            CloseWithoutPrompt(window);
        }
        return Task.CompletedTask;
    }

    private static Task StaleToastObservation()
    {
        EnsureResources();
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        var entry = new ClientWindowEntry(IntPtr.Zero, 42, "Weixin", "Weixin",
            ClientKind.WeChat, "Fixture", null, ClientSessionState.Main);
        var empty = new BadgeResult(false, 0, BadgeConfidenceLevel.NoBadge);
        var one = new BadgeResult(true, 1, BadgeConfidenceLevel.High);
        var two = new BadgeResult(true, 2, BadgeConfidenceLevel.High);
        var submitted = (Dictionary<ClientWindowEntry, DateTime>)Field(window, "_lastAccountToast")!;
        var observedUtc = DateTime.UtcNow;

        try
        {
            ((AppSettings)Field(window, "_settings")!).EnableNotificationSound = false;
            Assert(Apply(empty, entry.BadgeObservationVersion), "could not establish an empty baseline");
            var beforeView = entry.BadgeObservationVersion;
            submitted[entry] = DateTime.UtcNow;
            Call(window, "SetViewedBadgeEntry", entry);
            Assert(!submitted.ContainsKey(entry), "view did not retire the old toast");
            Assert(!Apply(one, beforeView) && !entry.HasMessageAlert, "stale capture changed unread state");

            var whileViewing = entry.BadgeObservationVersion;
            Assert(Apply(one, whileViewing) && entry.MessageAlertCount == 1, "viewed badge did not synchronize");
            Assert(Field(window, "_pendingMessageEntry") is null, "viewed account raised an alert");
            Call(window, "SetViewedBadgeEntry", new object[] { null! });
            Assert(!Apply(two, whileViewing) && entry.MessageAlertCount == 1, "late capture consumed the next unread edge");
            var wrongCount = new BadgeResult(true, 10, BadgeConfidenceLevel.High);
            Assert(Apply(wrongCount, entry.BadgeObservationVersion) && entry.MessageAlertCount == 1
                && Field(window, "_pendingMessageEntry") is null, "one OCR frame raised an alert");
            Assert(Apply(one, entry.BadgeObservationVersion) && entry.MessageAlertCount == 1
                && Field(window, "_pendingMessageEntry") is null, "reading returned to baseline and re-alerted");
            Assert(Apply(two, entry.BadgeObservationVersion) && entry.MessageAlertCount == 1,
                "one numeric change overwrote the baseline");
            Assert(Apply(two, entry.BadgeObservationVersion, 20) && entry.MessageAlertCount == 1,
                "back-to-back observations confirmed the same frame");
            Assert(Apply(two, entry.BadgeObservationVersion) && entry.MessageAlertCount == 2,
                "confirmed numeric change was discarded");
            Assert(ReferenceEquals(Field(window, "_pendingMessageEntry"), entry), "fresh event did not reach notification path");

            submitted[entry] = DateTime.UtcNow;
            var beforeDip = entry.BadgeObservationVersion;
            Assert(Apply(one, beforeDip) && entry.MessageAlertCount == 2, "a transient lower count reset the baseline");
            Assert(Apply(two, beforeDip) && entry.MessageAlertCount == 2 && submitted.ContainsKey(entry),
                "returning to the same count changed the existing Toast");

            var beforeClear = entry.BadgeObservationVersion;
            Assert(Apply(empty, beforeClear) && submitted.ContainsKey(entry), "single empty frame retired the toast");
            Call(window, "DiscardPendingBadgeObservation", entry);
            Assert(Apply(empty, beforeClear) && submitted.ContainsKey(entry),
                "an unavailable frame did not break consecutive clear observations");
            Assert(Apply(empty, beforeClear) && !submitted.ContainsKey(entry) && !entry.HasMessageAlert,
                "confirmed clear did not retire the toast");
            var afterClear = entry.BadgeObservationVersion;
            Assert(Apply(one, afterClear) && !entry.HasMessageAlert, "unconfirmed read-to-unread transition");
            Assert(Apply(one, afterClear) && entry.MessageAlertCount == 1,
                "confirmed read-to-unread transition did not update the count");
        }
        finally
        {
            CloseWithoutPrompt(window);
        }
        return Task.CompletedTask;

        bool Apply(BadgeResult result, long version, int gapMs = 450)
        {
            observedUtc = observedUtc.AddMilliseconds(gapMs);
            return (bool)Call(window, "TryApplyBadgeObservation", entry, result, version, observedUtc, null!)!;
        }
    }

    private static Task ToastActivationAccountResolution()
    {
        EnsureResources();
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        var selection = type.GetProperty("SelectedEntry")!;
        var entries = (ICollection<ClientWindowEntry>)type.GetProperty("Entries")!.GetValue(window)!;
        var lockState = (JNestLockState)Field(window, "_lockState")!;
        using var client = new HwndSource(new HwndSourceParameters("JNest Toast Account Fixture"));
        using var process = Process.GetCurrentProcess();
        var start = process.StartTime.ToUniversalTime().Ticks;
        var entry = new ClientWindowEntry(client.Handle, process.Id, "Weixin", "Weixin",
            ClientKind.WeChat, "Toast fixture", null, ClientSessionState.Main) { ProcessStartUtcTicks = start };
        var processTarget = new ToastArguments()
            .Add("pid", process.Id)
            .Add("start", start.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var pidOnly = processTarget.ToString();
        var target = processTarget.Add("account", "fixture-account").ToString();
        try
        {
            window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
                type.GetMethod("Window_Loaded", BindingFlags.Instance | BindingFlags.NonPublic)!);
            window.SourceInitialized -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), window,
                type.GetMethod("Window_SourceInitialized", BindingFlags.Instance | BindingFlags.NonPublic)!);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -32000;
            window.Top = -32000;
            window.ShowActivated = false;

            Call(window, "ActivateFromToast", target);
            Assert(Field(window, "_pendingToastActivation") is not null && selection.GetValue(window) is null,
                "activation was consumed before discovery");
            entries.Add(entry);
            Call(window, "TryApplyPendingToastActivation");
            Assert(Field(window, "_pendingToastActivation") is not null && selection.GetValue(window) is null,
                "a PID without matching WeChat identity routed the Toast");
            entry.IdentityKey = "fixture-account";
            Call(window, "TryApplyPendingToastActivation");
            Assert(ReferenceEquals(selection.GetValue(window), entry) && Field(window, "_pendingToastActivation") is null,
                "discovered matching account did not consume the pending activation");

            selection.SetValue(window, null);
            Assert(lockState.BeginLock(), "could not enter the locked activation scenario");
            lockState.LockCompleted();
            Call(window, "ActivateFromToast", target);
            Assert(selection.GetValue(window) is null, "Toast selected an account while locked");
            Assert(Field(window, "_pendingToastActivation") is not null, "locked activation was discarded");
            entry.IdentityKey = "replacement-account";
            entry.AccountGeneration++;
            Assert(lockState.BeginUnlock(true), "could not leave the locked activation scenario");
            lockState.UnlockCompleted();
            Call(window, "TryApplyPendingToastActivation");
            Assert(selection.GetValue(window) is null && Field(window, "_pendingToastActivation") is null,
                "locked activation followed a reused account slot");

            Call(window, "ActivateFromToast", pidOnly);
            Assert(selection.GetValue(window) is null, "unidentified WeChat Toast routed by PID alone");
        }
        finally
        {
            if (lockState.Current == JNestLockState.Phase.Locked)
            { lockState.BeginUnlock(true); lockState.UnlockCompleted(); }
            entries.Clear();
            CloseWithoutPrompt(window);
        }
        return Task.CompletedTask;
    }

    private static Task SettingsDialogFailure()
    {
        EnsureResources();
        var normal = AppSettings.SettingsPathOverride;
        var blocked = Path.Combine(Root, "blocked-settings-ui-directory");
        File.WriteAllText(blocked, "not a directory");
        AppSettings.SettingsPathOverride = Path.Combine(blocked, "settings.json");
        var dialog = new SettingsDialog(new AppSettings(), () => { }, () => { });
        try
        {
            Call(dialog, "SaveSettings");
            var status = (TextBlock)Field(dialog, "SaveStatusText")!;
            var retry = (Button)Field(dialog, "RetrySaveButton")!;
            Assert(status.Text.Contains("保存失败") && retry.Visibility == Visibility.Visible, "save failure UI missing");
            File.Delete(blocked);
            Call(dialog, "RetrySave_Click", dialog, new RoutedEventArgs());
            Assert(!status.Text.Contains("失败") && retry.Visibility == Visibility.Collapsed, "retry did not clear failure UI");
        }
        finally { dialog.Close(); AppSettings.SettingsPathOverride = normal; }
        return Task.CompletedTask;
    }

    private static Task DndAllDayHint()
    {
        EnsureResources();
        var dialog = new SettingsDialog(new AppSettings(), () => { }, () => { });
        try
        {
            var toggle = (System.Windows.Controls.Primitives.ToggleButton)Field(dialog, "DndCheck")!;
            var start = (ComboBox)Field(dialog, "DndStartTime")!;
            var end = (ComboBox)Field(dialog, "DndEndTime")!;
            var hint = (TextBlock)Field(dialog, "DndAllDayHint")!;
            Assert(hint.Visibility == Visibility.Collapsed, "DND hint shown while disabled");
            toggle.IsChecked = true;
            start.SelectedValue = 22 * 60;
            end.SelectedValue = 22 * 60;
            Assert(hint.Visibility == Visibility.Visible, "Equal DND endpoints did not show warning");
            end.SelectedValue = 8 * 60;
            Assert(hint.Visibility == Visibility.Collapsed, "DND hint not cleared after end changed");
            end.SelectedValue = 22 * 60;
            toggle.IsChecked = false;
            Assert(hint.Visibility == Visibility.Collapsed, "DND hint shown when disabled");
        }
        finally { dialog.Close(); }
        return Task.CompletedTask;
    }

    private static Task MainWindowAspectRatio()
    {
        EnsureResources();
        var window = (Window)Activator.CreateInstance(typeof(App).Assembly.GetType("JuChuang.MainWindow")!)!;
        try
        {
            var sidebar = (System.Windows.Controls.ColumnDefinition)Field(window, "SidebarColumn")!;
            var client = (FrameworkElement)Field(window, "ClientArea")!;
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(window.Width, window.Height));
            root.Arrange(new Rect(0, 0, window.Width, window.Height));
            var outerRatio = window.Width / window.Height;
            Assert(window.Width == 1115 && window.Height == 752,
                $"main window dimensions are {window.Width}x{window.Height}, expected 1115x752 DIP");
            Assert(Math.Abs(outerRatio - (1115.0 / 752.0)) < 0.001,
                $"main window ratio is {outerRatio:F4}, expected 1.4827");
            var clientRatio = client.ActualWidth / client.ActualHeight;
            Assert(clientRatio is > 1.35 and < 1.41,
                $"native client ratio is {clientRatio:F4}; the outer frame did not preserve its workspace bounds");
            Assert(sidebar.Width.Value == 230, "the account sidebar lost its readable width");
        }
        finally { CloseWithoutPrompt(window); }
        return Task.CompletedTask;
    }

    private static Task SidebarCollapseFrame()
    {
        EnsureResources();
        var window = (Window)Activator.CreateInstance(typeof(App).Assembly.GetType("JuChuang.MainWindow")!)!;
        try
        {
            var sidebar = (System.Windows.Controls.ColumnDefinition)Field(window, "SidebarColumn")!;
            Call(window, "SidebarToggle_Click", window, new RoutedEventArgs());
            Assert(sidebar.Width.Value == 64, "sidebar did not collapse to the 64 DIP rail");
            // Client height is 752 - 44 - 32 - 32 = 644; at the 1.50 target the
            // client is 966 wide, so the collapsed frame is 966 + 64 = 1030.
            Assert(window.Width == 1030,
                $"collapsed frame width is {window.Width}, expected 1030 DIP (client 966x644 at 1.50)");
            Call(window, "SidebarToggle_Click", window, new RoutedEventArgs());
            Assert(sidebar.Width.Value == 230, "sidebar did not expand back to 230 DIP");
            Assert(window.Width == 1115,
                $"expanded frame width is {window.Width}, expected the restored 1115 DIP");
        }
        finally { CloseWithoutPrompt(window); }
        return Task.CompletedTask;
    }

    private static Task SidebarUnreadBadgeVisibility()
    {
        EnsureResources();
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        try
        {
            var template = ((ListBox)Field(window, "AccountsList")!).ItemTemplate;
            foreach (var kind in new[] { ClientKind.WeChat, ClientKind.WhatsApp })
            {
                var entry = new ClientWindowEntry(IntPtr.Zero, 42, "Fixture", "Fixture",
                    kind, "Fixture", null, ClientSessionState.Main);
                var presenter = new ContentPresenter { Content = entry, ContentTemplate = template };
                presenter.ApplyTemplate();
                var dot = (FrameworkElement)template.FindName("UnreadDot", presenter);
                var badge = (FrameworkElement)template.FindName("UnreadBadge", presenter);

                entry.MessageAlertCount = 3;
                entry.AlertDisplayMode = AlertDisplayMode.Count;
                Assert(badge.Visibility == Visibility.Visible && dot.Visibility == Visibility.Collapsed,
                    $"{kind} should display a recognized unread count");

                entry.MessageAlertCount = 0;
                entry.AlertDisplayMode = AlertDisplayMode.Dot;
                var expectedDot = kind == ClientKind.WhatsApp ? Visibility.Visible : Visibility.Collapsed;
                Assert(badge.Visibility == Visibility.Collapsed && dot.Visibility == expectedDot,
                    $"{kind} should use its own rule for an unnumbered badge");

                entry.AlertDisplayMode = AlertDisplayMode.None;
                Assert(badge.Visibility == Visibility.Collapsed && dot.Visibility == Visibility.Collapsed,
                    $"{kind} should hide its badge after clearing unread state");
            }
        }
        finally
        {
            CloseWithoutPrompt(window);
        }
        return Task.CompletedTask;
    }

    private static Task SidebarWeChatVersionFooter()
    {
        EnsureResources();
        var window = (Window)Activator.CreateInstance(typeof(App).Assembly.GetType("JuChuang.MainWindow")!)!;
        try
        {
            var footer = (Border)Field(window, "SidebarWeChatVersionFooter")!;
            var versionText = (TextBlock)Field(window, "SidebarWeChatVersionText")!;
            var entries = (System.Collections.ObjectModel.ObservableCollection<ClientWindowEntry>)
                window.GetType().GetProperty("Entries")!.GetValue(window)!;
            Assert(footer.Visibility == Visibility.Visible,
                "WeChat version footer should be visible while the sidebar is expanded");
            Assert(footer.BorderThickness == new Thickness(0),
                "divider above the WeChat version footer should be removed");
            Assert(versionText.Text == "本机微信版本：未检测到",
                "missing WeChat version should use the 未检测 fallback");

            var wechat = new ClientWindowEntry(new IntPtr(1), 1, "WeChat", "WeChat",
                ClientKind.WeChat, "测试微信", "v4.2.0.12");
            var whatsApp = new ClientWindowEntry(new IntPtr(2), 2, "WhatsApp", "WhatsApp",
                ClientKind.WhatsApp, "测试 WhatsApp", "9.9.9");
            entries.Add(wechat);
            entries.Add(whatsApp);
            Call(window, "UpdateSidebarWeChatVersion");
            Assert(versionText.Text == "本机微信版本：v4.2.0.12",
                "footer did not select the detected WeChat version or included another client");

            Call(window, "SidebarToggle_Click", window, new RoutedEventArgs());
            Assert(footer.Visibility == Visibility.Collapsed,
                "WeChat version footer remained visible while the sidebar was collapsed");
            Call(window, "SidebarToggle_Click", window, new RoutedEventArgs());
            Assert(footer.Visibility == Visibility.Visible,
                "WeChat version footer did not return when the sidebar expanded");

            entries.Remove(wechat);
            Call(window, "UpdateSidebarWeChatVersion");
            Assert(versionText.Text == "本机微信版本：未检测到",
                "footer did not return to 未检测 when no WeChat version remained");
        }
        finally { CloseWithoutPrompt(window); }
        return Task.CompletedTask;
    }

    private static Task AboutDialogContentAndLayout()
    {
        EnsureResources();
        var dialog = new AboutDialog
        {
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false
        };
        try
        {
            Assert(dialog.Width == 540 && dialog.Height == 424,
                "About dialog dimensions changed");
            var description = (TextBlock)Field(dialog, "AboutDescriptionText")!;
            var heading = (TextBlock)Field(dialog, "AboutPrivacyHeadingText")!;
            var privacy = (TextBlock)Field(dialog, "AboutPrivacyText")!;
            var platform = (TextBlock)Field(dialog, "WindowsPlatformText")!;
            var confirm = (Button)Field(dialog, "AboutConfirmButton")!;
            const string expectedDescription = "JNest 是 Windows 本地微信与 WhatsApp 多账号管理工具，支持账号切换、原生窗口恢复和未读消息提醒，简化多账号管理。";
            const string expectedPrivacy = "JNest 在本机接入微信与 WhatsApp 的桌面窗口，根据客户端显示的未读状态提供提醒，消息收发等操作都在各自的客户端内完成。JNest 不修改原生客户端，不读取聊天正文，也不会将聊天记录或联系人信息上传或同步到云端。";
            Assert(description.Text == expectedDescription, "About product description does not match the approved copy");
            Assert(heading.Text == "本地运行与隐私", "About privacy heading changed");
            Assert(privacy.Text == expectedPrivacy, "About privacy copy does not match the approved copy");
            Assert(privacy.FontSize == description.FontSize
                && ((System.Windows.Media.SolidColorBrush)privacy.Foreground).Color
                    == ((System.Windows.Media.SolidColorBrush)description.Foreground).Color,
                "About privacy text should match the product description's font size and color");
            Assert(heading.FontWeight == FontWeights.SemiBold,
                "About privacy heading emphasis changed");

            dialog.Show();
            dialog.UpdateLayout();
            Assert(description.ActualHeight > 0 && privacy.ActualHeight > 0,
                "About description or privacy copy did not render");
            var privacyBottom = privacy.TranslatePoint(new Point(0, privacy.ActualHeight), dialog).Y;
            var platformTop = platform.TranslatePoint(new Point(0, 0), dialog).Y;
            var buttonBottom = confirm.TranslatePoint(new Point(0, confirm.ActualHeight), dialog).Y;
            Assert(privacyBottom <= platformTop,
                $"About privacy copy overlaps the Windows platform footer (privacyBottom={privacyBottom:F1}, platformTop={platformTop:F1}, privacyHeight={privacy.ActualHeight:F1}, descriptionHeight={description.ActualHeight:F1}, dialog={dialog.ActualWidth:F1}x{dialog.ActualHeight:F1})");
            Assert(platformTop >= 0 && buttonBottom <= dialog.ActualHeight,
                "About platform text or confirm button is outside the fixed dialog bounds");
        }
        finally { dialog.Close(); }
        return Task.CompletedTask;
    }

    private static Task StatusClock()
    {
        EnsureResources();
        var window = (Window)Activator.CreateInstance(typeof(App).Assembly.GetType("JuChuang.MainWindow")!)!;
        try
        {
            Call(window, "UpdateLocalClock");
            var date = (TextBlock)Field(window, "LocalDateText")!;
            Assert(System.Text.RegularExpressions.Regex.IsMatch(date.Text, @"^\d{1,2}月\d{1,2}日 星期[一二三四五六日]$"),
                "status date should read like 11月30日 星期一 (full weekday, one space, no time)");
            Assert(window.FindName("LocalWeekdayText") is null && window.FindName("LocalTimeText") is null,
                "status bar should carry a single date/weekday text and no clock");
            Assert(date.FontSize == 13 && date.Foreground.ToString() == "#FF596273",
                "status date typography changed");
            Assert(window.FindName("LocalDateTimeSeparatorText") is null,
                "status clock still contains a separator");
        }
        finally { CloseWithoutPrompt(window); }
        return Task.CompletedTask;
    }

    private static Task PasswordDialogSpacing()
    {
        EnsureResources();
        var dialog = new LockPasswordDialog();
        try
        {
            Assert(dialog.FindName("Heading") is null,
                "password dialog repeats its title inside the content");
            var label = (TextBlock)Field(dialog, "NewPasswordLabel")!;
            Assert(label.Text == "设置锁定密码（至少 6 位）",
                "first password label is incorrect");
            Assert(dialog.SizeToContent == SizeToContent.Height,
                "password dialog height no longer fits its content");
            var field = (PasswordBox)Field(dialog, "NewPasswordBox")!;
            Assert(dialog.Width < 410 && field.Height < 44
                && ((FrameworkElement)dialog.Content).Width < 300,
                "password setup did not become more compact");
            var error = (TextBlock)Field(dialog, "ErrorText")!;
            Assert(error.Visibility == Visibility.Collapsed,
                "empty password error reserves space");
            error.Text = "测试错误";
            Assert(error.Visibility == Visibility.Visible,
                "password error is hidden when populated");
            error.Text = "";
            Assert(error.Visibility == Visibility.Collapsed,
                "cleared password error still reserves space");
        }
        finally { dialog.Close(); }
        return Task.CompletedTask;
    }

    private static Task UnlockFieldLayout()
    {
        EnsureResources();
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        try
        {
            var field = (PasswordBox)Field(window, "LockPasswordInput")!;
            var arrow = (Button)Field(window, "UnlockJNestButton")!;
            Assert(ReferenceEquals(field.Parent, arrow.Parent) && Grid.GetColumn(arrow) > Grid.GetColumn(field),
                "unlock arrow is outside the password field or on the wrong side");
            Assert(arrow.Content is System.Windows.Shapes.Path && arrow.IsDefault
                && System.Windows.Automation.AutomationProperties.GetName(arrow) == "解锁",
                "unlock arrow lacks its glyph, keyboard default or accessible name");
            var error = (TextBlock)Field(window, "LockErrorText")!;
            Assert(error.Visibility == Visibility.Collapsed, "an empty unlock error added a gap");
            error.Text = "密码不正确";
            Assert(error.Visibility == Visibility.Visible, "unlock error text did not become visible");
        }
        finally { CloseWithoutPrompt(window); }
        return Task.CompletedTask;
    }

    private static Task ExitDialogButtonStyle()
    {
        EnsureResources();
        var method = typeof(App).Assembly.GetType("JuChuang.MainWindow")!.GetMethod("CreateExitButton",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var normal = (Button)method.Invoke(null, ["仅退出 JNest", false])!;
        var danger = (Button)method.Invoke(null, ["全部退出", true])!;
        var shared = (Style)Application.Current.FindResource("JNestDialogButtonStyle");
        Assert(ReferenceEquals(normal.Style, shared),
            "normal exit button uses a different template from the About dialog");
        Assert(ReferenceEquals(danger.Style.BasedOn, shared),
            "danger exit button uses a different interaction template");
        Assert(normal.Height == 40 && danger.Height == 40,
            "exit dialog button height differs from the About dialog");
        return Task.CompletedTask;
    }

    private static Task ClientExitTextAlignment()
    {
        EnsureResources();
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        window.SourceInitialized -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), window,
            type.GetMethod("Window_SourceInitialized", BindingFlags.Instance | BindingFlags.NonPublic)!);
        _ = new WindowInteropHelper(window).EnsureHandle();
        try
        {
            var dialog = (Window)Call(window, "CreateExitDialog", "退出客户端",
                "确定退出测试账号吗？\n将结束客户端进程并退出登录，未保存的内容可能丢失。", false, true)!;
            try
            {
                var scroll = ((DockPanel)dialog.Content).Children.OfType<ScrollViewer>().Single();
                var text = ((StackPanel)scroll.Content).Children.OfType<TextBlock>().ToArray();
                Assert(text.Length == 2 && text.All(block =>
                    block.TextAlignment == TextAlignment.Left && block.TextWrapping == TextWrapping.Wrap),
                    "client exit text must wrap from a shared left edge");
            }
            finally { dialog.Close(); }
        }
        finally { CloseWithoutPrompt(window); }
        return Task.CompletedTask;
    }

    private static Task DetachedAccountRemoval()
    {
        EnsureResources();
        var window = (Window)Activator.CreateInstance(typeof(App).Assembly.GetType("JuChuang.MainWindow")!)!;
        using var process = Process.GetCurrentProcess();
        var start = process.StartTime.ToUniversalTime().Ticks;
        var entry = new ClientWindowEntry(new IntPtr(0x123456), process.Id, "Weixin", "Weixin",
            ClientKind.WeChat, "测试账号")
        {
            ProcessStartUtcTicks = start,
            IsManuallyDetached = true,
            IsAttached = false
        };
        try
        {
            var entries = (System.Collections.ObjectModel.ObservableCollection<ClientWindowEntry>)
                window.GetType().GetProperty("Entries")!.GetValue(window)!;
            entries.Add(entry);
            var button = new Button { CommandParameter = entry };
            Call(window, "CloseEntry_Click", button, new RoutedEventArgs(Button.ClickEvent, button));
            Assert(!entries.Contains(entry), "detached account remained in list");
            var suppressed = (HashSet<(int ProcessId, long StartUtcTicks)>)Field(window, "_removedDetachedProcesses")!;
            Assert(suppressed.Contains((process.Id, start)), "background scan could immediately reinsert detached process");
            Assert(!process.HasExited, "detached account removal terminated its process");
        }
        finally { CloseWithoutPrompt(window); }
        return Task.CompletedTask;
    }

    private static Task MainWindowSettingsFailure()
    {
        EnsureResources();
        var normal = AppSettings.SettingsPathOverride;
        var blocked = Path.Combine(Root, "blocked-main-settings");
        File.WriteAllText(blocked, "not a directory");
        AppSettings.SettingsPathOverride = Path.Combine(blocked, "settings.json");
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        var interval = AppSettings.ProblemNoticeInterval;
        AppSettings.ProblemNoticeInterval = TimeSpan.FromDays(1);
        try
        {
            var settings = (AppSettings)Field(window, "_settings")!;
            settings.WeChatExecutablePath = "pending-wechat.exe";
            settings.AccountNamesByIdentity["test-account"] = "Pending name";
            Assert(!(bool)Call(window, "TrySaveSettings")!, "failed main-window save reported success");
            Assert(!(bool)Call(window, "SaveAccountOrder")!, "failed order save reported success");
            var status = (TextBlock)Field(window, "StatusMessageText")!;
            Assert(status.Text.Contains("保存失败") && status.Text.Contains("重试"),
                "repeated failure was hidden by notification throttling");
            File.Delete(blocked);
            var dialog = new SettingsDialog(settings, () => { }, () => { });
            try { Call(dialog, "RetrySave_Click", dialog, new RoutedEventArgs()); }
            finally { dialog.Close(); }
            var loaded = AppSettings.Load();
            Assert(loaded.WeChatExecutablePath == "pending-wechat.exe"
                && loaded.AccountNamesByIdentity["test-account"] == "Pending name",
                "settings-page retry lost pending main-window changes");
            Assert((bool)Call(window, "SaveAccountOrder")!, "order save did not recover");
        }
        finally
        {
            CloseWithoutPrompt(window);
            AppSettings.SettingsPathOverride = normal;
            AppSettings.ProblemNoticeInterval = interval;
        }
        return Task.CompletedTask;
    }

    private static void EnsureResources()
    {
        if (Application.Current is not null) return;
        // Load styles only. Constructing App would schedule its real startup and
        // could launch window discovery when the dispatcher pumps again.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "ProbeAppResources.xaml"));
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = new XElement(ns + "ResourceDictionary",
            new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
            document.Root!.Element(ns + "Application.Resources")!.Nodes());
        app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
    }

    private static async Task ExitChoiceLifecycle()
    {
        EnsureResources();
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        foreach (var fromTray in new[] { true, false })
        {
            var window = (Window)Activator.CreateInstance(type)!;
            window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
                type.GetMethod("Window_Loaded", BindingFlags.Instance | BindingFlags.NonPublic)!);
            window.SourceInitialized -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), window,
                type.GetMethod("Window_SourceInitialized", BindingFlags.Instance | BindingFlags.NonPublic)!);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -32000;
            window.Top = -32000;
            window.ShowActivated = false;

            var closingCount = 0;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closing += (_, _) => closingCount++;
            window.Closed += (_, _) => closed.SetResult();
            try
            {
                window.Show();
                if (fromTray)
                {
                    window.WindowState = WindowState.Minimized;
                    Call(window, "HideToTray");
                    Call(window, "ExitFromTray");
                    Call(window, "ExitFromTray");
                }
                else
                {
                    window.Close();
                }

                var expectedClosingCount = fromTray ? 0 : 1;
                Assert(closingCount == expectedClosingCount && !closed.Task.IsCompleted,
                    "exit request started closing before confirmation");
                await window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = (Window?)Call(window, "GetTopmostHostedModal");
                    try
                    {
                        Assert(dialog is { IsVisible: true } && window.IsVisible && window.ShowInTaskbar
                            && window.WindowState != WindowState.Minimized, "exit dialog or its owner was not restored");
                        Call(window, "ExitFromTray");
                        Assert(ReferenceEquals(dialog, Call(window, "GetTopmostHostedModal"))
                            && window.OwnedWindows.OfType<Window>().Count(item => item.IsVisible) == 1
                            && closingCount == expectedClosingCount, "another exit request opened a second dialog or closed the owner");
                    }
                    finally
                    {
                        dialog?.Close();
                    }
                }, DispatcherPriority.Background).Task;

                Assert(window.IsVisible && !closed.Task.IsCompleted
                    && closingCount == expectedClosingCount && !(bool)Field(window, "_exitChoicePending")!,
                    "dismissing the exit dialog did not cancel the request");

                Call(window, "ExitFromTray");
                await window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = (Window?)Call(window, "GetTopmostHostedModal");
                    try
                    {
                        Assert(dialog is { IsVisible: true }, "a cancelled exit left the dialog blocked");
                        var buttons = ((DockPanel)dialog!.Content).Children.OfType<StackPanel>().Single();
                        var label = fromTray ? "仅退出 JNest" : "全部退出";
                        var button = buttons.Children.OfType<Button>().Single(item => Equals(item.Content, label));
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    finally
                    {
                        if (dialog?.IsVisible == true) dialog.Close();
                    }
                }, DispatcherPriority.Background).Task;
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(closingCount == expectedClosingCount + (fromTray ? 1 : 2),
                    "the approved exit did not follow the expected close sequence");
            }
            finally
            {
                if (!closed.Task.IsCompleted) CloseWithoutPrompt(window);
            }
        }
    }

    private static async Task ExitAllDeferredClose()
    {
        EnsureResources();
        var window = new Window { ShowInTaskbar = false, Left = -32000, Top = -32000 };
        Task? deferredClose = null;
        var closingCount = 0;
        var closed = false;
        window.Closing += (_, e) =>
        {
            closingCount++;
            if (closingCount != 1) return;
            e.Cancel = true;
            deferredClose = DeferredWindowClose.ScheduleAsync(window);
        };
        window.Closed += (_, _) => closed = true;
        window.Show();
        window.Close();
        if (deferredClose is null)
            throw new InvalidOperationException("Deferred close task was not scheduled.");
        Assert(!closed && closingCount == 1,
            "exit-all close ran inside the original Closing event");
        await deferredClose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(closed && closingCount == 2, "deferred exit-all close did not finish");
    }

    private static async Task LockedTrayExitBlocked()
    {
        EnsureResources();
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        var lockState = (JNestLockState)Field(window, "_lockState")!;
        try
        {
            window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
                type.GetMethod("Window_Loaded", BindingFlags.Instance | BindingFlags.NonPublic)!);
            window.SourceInitialized -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), window,
                type.GetMethod("Window_SourceInitialized", BindingFlags.Instance | BindingFlags.NonPublic)!);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -32000;
            window.Top = -32000;
            window.ShowActivated = false;
            window.Show();

            Assert(lockState.BeginLock(), "could not lock test window");
            Call(window, "ShowLockScreen");
            lockState.LockCompleted();

            var workspaceGrid = (Grid)Field(window, "WorkspaceContentGrid")!;
            var lockError = (TextBlock)Field(window, "LockErrorText")!;
            Assert(!workspaceGrid.IsEnabled, "workspace remained keyboard-interactive while locked");

            Call(window, "ExitFromTray");
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task;
            Assert(!(bool)Field(window, "_exitChoicePending")!, "locked tray exit queued an exit choice dialog");
            Assert(Call(window, "GetTopmostHostedModal") is null, "locked tray exit opened a modal dialog");
            Assert(lockError.Text.Contains("解锁", StringComparison.Ordinal), "locked tray exit did not prompt user to unlock");

            Call(window, "Settings_Click", window, new RoutedEventArgs());
            Call(window, "About_Click", window, new RoutedEventArgs());
            Call(window, "PopOutButton_Click", window, new RoutedEventArgs());
            Assert(Call(window, "GetTopmostHostedModal") is null, "locked menu actions opened a modal dialog");

            Assert(lockState.BeginUnlock(true), "could not unlock test window");
            lockState.UnlockCompleted();
        }
        finally
        {
            if (lockState.Current == JNestLockState.Phase.Locked)
            {
                lockState.BeginUnlock(true);
                lockState.UnlockCompleted();
            }
            CloseWithoutPrompt(window);
        }
    }

    private static Task TitlebarMenuAndStatusChecks()
    {
        EnsureResources();
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        try
        {
            var menuButton = (Button)Field(window, "MainMenuButton")!;
            var statusText = (TextBlock)Field(window, "CurrentStatusText")!;
            Assert(!menuButton.Focusable, "MainMenuButton remained focusable and can stay highlighted after closing menu");
            Assert(Math.Abs(statusText.FontSize - 13.0) < 0.01, $"Expected CurrentStatusText FontSize 13, got {statusText.FontSize}");
        }
        finally
        {
            CloseWithoutPrompt(window);
        }
        return Task.CompletedTask;
    }

    private static Task WeChatDotDoesNotTriggerAlertOrTaskbarOverlay()
    {
        EnsureResources();
        var type = typeof(App).Assembly.GetType("JuChuang.MainWindow")!;
        var window = (Window)Activator.CreateInstance(type)!;
        var entries = (ICollection<ClientWindowEntry>)type.GetProperty("Entries")!.GetValue(window)!;
        var wechat = new ClientWindowEntry(new IntPtr(0x2100), 4100, "Weixin", "Weixin",
            ClientKind.WeChat, "微信测试", null, ClientSessionState.Main);
        var whatsapp = new ClientWindowEntry(new IntPtr(0x2200), 4200, "WhatsApp", "WhatsApp",
            ClientKind.WhatsApp, "WhatsApp测试", null, ClientSessionState.Main);
        var observedUtc = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        try
        {
            entries.Add(wechat);
            entries.Add(whatsapp);

            Apply(wechat, BadgeResult.NoBadge);
            Apply(wechat, BadgeResult.Dot);
            Assert(wechat.AlertDisplayMode == AlertDisplayMode.None && wechat.MessageAlertCount == 0,
                "WeChat dot unexpectedly set sidebar alert state");
            Assert(window.TaskbarItemInfo?.Overlay is null,
                "WeChat dot unexpectedly set taskbar unread overlay");
            Assert(Field(window, "_pendingStatusText") is null,
                "WeChat dot unexpectedly triggered account attention notification");

            // A confirmed numeric unread badge for WeChat must still alert.
            var one = new BadgeResult(true, 1, BadgeConfidenceLevel.High);
            Apply(wechat, one);
            Apply(wechat, one);
            Assert(wechat.AlertDisplayMode == AlertDisplayMode.Count && wechat.MessageAlertCount == 1,
                "WeChat counted unread did not set sidebar count");
            Assert(window.TaskbarItemInfo?.Overlay is not null,
                "WeChat counted unread did not set taskbar unread overlay");
            Assert(Field(window, "_pendingStatusText") is not null,
                "WeChat counted unread did not trigger account attention notification");

            // Clear WeChat and confirm WhatsApp still supports pure dot badges.
            Apply(wechat, BadgeResult.NoBadge);
            Apply(wechat, BadgeResult.NoBadge);
            Assert(window.TaskbarItemInfo?.Overlay is null, "clearing WeChat did not clear taskbar overlay");

            Apply(whatsapp, BadgeResult.NoBadge);
            Apply(whatsapp, BadgeResult.Dot);
            Assert(whatsapp.AlertDisplayMode == AlertDisplayMode.Dot,
                "WhatsApp dot badge stopped displaying");
            Assert(window.TaskbarItemInfo?.Overlay is not null,
                "WhatsApp dot badge did not set taskbar unread overlay");
        }
        finally
        {
            CloseWithoutPrompt(window);
        }
        return Task.CompletedTask;

        void Apply(ClientWindowEntry target, BadgeResult result, int gapMs = 450)
        {
            observedUtc = observedUtc.AddMilliseconds(gapMs);
            Call(window, "TryApplyBadgeObservation", target, result, target.BadgeObservationVersion, observedUtc, null!);
        }
    }

    private static object? Field(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static object? Call(object target, string name, params object[] args)
        => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static void CloseWithoutPrompt(Window window)
    {
        window.GetType().GetField("_exitAllCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        window.GetType().GetField("_trayExitRequested", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        window.Close();
    }

    private static Process StartChild(string argument)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Cannot start fixture");
    }
    private static Process StartFixture() => StartChild("--fixture");
    private static void RunFixture()
    {
        using var source = new HwndSource(new HwndSourceParameters("聚窗窗口托管测试")
            { Width = 1200, Height = 1000, PositionX = -32000, PositionY = -32000, WindowStyle = unchecked((int)0x90000000) });
        source.RootVisual = new Border();
        SetWindowText(source.Handle, "聚窗窗口托管测试");
        Console.WriteLine(source.Handle.ToInt64()); Console.Out.Flush();
        var dispatcher = Dispatcher.CurrentDispatcher;
        _ = Task.Run(() => { Console.ReadLine(); dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); });
        Dispatcher.Run();
    }
    private static async Task Run(string name, Func<Task> action)
    {
        try { await action(); Console.WriteLine($"PASS: {name}"); }
        catch (Exception exception) { _failures++; Console.Error.WriteLine($"FAIL: {name}: {exception}"); }
    }
    private static void Assert(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
    private static void AssertThrows<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}");
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(IntPtr hwnd, string title);
}
