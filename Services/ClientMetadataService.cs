using System.Diagnostics;
using System.IO;
using JuChuang.Models;

namespace JuChuang.Services;

public sealed record WeChatAccountIdentity(
    string Key,
    string AccountId,
    string DisplayName,
    DateTime LastLoginUtc);

public static class ClientMetadataService
{
    // WeChat writes key_info.dat within seconds of launch; keep time-pairing strictly
    // bounded to 2 minutes with a 20-second separation margin (T5 / R3).
    private static readonly TimeSpan MaxTimeMatchWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MinSeparationMargin = TimeSpan.FromSeconds(20);

    public static IReadOnlyDictionary<int, WeChatAccountIdentity> ResolveWeChatAccounts(
        IEnumerable<WindowCandidate> candidates)
    {
        // Only pair candidates that carry a verified ProcessStartUtcTicks; never fall back
        // to bare PID lookup that could match a reused PID (R3).
        var processStarts = candidates
            .Where(candidate => candidate.Kind == ClientKind.WeChat && candidate.ProcessStartUtcTicks.HasValue)
            .GroupBy(candidate => candidate.ProcessId)
            .Select(group => (
                ProcessId: group.Key,
                StartUtc: new DateTime(group.First().ProcessStartUtcTicks!.Value, DateTimeKind.Utc)))
            .OrderBy(item => item.StartUtc)
            .ToArray();

        if (processStarts.Length == 0)
        {
            return new Dictionary<int, WeChatAccountIdentity>();
        }

        var accounts = FindLoginAccounts();
        var resolved = new Dictionary<int, WeChatAccountIdentity>();

        // First pass: find each process's unique unambiguous closest account within window.
        var provisional = new List<(int ProcessId, WeChatAccountIdentity Account)>();
        foreach (var process in processStarts)
        {
            var ranked = accounts
                .Select(account => new
                {
                    Account = account,
                    Difference = (account.LastLoginUtc - process.StartUtc).Duration()
                })
                .Where(item => item.Difference <= MaxTimeMatchWindow)
                .OrderBy(item => item.Difference)
                .ThenBy(item => item.Account.LastLoginUtc)
                .ThenBy(item => item.Account.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (ranked.Count == 0) continue;
            if (ranked.Count >= 2 && (ranked[1].Difference - ranked[0].Difference) < MinSeparationMargin)
            {
                // Ambiguous among accounts for this process: leave unresolved.
                continue;
            }
            provisional.Add((process.ProcessId, ranked[0].Account));
        }

        // Cross-process contention guard (R3): if two processes both point to the same
        // account within the window, assign it to neither so neither gets a swapped hint.
        var contendedKeys = provisional
            .GroupBy(item => item.Account.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (pid, account) in provisional)
        {
            if (!contendedKeys.Contains(account.Key))
            {
                resolved[pid] = account;
            }
        }

        return resolved;
    }

    public static IReadOnlyList<WeChatAccountIdentity> RankWeChatAccountsForProcess(
        int processId,
        long? processStartUtcTicks = null)
    {
        var accounts = FindLoginAccounts();
        if (!processStartUtcTicks.HasValue)
        {
            // Without verified process start ticks, do not rank by bare PID lookup (R3).
            return accounts;
        }
        var startUtc = new DateTime(processStartUtcTicks.Value, DateTimeKind.Utc);
        return accounts
            .OrderBy(account => (account.LastLoginUtc - startUtc).Duration())
            .ThenBy(account => account.LastLoginUtc)
            .ThenBy(account => account.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static readonly object AccountCacheLock = new();
    private static IReadOnlyList<WeChatAccountIdentity> _cachedAccounts = [];
    private static DateTime _cachedAccountsUtc;

    public static IReadOnlyList<WeChatAccountIdentity> FindLoginAccounts()
    {
        lock (AccountCacheLock)
        {
            if (DateTime.UtcNow - _cachedAccountsUtc < TimeSpan.FromSeconds(15))
            {
                return _cachedAccounts;
            }

            _cachedAccounts = EnumerateLoginAccounts();
            _cachedAccountsUtc = DateTime.UtcNow;
            return _cachedAccounts;
        }
    }

    public static void InvalidateLoginAccountCache()
    {
        lock (AccountCacheLock)
        {
            _cachedAccounts = [];
            _cachedAccountsUtc = DateTime.MinValue;
        }
    }

    private static IReadOnlyList<WeChatAccountIdentity> EnumerateLoginAccounts()
    {
        var accounts = new List<WeChatAccountIdentity>();
        var loginRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Tencent",
            "xwechat",
            "login");

        if (!Directory.Exists(loginRoot))
        {
            return accounts;
        }

        IEnumerable<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(loginRoot).ToArray();
        }
        catch
        {
            return accounts;
        }

        foreach (var directory in directories)
        {
            WeChatAccountIdentity? identity = null;
            try
            {
                var directoryName = Path.GetFileName(directory).Trim();
                var keyInfoPath = Path.Combine(directory, "key_info.dat");
                if (directoryName.Length is < 2 or > 64 || !File.Exists(keyInfoPath))
                {
                    continue;
                }

                identity = new WeChatAccountIdentity(
                    $"wechat-login:{directoryName.ToLowerInvariant()}",
                    directoryName,
                    directoryName,
                    File.GetLastWriteTimeUtc(keyInfoPath));
            }
            catch
            {
                // An account directory can disappear while WeChat logs in or out.
            }

            if (identity is not null)
            {
                accounts.Add(identity);
            }
        }

        return accounts
            .OrderBy(account => account.LastLoginUtc)
            .ThenBy(account => account.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static (int ProcessId, DateTime StartUtc)? TryGetProcessStart(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return (processId, process.StartTime.ToUniversalTime());
        }
        catch
        {
            return null;
        }
    }
}
