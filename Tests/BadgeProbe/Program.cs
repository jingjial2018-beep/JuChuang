using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Diagnostics;
using JuChuang.Models;
using JuChuang.Services;

if (args.Length == 7 && args[0].Equals("--crop", StringComparison.OrdinalIgnoreCase))
{
    using var source = new Bitmap(args[1]);
    var cropBounds = new Rectangle(
        int.Parse(args[2]),
        int.Parse(args[3]),
        int.Parse(args[4]),
        int.Parse(args[5]));
    using var crop = source.Clone(cropBounds, source.PixelFormat);
    var scale = double.Parse(args[6], System.Globalization.CultureInfo.InvariantCulture);
    var result = BadgeDetector.DetectBitmap(crop, ClientKind.WhatsApp, scale);
    var diagnostic = BadgeDetector.DiagnoseBitmap(crop, ClientKind.WhatsApp, scale);
    Console.WriteLine($"crop={crop.Width}x{crop.Height}, dpiScale={scale:F2}");
    Console.WriteLine($"result={result}");
    Console.WriteLine(diagnostic.Trace);
    return result is { HasAlert: true, Number: > 0 } ? 0 : 1;
}

var failures = new List<string>();

// A timed-out native capture must not be launched again while still in flight,
// and a completed timed-out capture must observe its per-window cooldown.
var captureGate = new BadgeCaptureGate();
var captureNow = DateTime.UtcNow;
var captureHandle = new IntPtr(1234);
const int capturePid = 5678;
var firstCapture = captureGate.TryBegin(captureHandle, capturePid, captureNow);
var duplicateCapture = captureGate.TryBegin(captureHandle, capturePid, captureNow);
// A timed-out native worker remains gated even after its retry cooldown expires.
captureGate.Defer(captureHandle, capturePid, captureNow.AddSeconds(15));
var afterCooldownStillInFlight = captureGate.TryBegin(
    captureHandle, capturePid, captureNow.AddSeconds(16));

// A separate completed capture verifies that the cooldown is applied after its worker exits.
var cooldownHandle = new IntPtr(1235);
var cooldownCapture = captureGate.TryBegin(cooldownHandle, capturePid, captureNow);
captureGate.Defer(cooldownHandle, capturePid, captureNow.AddSeconds(15));
captureGate.Complete(cooldownHandle, capturePid);
var duringCooldown = captureGate.TryBegin(cooldownHandle, capturePid, captureNow.AddSeconds(14));
var afterCooldown = captureGate.TryBegin(cooldownHandle, capturePid, captureNow.AddSeconds(16));
var otherProcessCapture = captureGate.TryBegin(captureHandle, capturePid + 1, captureNow);
captureGate.Complete(captureHandle, capturePid);
captureGate.Complete(cooldownHandle, capturePid);
captureGate.Complete(captureHandle, capturePid + 1);
var captureGatePassed =
    firstCapture == BadgeCaptureStartResult.Started
    && duplicateCapture == BadgeCaptureStartResult.AlreadyRunning
    && afterCooldownStillInFlight == BadgeCaptureStartResult.AlreadyRunning
    && cooldownCapture == BadgeCaptureStartResult.Started
    && duringCooldown == BadgeCaptureStartResult.CoolingDown
    && afterCooldown == BadgeCaptureStartResult.Started
    && otherProcessCapture == BadgeCaptureStartResult.Started;
Console.WriteLine($"Badge capture gate isolation: {(captureGatePassed ? "PASS" : "FAIL")}");
if (!captureGatePassed) failures.Add("badge capture in-flight and cooldown isolation");

