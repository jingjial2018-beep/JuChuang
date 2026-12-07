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
    Console.WriteLine($"result=({result.HasAlert},{result.Number},{result.Confidence})");
    Console.WriteLine(diagnostic.Trace);
    return result.HasAlert && result.Number > 0 ? 0 : 1;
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
    ("WeChat 31", ClientKind.WeChat, CreateWeChatSample("31", 42), 1.0, true, 31),
    ("WeChat none", ClientKind.WeChat, CreateBlank(1130, 762), 1.0, false, 0),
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
        var passed = result.HasAlert == sample.HasAlert
                     && (!sample.HasAlert || result.Number == sample.Number)
                     && (!sample.HasAlert || result.Confidence == BadgeConfidenceLevel.High);
        Console.WriteLine(
            $"{sample.Name}: expected=({sample.HasAlert},{sample.Number}), " +
            $"actual=({result.HasAlert},{result.Number},{result.Confidence}) => {(passed ? "PASS" : "FAIL")}");
        if (!passed)
        {
            failures.Add(sample.Name);
            var diagnostic = BadgeDetector.DiagnoseBitmap(sample.Bitmap, sample.Kind);
            Console.WriteLine(diagnostic.Trace);
        }
    }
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
static Bitmap CreateWeChatCompetingSample(double scale)
{
    var bitmap = CreateBlank((int)(1400 * scale), (int)(762 * scale));
    using var graphics = Graphics.FromImage(bitmap);
    DrawBadge(graphics,
        new Rectangle((int)(75 * scale), (int)(197 * scale),
            (int)(42 * scale), (int)(32 * scale)),
        Color.FromArgb(250, 81, 81), "16", (float)(15 * scale));
    DrawBadge(graphics,
        new Rectangle((int)(139 * scale), (int)(197 * scale),
            (int)(54 * scale), (int)(36 * scale)),
        Color.FromArgb(250, 81, 81), "15", (float)(16 * scale));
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
