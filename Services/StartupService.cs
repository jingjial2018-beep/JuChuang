using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace JuChuang.Services;

/// <summary>
/// Manages the "launch at Windows startup" preference through the current user's
/// Run registry key, keeping the registered executable path synced across moves/upgrades
/// and respecting Windows 11 Task Manager StartupApproved state.
/// </summary>
public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "JNest";
    private const string LegacyValueName = "JuChuang";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            if (key is null) return false;

            if (IsRegisteredEntryActive(key, ValueName)) return true;
            if (IsRegisteredEntryActive(key, LegacyValueName)) return true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// If auto-start is currently enabled (including a stale path from an earlier folder
    /// or legacy JuChuang entry), re-points the Run entry to the running JNest.exe path.
    /// </summary>
    public static void RefreshIfEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            if (key is null) return;

            var hasCurrent = key.GetValue(ValueName) is string;
            var hasLegacy = key.GetValue(LegacyValueName) is string;
            if (!hasCurrent && !hasLegacy) return;

            // Respect explicit Task Manager disable state rather than overriding it silently.
            if (hasCurrent && IsDisabledInStartupApproved(ValueName)) return;
            if (!hasCurrent && hasLegacy && IsDisabledInStartupApproved(LegacyValueName)) return;

            var currentExe = GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(currentExe)) return;

            var registered = key.GetValue(ValueName) as string;
            var expected = $"\"{currentExe}\"";
            if (!string.Equals(registered, expected, StringComparison.OrdinalIgnoreCase) || hasLegacy)
            {
                SetEnabled(true);
            }
        }
        catch
        {
            // Ignore restricted registry environments.
        }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (key is null) return;

            if (enabled)
            {
                var executablePath = GetCurrentExecutablePath();
                if (!string.IsNullOrWhiteSpace(executablePath))
                {
                    key.SetValue(ValueName, $"\"{executablePath}\"");
                    key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
                    ClearStartupApprovedDisableFlag();
                }
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Registry writes can fail under a restricted account; ignore.
        }
    }

    private static bool IsRegisteredEntryActive(RegistryKey runKey, string name)
    {
        if (runKey.GetValue(name) is not string raw || string.IsNullOrWhiteSpace(raw))
            return false;
        if (IsDisabledInStartupApproved(name))
            return false;

        var exePath = ExtractExecutablePath(raw);
        return !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath);
    }

    private static bool IsDisabledInStartupApproved(string name)
    {
        try
        {
            using var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath);
            if (approved?.GetValue(name) is byte[] bytes && bytes.Length > 0)
            {
                // Windows marks Task Manager disabled startup entries with an odd first byte (e.g. 0x03).
                return (bytes[0] & 1) == 1;
            }
        }
        catch
        {
            // Ignore if key is unavailable.
        }
        return false;
    }

    private static void ClearStartupApprovedDisableFlag()
    {
        try
        {
            using var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true);
            approved?.DeleteValue(ValueName, throwOnMissingValue: false);
            approved?.DeleteValue(LegacyValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore if StartupApproved key is absent or read-only.
        }
    }

    private static string GetCurrentExecutablePath() =>
        Environment.ProcessPath
        ?? Process.GetCurrentProcess().MainModule?.FileName
        ?? string.Empty;

    private static string ExtractExecutablePath(string commandLine)
    {
        var trimmed = commandLine.Trim();
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            return endQuote > 1 ? trimmed[1..endQuote] : trimmed.Trim('"');
        }
        var space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }
}