// R2: Abandoned timeout frees slot, triggers process-instance degradation at 3 timeouts,
// recovers on RecordHealthy, and never leaks degradation across PID reuse.
var r2Gate = new BadgeCaptureGate();
var r2Now = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
var r2Hwnd = new IntPtr(9001);
var r2Pid = 8800;
var r2Start1 = 1000L;
var r2Start2 = 2000L;
var r2Begin1 = r2Gate.TryBegin(r2Hwnd, r2Pid, r2Start1, r2Now, out var r2Id1);
var r2Deg1 = r2Gate.AbandonAndRecordTimeout(r2Hwnd, r2Pid, r2Start1, r2Id1, r2Now);
var r2SlotFreed = r2Gate.ActiveInFlightCount == 0;
r2Gate.Complete(r2Hwnd, r2Pid, r2Id1); // late completion must be a no-op
var r2Begin2 = r2Gate.TryBegin(r2Hwnd, r2Pid, r2Start1, r2Now.AddSeconds(20), out var r2Id2);
var r2Deg2 = r2Gate.AbandonAndRecordTimeout(r2Hwnd, r2Pid, r2Start1, r2Id2, r2Now.AddSeconds(20));
var r2Begin3 = r2Gate.TryBegin(r2Hwnd, r2Pid, r2Start1, r2Now.AddSeconds(40), out var r2Id3);
var r2Deg3 = r2Gate.AbandonAndRecordTimeout(r2Hwnd, r2Pid, r2Start1, r2Id3, r2Now.AddSeconds(40));
var r2BlockedWhileDegraded = r2Gate.TryBegin(r2Hwnd, r2Pid, r2Start1, r2Now.AddSeconds(60), out _) == BadgeCaptureStartResult.Degraded;
var r2PidReuseAllowed = r2Gate.TryBegin(r2Hwnd, r2Pid, r2Start2, r2Now.AddSeconds(60), out var r2ReuseId) == BadgeCaptureStartResult.Started;
r2Gate.Complete(r2Hwnd, r2Pid, r2ReuseId);
r2Gate.RecordHealthy(r2Pid, r2Start1);
var r2Recovered = r2Gate.TryBegin(r2Hwnd, r2Pid, r2Start1, r2Now.AddSeconds(65), out var r2RecId) == BadgeCaptureStartResult.Started;
r2Gate.Complete(r2Hwnd, r2Pid, r2RecId);
var r2Passed = r2Begin1 == BadgeCaptureStartResult.Started && !r2Deg1 && r2SlotFreed
    && r2Begin2 == BadgeCaptureStartResult.Started && !r2Deg2
    && r2Begin3 == BadgeCaptureStartResult.Started && r2Deg3
    && r2BlockedWhileDegraded && r2PidReuseAllowed && r2Recovered;
Console.WriteLine($"Badge capture gate R2 abandon/degrade/recover/PID-reuse: {(r2Passed ? "PASS" : "FAIL")}");
if (!r2Passed) failures.Add("badge capture gate R2 abandon/degrade/recover/PID-reuse");

// S1: Production DetectAsync path degrades after 3 timeouts, blocks during probe interval,
// keeps degraded on failed probe, and auto-recovers via RecordHealthy when probe succeeds.
var s1Now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
var s1ShouldHang = true;
var s1Gate = new BadgeCaptureGate(degradedProbeInterval: TimeSpan.FromMinutes(5));
var s1Detector = new BadgeDetector(
    captureGate: s1Gate,
    detectCoreOverride: (_, _) =>
    {
        if (s1ShouldHang) Thread.Sleep(400);
        return new BadgeCaptureAttempt(BadgeCaptureStatus.Completed, new BadgeResult(true, 2, BadgeConfidenceLevel.High));
    },
    utcNowOverride: () => s1Now,
    captureTimeoutOverride: TimeSpan.FromMilliseconds(40));
