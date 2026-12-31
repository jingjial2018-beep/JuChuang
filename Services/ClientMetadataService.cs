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
    private static readonly TimeSpan MaxTimeMatchWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinSeparationMargin = TimeSpan.FromMinutes(2);

    public static IReadOnlyDictionary<int, WeChatAccountIdentity> ResolveWeChatAccounts(
        IEnumerable<WindowCandidate> candidates)
    {
        var processStarts = candidates
            .Where(candidate => candidate.Kind == ClientKind.WeChat)
            .GroupBy(candidate => candidate.ProcessId)
            .Select(group =>
            {
                var ticks = group.Select(c => c.ProcessStartUtcTicks).FirstOrDefault(t => t.HasValue);
                if (ticks.HasValue)
                {
                    return ((int ProcessId, DateTime StartUtc)?)(group.Key, new DateTime(ticks.Value, DateTimeKind.Utc));
                }
                return TryGetProcessStart(group.Key);
            })
            .Where(item => item is not null)
            .Select(item => item!.Value)
            .OrderBy(item => item.StartUtc)
            .ToArray();

        if (processStarts.Length == 0)
        {
            return new Dictionary<int, WeChatAccountIdentity>();
        }

        var accounts = FindLoginAccounts().ToList();
        var resolved = new Dictionary<int, WeChatAccountIdentity>();

        // Time proximity is weak evidence only (T5): enforce a strict time window and
        // unambiguous separation margin so stale login folders or near-simultaneous
        // launches are never force-paired or swapped. Authoritative identity comes
        // from Restart Manager ownership + SQLCipher key verification.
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

            if (ranked.Count == 0)
            {
                continue;
            }

            if (ranked.Count >= 2 && (ranked[1].Difference - ranked[0].Difference) < MinSeparationMargin)
            {
                // Ambiguous within separation margin: leave unresolved rather than risking swap.
                continue;
            }

            resolved[process.ProcessId] = ranked[0].Account;
            accounts.Remove(ranked[0].Account);
        }

        return resolved;
    }

    public static IReadOnlyList<WeChatAccountIdentity> RankWeChatAccountsForProcess(
        int processId,
        long? processStartUtcTicks = null)
    {
        var processStart = processStartUtcTicks.HasValue
            ? (processId, new DateTime(processStartUtcTicks.Value, DateTimeKind.Utc))
            : TryGetProcessStart(processId);
        var accounts = FindLoginAccounts();
        if (processStart is null)
        {
            return accounts;
        }

        return accounts
            .OrderBy(account => (account.LastLoginUtc - processStart.Value.StartUtc).Duration())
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
