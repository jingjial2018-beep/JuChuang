using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace JuChuang.Services;

public sealed record WeChatLocalProfile(
    string AccountId,
    string Nickname,
    string? AvatarPath);

public enum WeChatProfileFailureStage
{
    None = 0,
    AccountDirectoryNotFound,
    ContactDatabaseUnreadable,
    KeyExtractionFailed,
    AmbiguousAccountKey,
    DatabaseOpenFailed,
    ContactTableMissing,
    SelfRowMissing,
    AvatarCacheMissing,
    WalMergeInconsistent,
}

public sealed record WeChatProfileReadResult(
    WeChatLocalProfile? Profile,
    WeChatProfileFailureStage Stage,
    string? Detail);

/// <summary>
/// Reads only the current account's row from WeChat 4.x contact.db. It never opens
/// message/session databases and never persists a database key. A short-lived
/// decrypted contact database copy is removed on a best-effort basis after the
/// read, on normal exit, and during later startup cleanup.
/// </summary>
public static partial class WeChatProfileService
{
    private const int PageSize = 4096;
    private const int ReserveSize = 80;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private const uint PageGuard = 0x100;
    private const long MaximumRegionSize = 0x10000000;
    private const int ScanChunkSize = 4 * 1024 * 1024;
    private const int SqliteOpenReadOnly = 0x00000001;
    private const int SqliteOpenUri = 0x00000040;
    private const int SqliteRow = 100;
    private const int SqliteDone = 101;

    private static readonly byte[] ConfigCipherName = "com.Tencent.WCDB.Config.Cipher"u8.ToArray();
    private static readonly byte[] ConfigXorMask = Convert.FromHexString(
        "D2C7442458020000004889442450488B" +
        "450048844C2448488944254048584C24");

    private static readonly TimeSpan AvatarCacheMaxAge = TimeSpan.FromDays(30);

    public static WeChatProfileReadResult TryReadMatchingProfileDetailed(
        int processId,
        IEnumerable<string> accountIds)
    {
        var context = new ProfileReadContext();
        try
        {
            var candidates = new List<AccountDatabaseCandidate>();
            var locatedAccountCount = 0;
            foreach (var accountId in accountIds
                         .Where(value => !string.IsNullOrWhiteSpace(value))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var location = FindAccountLocation(accountId);
                if (location is null)
                {
                    continue;
                }

                locatedAccountCount++;
                var firstPage = ReadFirstPage(location.Value.ContactDatabase);
                if (firstPage is null)
                {
                    continue;
                }

                candidates.Add(new AccountDatabaseCandidate(
                    accountId,
                    location.Value.AccountDirectory,
                    location.Value.ContactDatabase,
                    firstPage));
            }

            if (candidates.Count == 0)
            {
                context.Fail(
                    locatedAccountCount == 0
                        ? WeChatProfileFailureStage.AccountDirectoryNotFound
                        : WeChatProfileFailureStage.ContactDatabaseUnreadable,
                    locatedAccountCount == 0
                        ? "no matching local account directory was found"
                        : "matching account directories exist, but contact.db could not be read");
                return context.ToResult(null);
            }

            var keyMatch = ExtractContactKey(
                processId,
                candidates.Select(candidate => candidate.FirstPage).ToArray());
            if (keyMatch is null)
            {
                context.Fail(
                    WeChatProfileFailureStage.KeyExtractionFailed,
                    $"no verified contact.db key found in WeChat process {processId}");
                return context.ToResult(null);
            }

            if (keyMatch.Value.PageIndex < 0)
            {
                CryptographicOperations.ZeroMemory(keyMatch.Value.Key);
                context.Fail(WeChatProfileFailureStage.AmbiguousAccountKey,
                    "multiple account databases matched this process; refusing uncertain identity binding");
                return context.ToResult(null);
            }

            var selected = candidates[keyMatch.Value.PageIndex];
            var profile = WithKnownContactKey(
                processId,
                selected.ContactDatabase,
                keyMatch.Value.Key,
                context,
                databasePath => ReadCurrentAccount(
                    processId,
                    databasePath,
                    selected.AccountId,
                    selected.AccountDirectory,
                    context));
            return context.ToResult(profile);
        }
        catch (Exception exception)
        {
            context.Fail(WeChatProfileFailureStage.DatabaseOpenFailed, exception.Message);
            return context.ToResult(null);
        }
    }

    private static T? WithDecryptedContactDatabase<T>(
        int processId,
        string contactDatabase,
        ProfileReadContext context,
        Func<string, T?> action)
        where T : class
    {
        var firstPage = ReadFirstPage(contactDatabase);
        if (firstPage is null)
        {
            context.Fail(
                WeChatProfileFailureStage.ContactDatabaseUnreadable,
                $"cannot read the first page of '{contactDatabase}' (locked or truncated)");
            return null;
        }

        var keyMatch = ExtractContactKey(processId, [firstPage]);
        if (keyMatch is null)
        {
            context.Fail(
                WeChatProfileFailureStage.KeyExtractionFailed,
                $"no verified key found in WeChat process {processId}; the memory layout offsets " +
                "are bound to a specific WeChat 4.x build and may need an update after a WeChat upgrade");
            return null;
        }

        if (keyMatch.Value.PageIndex < 0)
        {
            CryptographicOperations.ZeroMemory(keyMatch.Value.Key);
            context.Fail(WeChatProfileFailureStage.AmbiguousAccountKey,
                "multiple verified keys for profile database; identity cannot be trusted");
            return null;
        }

        return WithKnownContactKey(processId, contactDatabase, keyMatch.Value.Key, context, action);
    }

    private static T? WithKnownContactKey<T>(
        int processId,
        string contactDatabase,
        byte[] key,
        ProfileReadContext context,
        Func<string, T?> action)
        where T : class
    {
        string? decryptedPath = null;
        try
        {
            var scratchDirectory = EnsureScratchDirectory();
            CleanupTemporaryArtifacts(ReadTimeCleanupMinimumAge);
            decryptedPath = Path.Combine(scratchDirectory, BuildScratchFileName(processId));
            DecryptDatabase(contactDatabase, decryptedPath, key);

            // WCDB keeps contact.db in WAL mode: rows written after the last checkpoint
            // (typically freshly logged-in accounts) only exist inside contact.db-wal.
            // Decrypt those frames and merge them into the decrypted copy so SQLite sees them.
            var walPath = contactDatabase + "-wal";
            var walResult = File.Exists(walPath)
                ? MergeDecryptedWal(walPath, decryptedPath, key)
                : default;
            context.WalFramesApplied = walResult.AppliedFrames;

            if (walResult.Failed && walResult.OutputModified)
            {
                DiagnosticLogService.WriteDebugEvent("wechat-profile-wal-partial-fallback", processId);
                context.WalMergeFallback = true;
                context.WalFramesApplied = 0;
                DeleteTemporaryDatabase(decryptedPath);
                DecryptDatabase(contactDatabase, decryptedPath, key);
                return action(decryptedPath);
            }

            try
            {
                var result = action(decryptedPath);
                if (result is null && walResult.OutputModified)
                {
                    DiagnosticLogService.WriteDebugEvent("wechat-profile-wal-null-fallback", processId);
                    context.ResetFailureForFallback();
                    context.WalMergeFallback = true;
                    DeleteTemporaryDatabase(decryptedPath);
                    DecryptDatabase(contactDatabase, decryptedPath, key);
                    return action(decryptedPath);
                }
                return result;
            }
            catch (Exception) when (walResult.OutputModified)
            {
                // The merged WAL image may be inconsistent (partial frame / torn write).
                // Fall back to the main database alone instead of failing outright.
                DiagnosticLogService.WriteDebugEvent("wechat-profile-wal-fallback", processId);
                context.ResetFailureForFallback();
                context.WalMergeFallback = true;
                DeleteTemporaryDatabase(decryptedPath);
                DecryptDatabase(contactDatabase, decryptedPath, key);
                return action(decryptedPath);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (decryptedPath is not null)
            {
                DeleteTemporaryDatabase(decryptedPath);
            }
        }
    }

    // 解密副本只存在于读取资料的几秒钟内。目录放在 JNest 自己的数据目录下并限制为仅当前用户
    // 和 SYSTEM 可访问，不再使用共享的 %TEMP%。旧版本遗留在 %TEMP%\duokaiqi-profile 的
    // 残留文件也由下面的清理一并处理。
    private static readonly TimeSpan ReadTimeCleanupMinimumAge = TimeSpan.FromMinutes(10);

    // 仅供测试使用：把临时目录指到测试专用位置，避免触碰真实用户数据。
    internal static string? ScratchDirectoryOverride { get; set; }
    internal static string? LegacyScratchDirectoryOverride { get; set; }

    private static string ScratchDirectory => ScratchDirectoryOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JuChuang",
        "tmp",
        "profile");