var s1Hwnd = new IntPtr(9099);
var s1Pid = 9901;
var s1Start = 7777L;
var s1T1 = s1Detector.DetectAsync(s1Hwnd, ClientKind.WeChat, s1Pid, s1Start).GetAwaiter().GetResult();
s1Now = s1Now.AddSeconds(20);
var s1T2 = s1Detector.DetectAsync(s1Hwnd, ClientKind.WeChat, s1Pid, s1Start).GetAwaiter().GetResult();
s1Now = s1Now.AddSeconds(20);
var s1T3 = s1Detector.DetectAsync(s1Hwnd, ClientKind.WeChat, s1Pid, s1Start).GetAwaiter().GetResult();
s1Now = s1Now.AddMinutes(1);
var s1Blocked = s1Detector.DetectAsync(s1Hwnd, ClientKind.WeChat, s1Pid, s1Start).GetAwaiter().GetResult();
// Advance past 5-minute probe interval while still hung -> probe runs, fails, stays degraded.
s1Now = s1Now.AddMinutes(5);
var s1FailedProbe = s1Detector.DetectAsync(s1Hwnd, ClientKind.WeChat, s1Pid, s1Start).GetAwaiter().GetResult();
var s1StillDegradedAfterFail = s1Gate.IsProcessDegraded(s1Pid, s1Start);
// Advance past next 5-minute probe interval after client recovers -> probe succeeds and clears degradation.
s1ShouldHang = false;
s1Now = s1Now.AddMinutes(6);
var s1RecoveredProbe = s1Detector.DetectAsync(s1Hwnd, ClientKind.WeChat, s1Pid, s1Start).GetAwaiter().GetResult();
var s1ClearedAfterSuccess = !s1Gate.IsProcessDegraded(s1Pid, s1Start);
var s1Passed = s1T1.Status == BadgeCaptureStatus.TimedOut
    && s1T2.Status == BadgeCaptureStatus.TimedOut
    && s1T3.Status == BadgeCaptureStatus.Degraded
    && s1Blocked.Status == BadgeCaptureStatus.Degraded
    && s1FailedProbe.Status == BadgeCaptureStatus.Degraded
    && s1StillDegradedAfterFail
    && s1RecoveredProbe.Status == BadgeCaptureStatus.Completed
    && s1RecoveredProbe.Result is { HasAlert: true, Number: 2 }
    && s1ClearedAfterSuccess;
Console.WriteLine($"BadgeDetector S1 production degraded probe & recovery: {(s1Passed ? "PASS" : "FAIL")}");
if (!s1Passed) failures.Add("badge detector S1 production degraded probe & recovery");

// The shell/window activity event is a scan trigger, not proof of unread.
// Protect no-badge baseline and transitions from spurious notifications.
var notificationCases = new (string Name, BadgeResult? Previous, BadgeResult Current, bool Expected)[]
{
    ("initial unread is baseline, not a new notification", null,
        new BadgeResult(true, 1, BadgeConfidenceLevel.High), false),
    ("new unread after clear notifies", new BadgeResult(false, 0, BadgeConfidenceLevel.NoBadge),
        new BadgeResult(true, 1, BadgeConfidenceLevel.High), true),
    ("new unread dot still qualifies for the general attention policy",
        BadgeResult.NoBadge, BadgeResult.Dot, true),
    ("unchanged count does not notify", new BadgeResult(true, 2, BadgeConfidenceLevel.High),
        new BadgeResult(true, 2, BadgeConfidenceLevel.High), false),
    ("higher count notifies", new BadgeResult(true, 2, BadgeConfidenceLevel.High),
        new BadgeResult(true, 3, BadgeConfidenceLevel.High), true),
    ("no badge never notifies", new BadgeResult(true, 1, BadgeConfidenceLevel.High),
        new BadgeResult(false, 0, BadgeConfidenceLevel.NoBadge), false)
};
foreach (var sample in notificationCases)
{
    var actual = BadgeAttentionPolicy.IsNewUnread(sample.Previous, sample.Current);
    if (actual != sample.Expected) failures.Add(sample.Name);
    Console.WriteLine($"Badge policy: {sample.Name}: {(actual == sample.Expected ? "PASS" : "FAIL")}");
}

var firstUnread = new BadgeResult(true, 1, BadgeConfidenceLevel.High);
var secondUnread = new BadgeResult(true, 2, BadgeConfidenceLevel.High);
var countedUnreadCases = new (string Name, int? Baseline,
    (BadgeResult Observation, bool Toast)[] Steps)[]
{
    ("initial unread after an unread dot stays silent", null,
        [(BadgeResult.Dot, false), (firstUnread, false), (secondUnread, true)]),
    ("only the count after a confirmed clear may notify", 0,
        [(BadgeResult.Dot, false), (firstUnread, true), (firstUnread, false)]),
    ("a dot cannot turn an unchanged count into a new message", 1,
        [(BadgeResult.Dot, false), (firstUnread, false), (secondUnread, true)]),
    ("a dot cannot hide a real increase", 1,
        [(BadgeResult.Dot, false), (secondUnread, true)]),
    ("a decrease updates the baseline silently", 2,
        [(firstUnread, false), (secondUnread, true)])
};
foreach (var sample in countedUnreadCases)
{
    var count = sample.Baseline;
    var passed = true;
    foreach (var (observation, toast) in sample.Steps)
    {
        passed &= BadgeAttentionPolicy.ObserveCountedUnread(ref count, observation) == toast;
    }
    if (!passed) failures.Add(sample.Name);
    Console.WriteLine($"WeChat toast policy: {sample.Name}: {(passed ? "PASS" : "FAIL")}");
}

var discoverySamples = new (string Name, string ProcessName, string Title,
    string WindowClass, bool ExpectedMatch, ClientKind ExpectedKind)[]
{
    ("Chrome title containing WhatsApp is ignored", "chrome",
        "JuChuang - Windows 11 WeChat and WhatsApp manager - Google Chrome",
        "Chrome_WidgetWin_1", false, default),
    ("WhatsApp desktop process is accepted", "WhatsApp.Root", "WhatsApp",
        "Chrome_WidgetWin_1", true, ClientKind.WhatsApp),
    ("WeChat main window is accepted", "Weixin", "微信",
        "Qt51514QWindowIcon", true, ClientKind.WeChat),
    ("WeChat built-in browser is ignored", "Weixin", "微信",
        "Chrome_WidgetWin_0", false, default),
};

foreach (var sample in discoverySamples)
{
    var matched = ClientWindowDiscovery.TryGetKind(
        sample.ProcessName,
        sample.Title,
        sample.WindowClass,
        out var kind);
    var passed = matched == sample.ExpectedMatch
                 && (!matched || kind == sample.ExpectedKind);
    Console.WriteLine(
        $"{sample.Name}: expected=({sample.ExpectedMatch},{sample.ExpectedKind}), " +
        $"actual=({matched},{kind}) => {(passed ? "PASS" : "FAIL")}");
    if (!passed)
    {
        failures.Add(sample.Name);
    }
}

var foregroundPolicySamples = new (string Name, bool Suppressed, IntPtr Foreground,
    IntPtr Manager, IntPtr Hosted, bool Expected)[]
{
    ("Manager foreground promotes overlay", false, (IntPtr)10, (IntPtr)10, (IntPtr)20, true),
    ("Hosted client foreground promotes overlay", false, (IntPtr)20, (IntPtr)10, (IntPtr)20, true),
    ("Chrome foreground never promotes overlay", false, (IntPtr)30, (IntPtr)10, (IntPtr)20, false),
    ("Modal suppression blocks promotion", true, (IntPtr)10, (IntPtr)10, (IntPtr)20, false),
    ("Missing foreground blocks promotion", false, IntPtr.Zero, (IntPtr)10, (IntPtr)20, false),
};

foreach (var sample in foregroundPolicySamples)
{
    var actual = WindowActivityPolicy.ShouldPromoteHostedWindow(
        sample.Suppressed,
        sample.Foreground,
        sample.Manager,
        sample.Hosted);
    var passed = actual == sample.Expected;
    Console.WriteLine($"{sample.Name}: expected={sample.Expected}, actual={actual} => {(passed ? "PASS" : "FAIL")}");
    if (!passed)
    {
        failures.Add(sample.Name);
    }
}