    private static string LegacyScratchDirectory => LegacyScratchDirectoryOverride
        ?? Path.Combine(Path.GetTempPath(), "duokaiqi-profile");

    private static string EnsureScratchDirectory()
    {
        var directory = ScratchDirectory;
        // Never write a plaintext database into a directory whose ACL could not be
        // verified. Existing directories may have been created by an older version.
        var parent = Path.GetDirectoryName(directory)
            ?? throw new UnauthorizedAccessException("Profile scratch directory parent is unavailable.");
        Directory.CreateDirectory(parent);
        if ((new DirectoryInfo(parent).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Profile scratch directory parent is a reparse point.");
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Current user SID is unavailable.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            user, FileSystemRights.FullControl, inherit,
            PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit,
            PropagationFlags.None, AccessControlType.Allow));

        var info = new DirectoryInfo(directory);
        if (!info.Exists)
        {
            info.Create(security);
        }
        else
        {
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Profile scratch directory is a reparse point.");
            info.SetAccessControl(security);
        }

        info.Refresh();
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Profile scratch directory is a reparse point.");

        // Do not assume a successful SetAccessControl call implies the effective
        // directory ACL is private: read it back before creating plaintext files.
        VerifyScratchDirectoryPermissions(info, user);
        return directory;
    }

    internal static string EnsureScratchDirectoryForTest() => EnsureScratchDirectory();

    private static void VerifyScratchDirectoryPermissions(DirectoryInfo info, SecurityIdentifier currentUser)
    {
        var security = info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        // Elevated Windows processes can create a directory owned by the
        // BUILTIN Administrators group. Ownership does not grant an extra DACL
        // access rule: access still must be explicitly user/SYSTEM-only below.
        if (owner is null || (!owner.Equals(currentUser)
            && !owner.Equals(localSystem) && !owner.Equals(administrators)))
            throw new UnauthorizedAccessException("Profile scratch directory has an unexpected owner.");
        if (!security.AreAccessRulesProtected)
            throw new UnauthorizedAccessException("Profile scratch directory inherits access rules.");

        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>().ToArray();
        if (rules.Length == 0 ||
            rules.Any(rule => rule.AccessControlType != AccessControlType.Allow
                || rule.IdentityReference is not SecurityIdentifier sid
                || (!sid.Equals(currentUser) && !sid.Equals(localSystem))) ||
            !rules.Any(rule => rule.IdentityReference.Equals(currentUser)
                && (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl))
            throw new UnauthorizedAccessException("Profile scratch directory grants access beyond the current user and SYSTEM.");
    }

    /// <summary>
    /// 清理不再由有效 JNest 进程持有的解密副本。新文件名记录创建者 JNest PID；
    /// 仍运行的创建者保留副本，防止多个 JNest 实例互相删除正在读取的数据库。
    /// 旧版本没有创建者标记的文件继续按年龄保守清理。
    /// </summary>
    internal static int CleanupTemporaryArtifacts(TimeSpan minimumAge)
    {
        var removed = 0;
        var cutoff = DateTime.UtcNow - minimumAge;
        foreach (var directory in new[] { ScratchDirectory, LegacyScratchDirectory })
        {
            if (!Directory.Exists(directory)) continue;
            try
            {
                if ((new DirectoryInfo(directory).Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
            }
            catch { continue; }
            string[] files;
            try { files = Directory.EnumerateFiles(directory, "contact-*").ToArray(); }
            catch { continue; }

            foreach (var file in files)
            {
                try
                {
                    var fileName = Path.GetFileName(file);
                    if (!ScratchCleanupPattern.IsMatch(fileName)
                        || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    var lastWritten = File.GetLastWriteTimeUtc(file);
                    var match = OwnerPattern.Match(fileName);
                    if (match.Success
                        && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ownerPid)
                        && long.TryParse(match.Groups[2].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var ownerStartTicks))
                    {
                        // 创建者仍是同一个进程实例（PID 与启动时间都吻合）时不清理。
                        // 不依赖进程显示名称，也不会把被系统复用的 PID 当成仍存活的创建者。
                        if (IsLiveScratchOwner(ownerPid, ownerStartTicks)) continue;
                        // 容许刚写完的文件完成打开/关闭过程；避免与并发退出争用。
                        if (lastWritten > DateTime.UtcNow - OrphanGracePeriod) continue;
                    }
                    else if (lastWritten > cutoff)
                    {
                        continue;
                    }

                    File.Delete(file);
                    removed++;
                }
                catch
                {
                    // 文件仍被其他进程占用或权限不足，留给下一次清理。
                }
            }
        }
        CleanupStaleAvatarCache(cutoff);
        return removed;
    }

    private static void CleanupStaleAvatarCache(DateTime tmpCutoff)
    {
        var cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "JuChuang",
            "avatar-db-cache");
        if (!Directory.Exists(cacheRoot)) return;
        try
        {
            if ((new DirectoryInfo(cacheRoot).Attributes & FileAttributes.ReparsePoint) != 0)
                return;
        }
        catch { return; }

        var avatarCutoff = DateTime.UtcNow - AvatarCacheMaxAge;
        string[] files;
        try { files = Directory.EnumerateFiles(cacheRoot).ToArray(); }
        catch { return; }

        foreach (var file in files)
        {
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    continue;
                var fileName = Path.GetFileName(file);
                var lastWritten = File.GetLastWriteTimeUtc(file);
                if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    if (lastWritten <= tmpCutoff)
                        File.Delete(file);
                }
                else if (fileName.StartsWith("avatar-", StringComparison.OrdinalIgnoreCase))
                {
                    if (lastWritten <= avatarCutoff)
                        File.Delete(file);
                }
            }
            catch
            {
                // Best-effort cleanup of stale avatar cache files.
            }
        }
    }