var samples = new (string Name, ClientKind Kind, Bitmap Bitmap, double DpiScale, bool HasAlert, int Number)[]
{
    ("WeChat 1", ClientKind.WeChat, CreateWeChatSample("1", 32), 1.0, true, 1),
    ("WeChat 15", ClientKind.WeChat, CreateWeChatSample("15", 42), 1.0, true, 15),
    ("WeChat 16", ClientKind.WeChat, CreateWeChatSample("16", 42), 1.0, true, 16),
    ("WeChat total 16 vs chat 15 100%", ClientKind.WeChat, CreateWeChatCompetingSample(1.0), 1.0, true, 16),
    ("WeChat total 16 vs chat 15 200%", ClientKind.WeChat, CreateWeChatCompetingSample(2.0), 2.0, true, 16),
    ("WeChat conversation badge only 100%", ClientKind.WeChat,
        CreateWeChatCompetingSample(1.0, navigation: false), 1.0, false, 0),
    ("WeChat conversation badge only 200%", ClientKind.WeChat,
        CreateWeChatCompetingSample(2.0, navigation: false), 2.0, false, 0),
    ("WeChat near conversation badge across rail divider", ClientKind.WeChat,
        CreateWeChatCompetingSample(2.0, navigation: false, splitRail: true, nearConversation: true), 2.0, false, 0),
    ("WeChat near conversation badge on a flat background", ClientKind.WeChat,
        CreateWeChatCompetingSample(1.0, navigation: false, nearConversation: true), 1.0, false, 0),
    ("WeChat total in a tall window, away from list", ClientKind.WeChat,
        CreateWeChatCompetingSample(1.0, splitRail: true, windowHeight: 1900), 1.0, true, 16),
    ("WeChat 31", ClientKind.WeChat, CreateWeChatSample("31", 42), 1.0, true, 31),
    ("WeChat none", ClientKind.WeChat, CreateWeChatNavigation(1130, 762, 1.0), 1.0, false, 0),
    ("WhatsApp chats 5", ClientKind.WhatsApp, CreateWhatsAppChatSample("5"), 1.0, true, 5),
    ("WhatsApp calls only", ClientKind.WhatsApp, CreateWhatsAppDistractor(), 1.0, false, 0),
    ("WhatsApp tall chats + calls", ClientKind.WhatsApp, CreateWhatsAppTallSample(), 1.0, true, 1),
    ("WhatsApp tall calls only", ClientKind.WhatsApp, CreateWhatsAppTallDistractor(), 1.0, false, 0),
    ("WhatsApp 150% DPI", ClientKind.WhatsApp, CreateWhatsAppScaledSample(1.5), 1.5, true, 1),
};

foreach (var sample in samples)
{
    using (sample.Bitmap)
    {
        var result = BadgeDetector.DetectBitmap(sample.Bitmap, sample.Kind, sample.DpiScale);
        var expectedConfidence = sample.HasAlert ? BadgeConfidenceLevel.High : BadgeConfidenceLevel.NoBadge;
        var passed = result == new BadgeResult(sample.HasAlert, sample.Number, expectedConfidence);
        Console.WriteLine(
            $"{sample.Name}: expected=({sample.HasAlert},{sample.Number}), " +
            $"actual={result} => {(passed ? "PASS" : "FAIL")}");
        if (!passed)
        {
            failures.Add(sample.Name);
            var diagnostic = BadgeDetector.DiagnoseBitmap(sample.Bitmap, sample.Kind, sample.DpiScale);
            Console.WriteLine(diagnostic.Trace);
        }
    }
}

foreach (var color in new[] { Color.Black, Color.White, Color.FromArgb(25, 25, 25) })
{
    using var bitmap = new Bitmap(1130, 762);
    using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(color);
    var unavailable = BadgeDetector.DetectBitmap(bitmap, ClientKind.WeChat) is null
        && BadgeDetector.DetectBitmap(bitmap, ClientKind.WhatsApp) is null;
    Console.WriteLine($"Unrendered navigation {color}: {(unavailable ? "PASS" : "FAIL")}");
    if (!unavailable) failures.Add($"unrendered navigation {color}");
}

using (var touchingBadges = CreateWeChatCompetingSample(1.0, splitRail: true, nearConversation: true))
{
    var recognized = BadgeDetector.DetectBitmap(touchingBadges, ClientKind.WeChat);
    var passed = recognized == BadgeResult.Dot;
    Console.WriteLine($"Connected badges cannot create a numeric count: {(passed ? "PASS" : "FAIL")}");
    if (!passed) failures.Add("connected badges cannot create a numeric count");
}

using (var benchmark = CreateWeChatSample("15", 42))
{
    var stopwatch = Stopwatch.StartNew();
    for (var index = 0; index < 50; index++)
    {
        _ = BadgeDetector.DetectBitmap(benchmark, ClientKind.WeChat);
    }
    stopwatch.Stop();
    Console.WriteLine($"50 次限定区域识别耗时 {stopwatch.ElapsedMilliseconds} ms");
}

return failures.Count == 0 ? 0 : 1;

static Bitmap CreateBlank(int width, int height)
{
    var bitmap = new Bitmap(width, height);
    using var graphics = Graphics.FromImage(bitmap);
    graphics.Clear(Color.FromArgb(247, 247, 247));
    return bitmap;
}

static Bitmap CreateWeChatSample(string text, int badgeWidth)
{
    var bitmap = CreateBlank(1130, 762);
    using var graphics = Graphics.FromImage(bitmap);
    DrawBadge(graphics, new Rectangle(75, 197, badgeWidth, 32), Color.FromArgb(250, 81, 81), text);
    return bitmap;
}

// Synthetic version of the reported case: the navigation total remains 16
// while a nearby chat's badge displays 15. The navigation total must win.
static Bitmap CreateWeChatCompetingSample(double scale, bool navigation = true,
    bool splitRail = false, int windowHeight = 762, bool nearConversation = false)
{
    var bitmap = CreateWeChatNavigation((int)(1400 * scale), (int)(windowHeight * scale), scale, splitRail);
    using var graphics = Graphics.FromImage(bitmap);
    if (navigation)
    {
        DrawBadge(graphics,
            new Rectangle((int)((splitRail ? 44 : 75) * scale), (int)(197 * scale),
                (int)(42 * scale), (int)(32 * scale)),
            Color.FromArgb(250, 81, 81), "16", (float)(15 * scale));
    }
    DrawBadge(graphics,
        new Rectangle((int)((nearConversation ? 87 : 139) * scale), (int)(197 * scale),
            (int)(54 * scale), (int)(36 * scale)),
        Color.FromArgb(250, 81, 81), "15", (float)(16 * scale));
    return bitmap;
}

static Bitmap CreateWeChatNavigation(int width, int height, double scale, bool splitRail = false)
{
    var bitmap = CreateBlank(width, height);
    using var graphics = Graphics.FromImage(bitmap);
    if (splitRail)
    {
        using var rail = new SolidBrush(Color.FromArgb(223, 223, 223));
        graphics.FillRectangle(rail, 0, 0, (int)(62 * scale), height);
    }
    DrawChatButton(graphics, (int)(20 * scale), (int)(142 * scale), scale);
    return bitmap;
}

static Bitmap CreateWhatsAppDistractor()
{
    var bitmap = CreateBlank(1170, 749);
    using var graphics = Graphics.FromImage(bitmap);
    // 聊天入口本身没有角标；下方通话入口即使有数字，也不应计为消息未读。
    DrawChatButton(graphics, 40, 110);
    DrawBadge(graphics, new Rectangle(72, 176, 40, 40), Color.FromArgb(0, 168, 107), "1", 18);
    return bitmap;
}