    internal static void CleanupCurrentProcessArtifacts()
    {
        if (!Directory.Exists(ScratchDirectory)) return;
        try
        {
            if ((new DirectoryInfo(ScratchDirectory).Attributes & FileAttributes.ReparsePoint) != 0)
                return;
        }
        catch { return; }
        string[] files;
        try { files = Directory.EnumerateFiles(ScratchDirectory, "contact-*").ToArray(); }
        catch { return; }

        foreach (var file in files)
        {
            var match = OwnerPattern.Match(Path.GetFileName(file));
            if (!match.Success
                || !int.TryParse(match.Groups[1].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var ownerPid)
                || !long.TryParse(match.Groups[2].Value, NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var ownerStartTicks)
                || ownerPid != Environment.ProcessId
                || ownerStartTicks != OwnerStartTicks.Value) continue;
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                    File.Delete(file);
            }
            catch { /* Startup cleanup will retry after an abnormal shutdown. */ }
        }
    }

    private static readonly TimeSpan OrphanGracePeriod = TimeSpan.FromSeconds(5);

    // Only files with known JNest naming schemes are eligible for cleanup,
    // never arbitrary contact-* files in a shared legacy %TEMP% directory.
    private static readonly Regex ScratchCleanupPattern = new(
        @"^contact-\d+-(?:owner\d+-[0-9a-fA-F]+-)?[0-9a-fA-F]{32}\.db(?:-wal|-shm)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    internal static bool IsScratchCleanupCandidate(string fileName)
        => ScratchCleanupPattern.IsMatch(Path.GetFileName(fileName));

    // 文件名：contact-{微信PID}-owner{创建者PID}-{创建者启动时间ticks(十六进制)}-{GUID}.db
    private static readonly Regex OwnerPattern = new(
        @"^contact-\d+-owner(\d+)-([0-9a-f]+)-[0-9a-fA-F]{32}\.db(?:-wal|-shm)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Lazy<long> OwnerStartTicks = new(() =>
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            return current.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return 0L; // 取不到启动时间时记为 0：清理端只能确认 PID 存活，无法区分 PID 复用。
        }
    });

    internal static long CurrentProcessStartTicks => OwnerStartTicks.Value;

    internal static string BuildScratchFileName(int weChatProcessId)
    {
        var start = OwnerStartTicks.Value;
        if (start <= 0)
            throw new UnauthorizedAccessException("Unable to bind plaintext scratch file to a verified process lifetime.");
        return $"contact-{weChatProcessId}-owner{Environment.ProcessId}-{start:x}-{Guid.NewGuid():N}.db";
    }

    /// <summary>
    /// 创建者是否仍是“同一个进程实例”。用 PID + 启动时间核对，而不是进程名：
    /// 用户改名 exe、从不同目录运行都不影响判断，PID 被复用时启动时间也对不上。
    /// </summary>
    private static bool IsLiveScratchOwner(int ownerPid, long recordedStartTicks)
    {
        try
        {
            using var process = Process.GetProcessById(ownerPid);
            if (process.HasExited) return false;
            if (recordedStartTicks == 0) return true;
            return process.StartTime.ToUniversalTime().Ticks == recordedStartTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch
        {
            // 无法确认进程身份时（例如权限不足）宁可保留副本，避免误删活跃读取。
            return true;
        }
    }

    private static void DeleteTemporaryDatabase(string databasePath)
    {
        var remaining = new List<string>();
        foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
        {
            for (var attempt = 0; attempt < 5 && File.Exists(path); attempt++)
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    if (attempt < 4)
                    {
                        Thread.Sleep(50 * (attempt + 1));
                    }
                }
            }
            if (File.Exists(path))
            {
                remaining.Add(path);
            }
        }

        if (remaining.Count > 0)
        {
            DiagnosticLogService.WriteActivityEvent($"profile-temp-delete-deferred count={remaining.Count}");
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000).ConfigureAwait(false);
                var stillRemaining = 0;
                foreach (var path in remaining)
                {
                    try
                    {
                        if (File.Exists(path)) File.Delete(path);
                    }
                    catch
                    {
                        if (File.Exists(path)) stillRemaining++;
                    }
                }
                if (stillRemaining > 0)
                {
                    DiagnosticLogService.WriteActivityEvent($"profile-temp-delete-failed count={stillRemaining}");
                }
            });
        }
    }

    private static WeChatLocalProfile? ReadCurrentAccount(
        int processId,
        string databasePath,
        string accountId,
        string accountDirectory,
        ProfileReadContext context)
    {
        NativeSqliteDatabase database;
        try
        {
            database = NativeSqliteDatabase.OpenReadOnly(databasePath);
        }
        catch (Exception exception)
        {
            context.Fail(
                WeChatProfileFailureStage.DatabaseOpenFailed,
                $"cannot open the decrypted copy with SQLite: {exception.Message}");
            return null;
        }

        using var _ = database;
        var columns = database.QueryColumnNames("PRAGMA table_info(contact)", nameColumnIndex: 1);
        if (!columns.Contains("username", StringComparer.OrdinalIgnoreCase))
        {
            context.Fail(
                WeChatProfileFailureStage.ContactTableMissing,
                "the contact table (or its username column) is missing after decryption; " +
                "the key or the page layout does not match this WeChat build");
            return null;
        }

        // Only read nick_name and avatar metadata; do not query unused alias or let
        // remark masquerade as the account's own nickname (T1).
        var wantedColumns = new[]
            {
                "username", "nick_name",
                "big_head_url", "small_head_url", "head_img_md5"
            }
            .Where(name => columns.Contains(name, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        var row = database.QuerySingle(
            $"SELECT {string.Join(",", wantedColumns.Select(QuoteIdentifier))} " +
            "FROM contact WHERE username=? LIMIT 1",
            accountId);
        if (row is null)
        {
            context.Fail(
                WeChatProfileFailureStage.SelfRowMissing,
                $"no contact row for '{accountId}'; the account id may not match the directory " +
                "or the self row has not been written yet");
            return null;
        }

        var nickname = GetField(row, "nick_name");
        if (string.IsNullOrWhiteSpace(nickname))
        {
            nickname = accountId;
        }

        var smallHeadUrl = GetField(row, "small_head_url");
        var bigHeadUrl = GetField(row, "big_head_url");
        var contentHash = GetField(row, "head_img_md5");

        var avatarPath = FindExactAvatarCache(
            accountDirectory,
            accountId,
            smallHeadUrl,
            bigHeadUrl,
            contentHash);

        // WeChat 4.1.x can keep the self avatar only in the dedicated encrypted
        // db_storage/head_image/head_image.db even when temp/head_image has not
        // materialized a plain cache file yet. Read only the current account row
        // as a local fallback; no network request is introduced.
        avatarPath ??= TryReadSelfAvatarFromHeadImageDatabase(
            processId,
            accountDirectory,
            accountId);

        if (avatarPath is null)
        {
            context.AvatarCacheMiss = true;
        }

        return new WeChatLocalProfile(accountId, nickname.Trim(), avatarPath);
    }

    private static bool IsValidMd5Hex(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 32) return false;
        for (var i = 0; i < 32; i++)
        {
            var c = value[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        }
        return true;
    }

    private static bool IsValidAccountIdToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128) return false;
        if (value.Contains("..", StringComparison.Ordinal)) return false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' || c == '.')) return false;
        }
        return true;
    }

    private static bool IsPathWithinDirectory(string candidatePath, string allowedDirectory)
    {
        try
        {
            var fullDir = Path.GetFullPath(allowedDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var fullCandidate = Path.GetFullPath(candidatePath);
            return fullCandidate.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? FindExactAvatarCache(
        string accountDirectory,
        string accountId,
        string? smallHeadUrl,
        string? bigHeadUrl,
        string? contentHash)
    {
        var accountRoot = Directory.GetParent(accountDirectory)?.FullName;
        var privateCacheDir = Path.Combine(accountDirectory, "temp", "head_image");
        var sharedCacheDir = accountRoot is null ? null : Path.Combine(accountRoot, "all_users", "head_imgs");

        // Strong cryptographic hash keys (allowed in both private and shared cache directories).
        var strongHashKeys = new List<string>();
        foreach (var url in new[] { smallHeadUrl, bigHeadUrl })
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            strongHashKeys.Add(Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(url)))
                .ToLowerInvariant());
        }

        var normalizedHash = contentHash?.Trim().ToLowerInvariant();
        if (IsValidMd5Hex(normalizedHash))
        {
            strongHashKeys.Add(normalizedHash!);
        }

        // Account-scoped keys are ONLY probed inside the account's own private temp\head_image
        // directory, never in shared all_users\head_imgs (T1).
        var privateKeys = new List<string>(strongHashKeys);
        var trimmedAccountId = accountId?.Trim();
        if (IsValidAccountIdToken(trimmedAccountId))
        {
            privateKeys.Add(trimmedAccountId!);
            privateKeys.Add(Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(trimmedAccountId!)))
                .ToLowerInvariant());
        }

        var extensions = new[] { string.Empty, ".jpg", ".jpeg", ".png", ".gif" };
        var probes = new List<(string Directory, IReadOnlyList<string> Keys)>();
        if (Directory.Exists(privateCacheDir))
            probes.Add((privateCacheDir, privateKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
        if (!string.IsNullOrWhiteSpace(sharedCacheDir) && Directory.Exists(sharedCacheDir)
            && !string.Equals(sharedCacheDir, privateCacheDir, StringComparison.OrdinalIgnoreCase))
            probes.Add((sharedCacheDir, strongHashKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));

        foreach (var (directory, keys) in probes)
        {
            foreach (var cacheName in keys)
            {
                foreach (var extension in extensions)
                {
                    var directPath = Path.Combine(directory, cacheName + extension);
                    if (IsPathWithinDirectory(directPath, directory) && IsPlainImageFile(directPath))
                    {
                        return directPath;
                    }

                    if (cacheName.Length >= 2)
                    {
                        var shardedPath = Path.Combine(
                            directory,
                            cacheName[..2],
                            cacheName + extension);
                        if (IsPathWithinDirectory(shardedPath, directory) && IsPlainImageFile(shardedPath))
                        {
                            return shardedPath;
                        }
                    }
                }
            }
        }

        return null;
    }

    private static string? TryReadSelfAvatarFromHeadImageDatabase(
        int processId,
        string accountDirectory,
        string accountId)
    {
        var databasePath = Path.Combine(
            accountDirectory,
            "db_storage",
            "head_image",
            "head_image.db");
        if (!File.Exists(databasePath))
        {
            return null;
        }

        var avatarContext = new ProfileReadContext();
        try
        {
            return WithDecryptedContactDatabase(
                processId,
                databasePath,
                avatarContext,
                decryptedPath => ExtractSelfAvatarBlob(
                    decryptedPath,
                    accountDirectory,
                    accountId));
        }
        catch (Exception)
        {
            DiagnosticLogService.WriteDebugEvent("wechat-avatar-db-fallback-failed", processId);
            return null;
        }
    }

    private static string? ExtractSelfAvatarBlob(
        string databasePath,
        string accountDirectory,
        string accountId)
    {
        using var database = NativeSqliteDatabase.OpenReadOnly(databasePath);
        var columns = database.QueryColumnNames(
            "PRAGMA table_info(head_image)",
            nameColumnIndex: 1);
        if (!columns.Contains("username", StringComparer.OrdinalIgnoreCase)
            || !columns.Contains("image_buffer", StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var image = database.QuerySingleBlob(
            "SELECT image_buffer FROM head_image WHERE username=? LIMIT 1",
            accountId);
        if (image is null || image.Length < 8)
        {
            return null;
        }

        var extension = DetectPlainImageExtension(image);
        if (extension is null)
        {
            return null;
        }

        var cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "JuChuang",
            "avatar-db-cache");
        Directory.CreateDirectory(cacheRoot);

        var identity = accountDirectory + "\n" + accountId;
        var fileName = "avatar-" + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(identity)))
            .ToLowerInvariant()[..24] + extension;
        var destination = Path.Combine(cacheRoot, fileName);
        var tempPath = $"{destination}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, image);
            File.Move(tempPath, destination, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
        return destination;
    }

    private static string? DetectPlainImageExtension(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3
            && data[0] == 0xFF
            && data[1] == 0xD8
            && data[2] == 0xFF)
        {
            return ".jpg";
        }

        if (data.Length >= 8
            && data[..8].SequenceEqual(
                new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return ".png";
        }

        if (data.Length >= 6
            && (data[..6].SequenceEqual("GIF87a"u8)
                || data[..6].SequenceEqual("GIF89a"u8)))
        {
            return ".gif";
        }

        return null;
    }

    private static bool IsPlainImageFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            Span<byte> header = stackalloc byte[12];
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Read(header) < 8)
            {
                return false;
            }

            return DetectPlainImageExtension(header) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string QuoteIdentifier(string value)
        => $"\"{value.Replace("\"", "\"\"")}\"";

    private static string? GetField(IReadOnlyDictionary<string, string?> fields, string name)
        => fields.TryGetValue(name, out var value) ? value : null;

    internal static string? FindContactDatabasePath(string accountId)
        => FindAccountLocation(accountId)?.ContactDatabase;

    private static (string AccountDirectory, string ContactDatabase)? FindAccountLocation(string accountId)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var roots = new[]
        {
            Path.Combine(documents, "xwechat_files"),
            Path.Combine(documents, "WeChat Files")
        };

        var candidates = new List<(bool IsExact, DateTime ModifiedUtc, string Directory, string Database)>();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            IEnumerable<string> accountDirectories;
            try
            {
                accountDirectories = Directory.EnumerateDirectories(root).ToArray();
            }
            catch
            {
                continue;
            }

            foreach (var directory in accountDirectories)
            {
                var name = Path.GetFileName(directory);
                var isExact = name.Equals(accountId, StringComparison.OrdinalIgnoreCase);
                if (!isExact && !name.StartsWith(accountId + "_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var contactDatabase = Path.Combine(directory, "db_storage", "contact", "contact.db");
                if (!File.Exists(contactDatabase))
                {
                    continue;
                }

                candidates.Add((isExact, File.GetLastWriteTimeUtc(contactDatabase), directory, contactDatabase));
            }
        }

        // Prefer exact account-directory match over suffix-prefixed directories before falling back to recency (R10).
        var selected = candidates
            .OrderByDescending(candidate => candidate.IsExact)
            .ThenByDescending(candidate => candidate.ModifiedUtc)
            .FirstOrDefault();
        return selected.Database is null ? null : (selected.Directory, selected.Database);
    }

    private static byte[]? ReadFirstPage(string path)
    {
        var page = new byte[PageSize];
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return ReadExact(stream, page) == PageSize ? page : null;
        }
        catch
        {
            return null;
        }
    }

    private static (int PageIndex, byte[] Key)? ExtractContactKey(
        int processId,
        IReadOnlyList<byte[]> firstPages)
    {
        if (firstPages.Count == 0)
        {
            return null;
        }

        var verifiedMatches = new Dictionary<int, byte[]>();
        var processHandle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, processId);
        if (processHandle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var nameAddresses = FindBytes(processHandle, ConfigCipherName);
            if (nameAddresses.Count > 0)
            {
                var nameAddressSet = new HashSet<long>(nameAddresses);
                var pairHits = FindPointerLengthPairs(processHandle, nameAddressSet, ConfigCipherName.Length);
                foreach (var (pairAddress, nameAddress) in pairHits)
                {
                    var node = ReadMemory(processHandle, pairAddress - 0x10, 0x50);
                    if (node is null || node.Length < 0x40)
                    {
                        continue;
                    }

                    if (BitConverter.ToInt64(node, 0x10) != nameAddress
                        || BitConverter.ToInt64(node, 0x18) != ConfigCipherName.Length)
                    {
                        continue;
                    }

                    var configPointer = BitConverter.ToInt64(node, 0x28);
                    if (!IsProbablePointer(configPointer))
                    {
                        continue;
                    }

                    var cipherObject = ReadMemory(processHandle, configPointer + 0x88, 0x28);
                    if (cipherObject is null || cipherObject.Length < 0x18)
                    {
                        continue;
                    }

                    var dataPointer = BitConverter.ToInt64(cipherObject, 0x08);
                    var dataLength = BitConverter.ToInt64(cipherObject, 0x10);
                    if (!IsProbablePointer(dataPointer) || dataLength is <= 0 or > 1024)
                    {
                        continue;
                    }

                    var blob = ReadMemory(processHandle, dataPointer, checked((int)dataLength));
                    if (blob is null || blob.Length != dataLength)
                    {
                        continue;
                    }

                    try
                    {
                        for (var index = 0; index < blob.Length; index++)
                        {
                            blob[index] ^= ConfigXorMask[index % ConfigXorMask.Length];
                        }

                        var candidate = new byte[32];
                        var explicitSalt = new byte[16];
                        try
                        {
                            for (var pos = 0; pos <= blob.Length - 67; pos++)
                            {
                                if ((blob[pos] != (byte)'x' && blob[pos] != (byte)'X') || blob[pos + 1] != (byte)'\'')
                                {
                                    continue;
                                }

                                var runStart = pos + 2;
                                var runLength = 0;
                                while (runStart + runLength < blob.Length && IsAsciiHexByte(blob[runStart + runLength]))
                                {
                                    runLength++;
                                }

                                if (runLength is < 64 or > 192
                                    || runStart + runLength >= blob.Length
                                    || blob[runStart + runLength] != (byte)'\'')
                                {
                                    continue;
                                }

                                var runBytes = blob.AsSpan(runStart, runLength);
                                foreach (var start in CandidateStarts(runLength))
                                {
                                    if (start + 64 > runLength
                                        || !TryDecodeAsciiHex(runBytes.Slice(start, 64), candidate))
                                    {
                                        continue;
                                    }

                                    if (!IsProbableKey(candidate))
                                    {
                                        continue;
                                    }

                                    for (var pageIndex = 0; pageIndex < firstPages.Count; pageIndex++)
                                    {
                                        if (VerifyKey(candidate, firstPages[pageIndex], explicitSalt: null))
                                        {
                                            if (!verifiedMatches.ContainsKey(pageIndex))
                                                verifiedMatches[pageIndex] = candidate.ToArray();
                                        }
                                    }

                                    if (start + 96 <= runLength
                                        && TryDecodeAsciiHex(runBytes.Slice(start + 64, 32), explicitSalt))
                                    {
                                        for (var pageIndex = 0; pageIndex < firstPages.Count; pageIndex++)
                                        {
                                            if (VerifyKey(candidate, firstPages[pageIndex], explicitSalt))
                                            {
                                                if (!verifiedMatches.ContainsKey(pageIndex))
                                                {
                                                    var keyWithSalt = new byte[48];
                                                    candidate.CopyTo(keyWithSalt, 0);
                                                    explicitSalt.CopyTo(keyWithSalt, 32);
                                                    verifiedMatches[pageIndex] = keyWithSalt;
                                                }
                                            }
                                        }
                                    }

                                    if (firstPages.Count == 1 && verifiedMatches.Count == 1)
                                    {
                                        var sole = verifiedMatches.Single();
                                        verifiedMatches.Clear();
                                        return (sole.Key, sole.Value);
                                    }
                                }

                                pos = runStart + runLength;
                            }
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(candidate);
                            CryptographicOperations.ZeroMemory(explicitSalt);
                        }
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(blob);
                    }
                }
            }
        }
        catch
        {
            foreach (var key in verifiedMatches.Values)
                CryptographicOperations.ZeroMemory(key);
            verifiedMatches.Clear();
            throw;
        }
        finally
        {
            CloseHandle(processHandle);
        }

        if (verifiedMatches.Count == 1)
        {
            var match = verifiedMatches.Single();
            return (match.Key, match.Value);
        }

        foreach (var key in verifiedMatches.Values)
            CryptographicOperations.ZeroMemory(key);
        // -1 is an explicit ambiguous verdict, not a successful account match.
        return verifiedMatches.Count > 1 ? (-1, Array.Empty<byte>()) : null;
    }

    private static bool IsAsciiHexByte(byte b)
        => (uint)(b - '0') <= 9
           || (uint)(b - 'a') <= 5
           || (uint)(b - 'A') <= 5;

    private static int DecodeHexNibble(byte b)
    {
        if ((uint)(b - '0') <= 9) return b - '0';
        if ((uint)(b - 'a') <= 5) return b - 'a' + 10;
        if ((uint)(b - 'A') <= 5) return b - 'A' + 10;
        return -1;
    }

    private static bool TryDecodeAsciiHex(ReadOnlySpan<byte> hexBytes, Span<byte> destination)
    {
        if (hexBytes.Length != destination.Length * 2)
            return false;

        for (var i = 0; i < destination.Length; i++)
        {
            var hi = DecodeHexNibble(hexBytes[i * 2]);
            var lo = DecodeHexNibble(hexBytes[i * 2 + 1]);
            if (hi < 0 || lo < 0)
                return false;
            destination[i] = (byte)((hi << 4) | lo);
        }

        return true;
    }

    private sealed record AccountDatabaseCandidate(
        string AccountId,
        string AccountDirectory,
        string ContactDatabase,
        byte[] FirstPage);

    private static IEnumerable<int> CandidateStarts(int length)
    {
        var seen = new HashSet<int> { 0 };
        if (length > 96)
        {
            for (var start = 0; start < length - 63; start += 32)
            {
                seen.Add(start);
            }
            seen.Add(length - 64);
        }
        return seen;
    }

    private static bool VerifyKey(byte[] candidate, byte[] page, byte[]? explicitSalt)
    {
        if (page.Length < PageSize || candidate.Length != 32)
        {
            return false;
        }

        ReadOnlySpan<byte> salt = explicitSalt is not null ? explicitSalt : page.AsSpan(0, 16);
        if (salt.Length != 16)
        {
            return false;
        }

        Span<byte> macSalt = stackalloc byte[16];
        Span<byte> macKey = stackalloc byte[32];
        Span<byte> actual = stackalloc byte[64];
        var authLength = PageSize - ReserveSize + 4;
        var authenticated = ArrayPool<byte>.Shared.Rent(authLength);
        try
        {
            for (var i = 0; i < 16; i++)
            {
                macSalt[i] = (byte)(salt[i] ^ 0x3A);
            }

            Rfc2898DeriveBytes.Pbkdf2(
                candidate,
                macSalt,
                macKey,
                2,
                HashAlgorithmName.SHA512);

            Buffer.BlockCopy(page, 16, authenticated, 0, PageSize - ReserveSize);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
                authenticated.AsSpan(PageSize - ReserveSize, 4), 1);

            if (!HMACSHA512.TryHashData(macKey, authenticated.AsSpan(0, authLength), actual, out var written)
                || written != 64)
            {
                return false;
            }

            var expected = page.AsSpan(PageSize - 64, 64);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macKey);
            CryptographicOperations.ZeroMemory(macSalt);
            CryptographicOperations.ZeroMemory(actual);
            ArrayPool<byte>.Shared.Return(authenticated, clearArray: true);
        }
    }

    private static void DeriveMacKey(ReadOnlySpan<byte> aesKey, ReadOnlySpan<byte> salt, Span<byte> macKey)
    {
        Span<byte> macSalt = stackalloc byte[16];
        try
        {
            for (var i = 0; i < 16; i++)
                macSalt[i] = (byte)(salt[i] ^ 0x3A);
            Rfc2898DeriveBytes.Pbkdf2(aesKey, macSalt, macKey, 2, HashAlgorithmName.SHA512);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macSalt);
        }
    }

    private static bool VerifyPageHmac(ReadOnlySpan<byte> macKey, byte[] page, int pageNumber)
    {
        if (page.Length < PageSize || pageNumber <= 0) return false;
        var offset = pageNumber == 1 ? 16 : 0;
        var payloadAndIvLen = PageSize - 64 - offset;
        var authLen = payloadAndIvLen + 4;
        var authenticated = ArrayPool<byte>.Shared.Rent(authLen);
        Span<byte> actual = stackalloc byte[64];
        try
        {
            Buffer.BlockCopy(page, offset, authenticated, 0, payloadAndIvLen);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
                authenticated.AsSpan(payloadAndIvLen, 4), pageNumber);
            if (!HMACSHA512.TryHashData(macKey, authenticated.AsSpan(0, authLen), actual, out var written)
                || written != 64)
                return false;
            return CryptographicOperations.FixedTimeEquals(actual, page.AsSpan(PageSize - 64, 64));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
            ArrayPool<byte>.Shared.Return(authenticated, clearArray: true);
        }
    }

    private static void DecryptDatabase(string sourcePath, string destinationPath, byte[] key)
    {
        using var input = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536,
            FileOptions.SequentialScan);
        // Reject truncated or non-page-aligned database files instead of zero-padding tail pages (T1).
        if (input.Length == 0 || input.Length % PageSize != 0)
        {
            throw new InvalidDataException($"Encrypted database length ({input.Length}) is not a multiple of {PageSize}.");
        }

        using var output = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 65536);

        var aesKey = key.AsSpan(0, 32).ToArray();
        var macKey = new byte[32];
        var macKeyReady = false;
        try
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.Key = aesKey;

            var page = new byte[PageSize];
            var decryptedPage = new byte[PageSize];
            var pageNumber = 1;
            try
            {
                while (true)
                {
                    Array.Clear(page);
                    var bytesRead = ReadExact(input, page);
                    if (bytesRead == 0)
                    {
                        break;
                    }
                    if (bytesRead < PageSize)
                    {
                        throw new InvalidDataException($"Truncated page {pageNumber} ({bytesRead}/{PageSize} bytes).");
                    }

                    if (!macKeyReady)
                    {
                        ReadOnlySpan<byte> salt = key.Length == 48
                            ? key.AsSpan(32, 16)
                            : page.AsSpan(0, 16);
                        DeriveMacKey(aesKey, salt, macKey);
                        macKeyReady = true;
                    }
                    if (!VerifyPageHmac(macKey, page, pageNumber))
                    {
                        DiagnosticLogService.WriteActivityEvent($"profile-hmac-mismatch-main page={pageNumber}");
                        throw new CryptographicException($"SQLCipher HMAC mismatch on page {pageNumber}.");
                    }

                    DecryptPage(aes, key.Length == 48, page, pageNumber, decryptedPage);
                    output.Write(decryptedPage);
                    pageNumber++;
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(decryptedPage);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macKey);
            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    private static byte[] DecryptPage(Aes aes, bool preserveFirstPageHeader, byte[] page, int pageNumber)
    {
        var output = new byte[PageSize];
        DecryptPage(aes, preserveFirstPageHeader, page, pageNumber, output);
        return output;
    }

    private static void DecryptPage(Aes aes, bool preserveFirstPageHeader, byte[] page, int pageNumber, byte[] output)
    {
        Array.Clear(output, 0, output.Length);
        var iv = page.AsSpan(PageSize - ReserveSize, 16);
        int encryptedOffset;
        int encryptedLength;

        if (pageNumber == 1)
        {
            encryptedOffset = 16;
            encryptedLength = PageSize - ReserveSize - 16;
            if (preserveFirstPageHeader)
            {
                page.AsSpan(0, 16).CopyTo(output);
            }
            else
            {
                "SQLite format 3\0"u8.CopyTo(output);
            }
        }
        else
        {
            encryptedOffset = 0;
            encryptedLength = PageSize - ReserveSize;
        }

        aes.DecryptCbc(
            page.AsSpan(encryptedOffset, encryptedLength),
            iv,
            output.AsSpan(encryptedOffset, encryptedLength),
            PaddingMode.None);
    }

    private readonly record struct WalMergeResult(int AppliedFrames, bool OutputModified, bool Failed);

    private static int ReadExact(Stream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read == 0)
            {
                break;
            }
            offset += read;
        }
        return offset;
    }

    /// <summary>
    /// Decrypts the frames of a WeChat WAL sidecar file and merges every committed frame
    /// into the already-decrypted main database copy. Frames whose salt does not match the
    /// WAL header belong to an older checkpoint cycle and stop the scan, mirroring SQLite's
    /// own recovery rules. Returns the number of frames applied.
    /// </summary>
    private static (uint S0, uint S1) UpdateWalChecksum(ReadOnlySpan<byte> data, uint s0, uint s1, bool bigEndian)
    {
        for (var i = 0; i + 8 <= data.Length; i += 8)
        {
            uint x0 = bigEndian
                ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4))
                : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
            uint x1 = bigEndian
                ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i + 4, 4))
                : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
            s0 = unchecked(s0 + x0 + s1);
            s1 = unchecked(s1 + x1 + s0);
        }
        return (s0, s1);
    }

    private static WalMergeResult MergeDecryptedWal(string walPath, string decryptedPath, byte[] key)
    {
        const int walHeaderSize = 32;
        const int walFrameHeaderSize = 24;
        const int maxPendingFrames = 4096;
        const int maxTotalFrames = 32_768;
        var appliedFrames = 0;
        var outputModified = false;

        var aesKey = key.AsSpan(0, 32).ToArray();
        var macKey = new byte[32];
        var hasMacKey = false;
        try
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.Key = aesKey;
            var preserveFirstPageHeader = key.Length == 48;

            using var input = new FileStream(
                walPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(
                decryptedPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);

            // Hard upper bounds proportional to source database size (T1).
            var basePages = Math.Max(1L, output.Length / PageSize);
            var maxWalBytes = Math.Clamp(Math.Max(output.Length * 4L, 32L * 1024 * 1024), 32L * 1024 * 1024, 256L * 1024 * 1024);
            var maxWalPageNumber = (int)Math.Min(65_536L, Math.Max(4096L, basePages * 4L + 1024L));
            var maxOutputBytes = (long)maxWalPageNumber * PageSize;
            if (input.Length > maxWalBytes)
            {
                DiagnosticLogService.WriteActivityEvent($"profile-wal-skipped-too-large bytes={input.Length} cap={maxWalBytes}");
                return new WalMergeResult(0, false, Failed: true);
            }

            if (preserveFirstPageHeader)
            {
                DeriveMacKey(aesKey, key.AsSpan(32, 16), macKey);
                hasMacKey = true;
            }
            else if (output.Length >= 16)
            {
                // For non-48-byte keys, derive macKey from the original encrypted DB's salt on page 1 if available.
                var mainEncryptedPath = walPath.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
                    ? walPath[..^4]
                    : null;
                if (!string.IsNullOrEmpty(mainEncryptedPath) && File.Exists(mainEncryptedPath))
                {
                    using var mainSaltStream = new FileStream(mainEncryptedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    Span<byte> mainSalt = stackalloc byte[16];
                    if (mainSaltStream.Read(mainSalt) == 16)
                    {
                        DeriveMacKey(aesKey, mainSalt, macKey);
                        hasMacKey = true;
                    }
                }
            }

            if (!hasMacKey)
            {
                DiagnosticLogService.WriteActivityEvent("profile-wal-hmac-skipped-no-mackey");
            }

            var header = new byte[walHeaderSize];
            if (ReadExact(input, header) < walHeaderSize)
            {
                return default;
            }

            var magic = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
            if (magic != 0x377F0682 && magic != 0x377F0683)
            {
                return default;
            }
            var bigEndianChecksum = magic == 0x377F0683;

            // Verify WAL header checksum (T1).
            var (runningS0, runningS1) = UpdateWalChecksum(header.AsSpan(0, 24), 0, 0, bigEndianChecksum);
            var headerCksum0 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24, 4));
            var headerCksum1 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(28, 4));
            if (runningS0 != headerCksum0 || runningS1 != headerCksum1)
            {
                return default;
            }

            var walPageSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8, 4));
            if (walPageSize != PageSize)
            {
                return default;
            }

            var salt = new byte[8];
            Buffer.BlockCopy(header, 16, salt, 0, 8);

            var frameHeader = new byte[walFrameHeaderSize];
            var encryptedPage = new byte[PageSize];
            var pending = new List<(int PageNumber, byte[] Data)>();
            var totalFramesRead = 0;
            try
            {
                while (totalFramesRead < maxTotalFrames)
                {
                    Array.Clear(frameHeader);
                    if (ReadExact(input, frameHeader) < walFrameHeaderSize)
                    {
                        break;
                    }

                    Array.Clear(encryptedPage);
                    if (ReadExact(input, encryptedPage) < PageSize)
                    {
                        break;
                    }
                    totalFramesRead++;

                    if (!frameHeader.AsSpan(8, 8).SequenceEqual(salt))
                    {
                        break;
                    }

                    // Verify cumulative SQLite WAL frame checksum (T1).
                    var (nextS0, nextS1) = UpdateWalChecksum(frameHeader.AsSpan(0, 8), runningS0, runningS1, bigEndianChecksum);
                    (nextS0, nextS1) = UpdateWalChecksum(encryptedPage, nextS0, nextS1, bigEndianChecksum);
                    var frameCksum0 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(16, 4));
                    var frameCksum1 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(20, 4));
                    if (nextS0 != frameCksum0 || nextS1 != frameCksum1)
                    {
                        break;
                    }
                    runningS0 = nextS0;
                    runningS1 = nextS1;

                    var pageNumber = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(frameHeader.AsSpan(0, 4));
                    var commitSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(frameHeader.AsSpan(4, 4));
                    if (pageNumber <= 0 || pageNumber > maxWalPageNumber)
                    {
                        break;
                    }
                    if (pending.Count >= maxPendingFrames)
                    {
                        return new WalMergeResult(appliedFrames, outputModified, Failed: true);
                    }
                    if (hasMacKey && !VerifyPageHmac(macKey, encryptedPage, pageNumber))
                    {
                        DiagnosticLogService.WriteActivityEvent($"profile-hmac-mismatch-wal page={pageNumber}");
                        return new WalMergeResult(appliedFrames, outputModified, Failed: true);
                    }

                    var decrypted = ArrayPool<byte>.Shared.Rent(PageSize);
                    DecryptPage(aes, preserveFirstPageHeader, encryptedPage, pageNumber, decrypted);
                    pending.Add((pageNumber, decrypted));
                    if (commitSize <= 0)
                    {
                        continue;
                    }
                    if (commitSize > maxWalPageNumber)
                    {
                        return new WalMergeResult(appliedFrames, outputModified, Failed: true);
                    }

                    // Commit frame: apply every pending page, then truncate to the committed size.
                    outputModified = true;
                    foreach (var (pageNo, data) in pending)
                    {
                        var offset = (long)(pageNo - 1) * PageSize;
                        if (offset + PageSize > maxOutputBytes)
                        {
                            return new WalMergeResult(appliedFrames, outputModified, Failed: true);
                        }
                        if (offset + PageSize > output.Length)
                        {
                            output.SetLength(offset + PageSize);
                        }

                        output.Position = offset;
                        output.Write(data, 0, PageSize);
                        ArrayPool<byte>.Shared.Return(data, clearArray: true);
                    }

                    var committedLength = (long)commitSize * PageSize;
                    if (committedLength > 0 && committedLength <= maxOutputBytes)
                    {
                        output.SetLength(committedLength);
                    }

                    appliedFrames += pending.Count;
                    pending.Clear();
                }

                output.Flush();
                return new WalMergeResult(appliedFrames, outputModified, Failed: false);
            }
            finally
            {
                for (var i = 0; i < pending.Count; i++)
                {
                    ArrayPool<byte>.Shared.Return(pending[i].Data, clearArray: true);
                }
                pending.Clear();
            }
        }
        catch
        {
            return new WalMergeResult(appliedFrames, outputModified, Failed: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macKey);
            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    private sealed class ProfileReadContext
    {
        internal WeChatProfileFailureStage Stage { get; private set; } = WeChatProfileFailureStage.None;
        internal string? Detail { get; private set; }
        internal int WalFramesApplied;
        internal bool WalMergeFallback;
        internal bool AvatarCacheMiss;

        internal void Fail(WeChatProfileFailureStage stage, string detail)
        {
            if (Stage == WeChatProfileFailureStage.None)
            {
                Stage = stage;
                Detail = detail;
            }
        }

        internal void ResetFailureForFallback()
        {
            Stage = WeChatProfileFailureStage.None;
            Detail = null;
        }

        internal WeChatProfileReadResult ToResult(WeChatLocalProfile? profile)
        {
            var parts = new List<string>();
            if (Detail is not null)
            {
                parts.Add(Detail);
            }

            if (WalFramesApplied > 0)
            {
                parts.Add($"wal-frames-applied={WalFramesApplied}");
            }

            if (WalMergeFallback)
            {
                parts.Add("wal-merge-fallback=true");
            }

            if (AvatarCacheMiss && profile is not null)
            {
                parts.Add("avatar-cache-miss");
            }

            var resultStage = profile is null
                ? Stage
                : AvatarCacheMiss
                    ? WeChatProfileFailureStage.AvatarCacheMissing
                    : WeChatProfileFailureStage.None;
            return new WeChatProfileReadResult(
                profile,
                resultStage,
                parts.Count == 0 ? null : string.Join("; ", parts));
        }
    }

    private static List<long> FindBytes(IntPtr processHandle, byte[] needle)
    {
        var hits = new List<long>();
        var scanBuffer = ArrayPool<byte>.Shared.Rent(ScanChunkSize);
        Span<byte> boundaryStack = stackalloc byte[256];
        long address = 0;
        try
        {
            while (true)
            {
                if (VirtualQueryEx(
                        processHandle,
                        new IntPtr(address),
                        out var info,
                        (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
                {
                    break;
                }

                var baseAddress = info.BaseAddress.ToInt64();
                var regionSize = checked((long)info.RegionSize);
                if (info.State == MemCommit
                    && IsReadableProtection(info.Protect)
                    && regionSize is > 0 and < MaximumRegionSize)
                {
                    var carry = Array.Empty<byte>();
                    long offset = 0;
                    while (offset < regionSize)
                    {
                        var bytesToRead = checked((int)Math.Min(ScanChunkSize, regionSize - offset));
                        if (!ReadProcessMemory(
                                processHandle,
                                new IntPtr(baseAddress + offset),
                                scanBuffer,
                                bytesToRead,
                                out var bytesReadNative)
                            || bytesReadNative == 0)
                        {
                            carry = Array.Empty<byte>();
                            offset += bytesToRead;
                            continue;
                        }

                        var bytesRead = checked((int)bytesReadNative);
                        var chunk = scanBuffer.AsSpan(0, bytesRead);
                        if (carry.Length > 0)
                        {
                            var prefixLength = Math.Min(needle.Length - 1, bytesRead);
                            var boundaryLen = carry.Length + prefixLength;
                            Span<byte> boundary = boundaryLen <= boundaryStack.Length
                                ? boundaryStack[..boundaryLen]
                                : new byte[boundaryLen];
                            try
                            {
                                carry.CopyTo(boundary);
                                chunk[..prefixLength].CopyTo(boundary[carry.Length..]);
                                AddBoundaryMatches(
                                    boundary,
                                    carry.Length,
                                    needle,
                                    baseAddress + offset - carry.Length,
                                    hits);
                            }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(boundary);
                            }
                        }

                        AddMatches(chunk, needle, baseAddress + offset, hits);
                        var carryLength = Math.Min(Math.Max(0, needle.Length - 1), bytesRead);
                        CryptographicOperations.ZeroMemory(carry);
                        carry = carryLength == 0
                            ? Array.Empty<byte>()
                            : chunk[^carryLength..].ToArray();
                        offset += bytesRead;
                    }
                }

                if (regionSize <= 0 || baseAddress > long.MaxValue - regionSize)
                {
                    break;
                }
                var next = baseAddress + regionSize;
                if (next <= address)
                {
                    break;
                }
                address = next;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scanBuffer, clearArray: true);
        }
        return hits;
    }

    /// <summary>
    /// Single-pass scan for all (pointer, expectedLength) 16-byte pairs where pointer is
    /// in <paramref name="targetAddresses"/>. Avoids O(K * MemSize) repeated memory scans.
    /// </summary>
    private static List<(long PairAddress, long NameAddress)> FindPointerLengthPairs(
        IntPtr processHandle,
        HashSet<long> targetAddresses,
        long expectedLength)
    {
        var hits = new List<(long PairAddress, long NameAddress)>();
        var lengthBytes = BitConverter.GetBytes(expectedLength);
        var scanBuffer = ArrayPool<byte>.Shared.Rent(ScanChunkSize);
        Span<byte> boundaryStack = stackalloc byte[32];
        long address = 0;
        try
        {
            while (true)
            {
                if (VirtualQueryEx(
                        processHandle,
                        new IntPtr(address),
                        out var info,
                        (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
                {
                    break;
                }

                var baseAddress = info.BaseAddress.ToInt64();
                var regionSize = checked((long)info.RegionSize);
                if (info.State == MemCommit
                    && IsReadableProtection(info.Protect)
                    && regionSize is > 0 and < MaximumRegionSize)
                {
                    var carry = Array.Empty<byte>();
                    long offset = 0;
                    while (offset < regionSize)
                    {
                        var bytesToRead = checked((int)Math.Min(ScanChunkSize, regionSize - offset));
                        if (!ReadProcessMemory(
                                processHandle,
                                new IntPtr(baseAddress + offset),
                                scanBuffer,
                                bytesToRead,
                                out var bytesReadNative)
                            || bytesReadNative == 0)
                        {
                            carry = Array.Empty<byte>();
                            offset += bytesToRead;
                            continue;
                        }

                        var bytesRead = checked((int)bytesReadNative);
                        var chunk = scanBuffer.AsSpan(0, bytesRead);
                        if (carry.Length > 0)
                        {
                            // Need up to 15 bytes before the boundary so a 16-byte pair spanning chunks is found.
                            var prefixLength = Math.Min(15, bytesRead);
                            var boundary = boundaryStack[..(carry.Length + prefixLength)];
                            try
                            {
                                carry.CopyTo(boundary);
                                chunk[..prefixLength].CopyTo(boundary[carry.Length..]);
                                AddPointerPairMatches(
                                    boundary,
                                    lengthBytes,
                                    targetAddresses,
                                    baseAddress + offset - carry.Length,
                                    minPairStart: 0,
                                    maxPairStartExclusive: carry.Length,
                                    hits);
                            }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(boundary);
                            }
                        }

                        AddPointerPairMatches(
                            chunk,
                            lengthBytes,
                            targetAddresses,
                            baseAddress + offset,
                            minPairStart: 0,
                            maxPairStartExclusive: chunk.Length - 15,
                            hits);

                        var carryLength = Math.Min(15, bytesRead);
                        CryptographicOperations.ZeroMemory(carry);
                        carry = carryLength == 0
                            ? Array.Empty<byte>()
                            : chunk[^carryLength..].ToArray();
                        offset += bytesRead;
                    }
                }

                if (regionSize <= 0 || baseAddress > long.MaxValue - regionSize)
                {
                    break;
                }
                var next = baseAddress + regionSize;
                if (next <= address)
                {
                    break;
                }
                address = next;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scanBuffer, clearArray: true);
        }
        return hits;
    }

    private static void AddPointerPairMatches(
        ReadOnlySpan<byte> buffer,
        ReadOnlySpan<byte> lengthBytes,
        HashSet<long> targetAddresses,
        long baseAddress,
        int minPairStart,
        int maxPairStartExclusive,
        List<(long PairAddress, long NameAddress)> hits)
    {
        if (buffer.Length < 16 || maxPairStartExclusive <= minPairStart) return;
        var searchStart = Math.Max(8, minPairStart + 8);
        while (searchStart <= buffer.Length - 8)
        {
            var relative = buffer[searchStart..].IndexOf(lengthBytes);
            if (relative < 0) break;
            var lengthOffset = searchStart + relative;
            var pairStart = lengthOffset - 8;
            if (pairStart >= maxPairStartExclusive) break;
            if (pairStart >= minPairStart)
            {
                var candidatePointer = BitConverter.ToInt64(buffer.Slice(pairStart, 8));
                if (targetAddresses.Contains(candidatePointer))
                {
                    hits.Add((baseAddress + pairStart, candidatePointer));
                }
            }
            searchStart = lengthOffset + 1;
        }
    }

    private static void AddMatches(
        ReadOnlySpan<byte> haystack,
        ReadOnlySpan<byte> needle,
        long baseAddress,
        ICollection<long> hits)
    {
        var consumed = 0;
        while (consumed <= haystack.Length - needle.Length)
        {
            var relative = haystack[consumed..].IndexOf(needle);
            if (relative < 0)
            {
                break;
            }

            var index = consumed + relative;
            hits.Add(baseAddress + index);
            consumed = index + 1;
        }
    }

    private static void AddBoundaryMatches(
        ReadOnlySpan<byte> boundary,
        int boundaryOffset,
        ReadOnlySpan<byte> needle,
        long baseAddress,
        ICollection<long> hits)
    {
        var consumed = 0;
        while (consumed <= boundary.Length - needle.Length)
        {
            var relative = boundary[consumed..].IndexOf(needle);
            if (relative < 0)
            {
                break;
            }

            var index = consumed + relative;
            if (index < boundaryOffset && index + needle.Length > boundaryOffset)
            {
                hits.Add(baseAddress + index);
            }
            consumed = index + 1;
        }
    }

    private static byte[]? ReadMemory(IntPtr processHandle, long address, int length)
    {
        if (address <= 0 || length <= 0)
        {
            return null;
        }

        var buffer = new byte[length];
        if (!ReadProcessMemory(processHandle, new IntPtr(address), buffer, length, out var read)
            || read == 0)
        {
            return null;
        }

        if ((long)read == length)
        {
            return buffer;
        }

        Array.Resize(ref buffer, checked((int)read));
        return buffer;
    }

    private static bool IsReadableProtection(uint protection)
        => (protection & PageGuard) == 0 && (((protection & 0xFF) & 0xE6) != 0);

    private static bool IsProbablePointer(long value)
        => value is >= 0x10000 and < 0x0000800000000000;

    private static bool IsProbableKey(byte[] value)
        => value.Length == 32
           && value.Distinct().Count() >= 15
           && value.Any(item => item != 0)
           && value.Any(item => item != 0xFF);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        internal IntPtr BaseAddress;
        internal IntPtr AllocationBase;
        internal uint AllocationProtect;
        internal uint Alignment1;
        internal nuint RegionSize;
        internal uint State;
        internal uint Protect;
        internal uint Type;
        internal uint Alignment2;
    }

    private sealed class NativeSqliteDatabase : IDisposable
    {
        private IntPtr _handle;

        private NativeSqliteDatabase(IntPtr handle) => _handle = handle;

        internal static NativeSqliteDatabase OpenReadOnly(string path)
        {
            var immutableUri = new Uri(path, UriKind.Absolute).AbsoluteUri + "?immutable=1";
            var pathBytes = Utf8(immutableUri);
            var result = sqlite3_open_v2(
                pathBytes,
                out var database,
                SqliteOpenReadOnly | SqliteOpenUri,
                IntPtr.Zero);
            if (result != 0 || database == IntPtr.Zero)
            {
                var message = database == IntPtr.Zero ? $"SQLite error {result}" : GetError(database);
                if (database != IntPtr.Zero)
                {
                    sqlite3_close_v2(database);
                }
                throw new InvalidDataException(message);
            }
            return new NativeSqliteDatabase(database);
        }

        internal IReadOnlyList<string> QueryColumnNames(string sql, int nameColumnIndex)
        {
            using var statement = Prepare(sql);
            var values = new List<string>();
            while (true)
            {
                var result = sqlite3_step(statement.Handle);
                if (result == SqliteDone)
                {
                    break;
                }
                if (result != SqliteRow)
                {
                    throw new InvalidDataException(GetError(_handle));
                }
                values.Add(ReadText(statement.Handle, nameColumnIndex) ?? string.Empty);
            }
            return values;
        }

        internal byte[]? QuerySingleBlob(string sql, string parameter)
        {
            using var statement = Prepare(sql);
            var parameterBytes = Utf8(parameter, terminate: false);
            if (sqlite3_bind_text(
                    statement.Handle,
                    1,
                    parameterBytes,
                    parameterBytes.Length,
                    new IntPtr(-1)) != 0)
            {
                throw new InvalidDataException(GetError(_handle));
            }

            var result = sqlite3_step(statement.Handle);
            if (result == SqliteDone)
            {
                return null;
            }
            if (result != SqliteRow)
            {
                throw new InvalidDataException(GetError(_handle));
            }

            // Call sqlite3_column_blob before sqlite3_column_bytes per SQLite C API rules.
            var pointer = sqlite3_column_blob(statement.Handle, 0);
            var length = sqlite3_column_bytes(statement.Handle, 0);
            if (pointer == IntPtr.Zero || length <= 0)
            {
                return null;
            }

            var value = new byte[length];
            Marshal.Copy(pointer, value, 0, length);
            return value;
        }

        internal Dictionary<string, string?>? QuerySingle(string sql, string parameter)
        {
            using var statement = Prepare(sql);
            var parameterBytes = Utf8(parameter, terminate: false);
            if (sqlite3_bind_text(
                    statement.Handle,
                    1,
                    parameterBytes,
                    parameterBytes.Length,
                    new IntPtr(-1)) != 0)
            {
                throw new InvalidDataException(GetError(_handle));
            }

            var result = sqlite3_step(statement.Handle);
            if (result == SqliteDone)
            {
                return null;
            }
            if (result != SqliteRow)
            {
                throw new InvalidDataException(GetError(_handle));
            }

            var fields = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var columnCount = sqlite3_column_count(statement.Handle);
            for (var index = 0; index < columnCount; index++)
            {
                var name = Marshal.PtrToStringUTF8(sqlite3_column_name(statement.Handle, index)) ?? $"column_{index}";
                fields[name] = ReadText(statement.Handle, index);
            }
            return fields;
        }

        private NativeSqliteStatement Prepare(string sql)
        {
            var sqlBytes = Utf8(sql);
            var result = sqlite3_prepare_v2(_handle, sqlBytes, sqlBytes.Length, out var statement, IntPtr.Zero);
            if (result != 0 || statement == IntPtr.Zero)
            {
                throw new InvalidDataException(GetError(_handle));
            }
            return new NativeSqliteStatement(statement);
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero)
            {
                return;
            }
            sqlite3_close_v2(_handle);
            _handle = IntPtr.Zero;
        }

        private static string? ReadText(IntPtr statement, int column)
        {
            var pointer = sqlite3_column_text(statement, column);
            if (pointer == IntPtr.Zero)
            {
                return null;
            }
            var length = sqlite3_column_bytes(statement, column);
            return length <= 0 ? string.Empty : Marshal.PtrToStringUTF8(pointer, length);
        }

        private static string GetError(IntPtr database)
            => Marshal.PtrToStringUTF8(sqlite3_errmsg(database)) ?? "SQLite error";

        private static byte[] Utf8(string value, bool terminate = true)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (!terminate)
            {
                return bytes;
            }
            Array.Resize(ref bytes, bytes.Length + 1);
            return bytes;
        }
    }

    private sealed class NativeSqliteStatement : IDisposable
    {
        internal NativeSqliteStatement(IntPtr handle) => Handle = handle;
        internal IntPtr Handle { get; private set; }

        public void Dispose()
        {
            if (Handle == IntPtr.Zero)
            {
                return;
            }
            sqlite3_finalize(Handle);
            Handle = IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(
        IntPtr process,
        IntPtr baseAddress,
        [Out] byte[] buffer,
        int size,
        out nuint bytesRead);

    [DllImport("kernel32.dll")]
    private static extern nuint VirtualQueryEx(
        IntPtr process,
        IntPtr address,
        out MemoryBasicInformation buffer,
        nuint length);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(byte[] filename, out IntPtr database, int flags, IntPtr vfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close_v2(IntPtr database);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_errmsg(IntPtr database);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(
        IntPtr database,
        byte[] sql,
        int byteCount,
        out IntPtr statement,
        IntPtr tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_text(
        IntPtr statement,
        int index,
        byte[] value,
        int byteCount,
        IntPtr destructor);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_count(IntPtr statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_name(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_bytes(IntPtr statement, int column);
}