static Bitmap CreateWhatsAppChatSample(string text)
{
    var bitmap = CreateBlank(1170, 749);
    using var graphics = Graphics.FromImage(bitmap);
    DrawChatButton(graphics, 40, 110);
    DrawBadge(graphics, new Rectangle(72, 110, 40, 40), Color.FromArgb(0, 168, 107), text, 18);
    return bitmap;
}

static Bitmap CreateWhatsAppTallSample()
{
    var bitmap = CreateBlank(1800, 1500);
    using var graphics = Graphics.FromImage(bitmap);
    DrawChatButton(graphics, 40, 110);
    DrawBadge(graphics, new Rectangle(72, 110, 40, 40), Color.FromArgb(0, 168, 107), "1", 18);
    DrawBadge(graphics, new Rectangle(72, 176, 40, 40), Color.FromArgb(0, 168, 107), "1", 18);
    return bitmap;
}

static Bitmap CreateWhatsAppTallDistractor()
{
    var bitmap = CreateBlank(1800, 1500);
    using var graphics = Graphics.FromImage(bitmap);
    DrawChatButton(graphics, 40, 110);
    DrawBadge(graphics, new Rectangle(72, 176, 40, 40), Color.FromArgb(0, 168, 107), "1", 18);
    return bitmap;
}

static Bitmap CreateWhatsAppScaledSample(double scale)
{
    var bitmap = CreateBlank(2400, 1500);
    using var graphics = Graphics.FromImage(bitmap);
    DrawChatButton(graphics, (int)Math.Round(40 * scale), (int)Math.Round(110 * scale), scale);
    DrawBadge(
        graphics,
        new Rectangle(
            (int)Math.Round(72 * scale),
            (int)Math.Round(110 * scale),
            (int)Math.Round(40 * scale),
            (int)Math.Round(40 * scale)),
        Color.FromArgb(0, 168, 107),
        "1",
        (float)(18 * scale));
    DrawBadge(
        graphics,
        new Rectangle(
            (int)Math.Round(72 * scale),
            (int)Math.Round(176 * scale),
            (int)Math.Round(40 * scale),
            (int)Math.Round(40 * scale)),
        Color.FromArgb(0, 168, 107),
        "1",
        (float)(18 * scale));
    return bitmap;
}

static void DrawChatButton(Graphics graphics, int x, int y, double scale = 1.0)
{
    graphics.SmoothingMode = SmoothingMode.AntiAlias;
    using var background = new SolidBrush(Color.FromArgb(25, 25, 25));
    using var path = new GraphicsPath();
    var s = (float)scale;
    path.AddArc(x, y + 7 * s, 18 * s, 18 * s, 180, 90);
    path.AddArc(x + 22 * s, y + 7 * s, 18 * s, 18 * s, 270, 90);
    path.AddArc(x + 22 * s, y + 23 * s, 18 * s, 18 * s, 0, 90);
    path.AddArc(x, y + 23 * s, 18 * s, 18 * s, 90, 90);
    path.CloseFigure();
    graphics.FillPath(background, path);
    using var foreground = new Pen(Color.White, 3 * s);
    graphics.DrawLine(foreground, x + 10 * s, y + 19 * s, x + 29 * s, y + 19 * s);
    graphics.DrawLine(foreground, x + 10 * s, y + 27 * s, x + 24 * s, y + 27 * s);
}

static void DrawBadge(Graphics graphics, Rectangle bounds, Color color, string text, float fontSize = 15)
{
    graphics.SmoothingMode = SmoothingMode.AntiAlias;
    graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    using var path = new GraphicsPath();
    var diameter = bounds.Height;
    path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 90, 180);
    path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 180);
    path.CloseFigure();
    using var background = new SolidBrush(color);
    graphics.FillPath(background, path);
    using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
    using var foreground = new SolidBrush(Color.White);
    using var format = new StringFormat
    {
        Alignment = StringAlignment.Center,
        LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoClip,
    };
    graphics.DrawString(text, font, foreground, bounds, format);
}
