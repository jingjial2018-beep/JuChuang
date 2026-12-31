using System.Security.Cryptography;
using System.IO;

namespace JuChuang.Services;

/// <summary>
/// A lock credential belongs only to the current JNest process. Restarting
/// JNest intentionally starts a new, unlocked session.
/// </summary>
internal static class LockCredentialService
{
    private const int Iterations = 600_000;
    private const int SaltBytes = 32;
    private const int HashBytes = 32;
    internal static string? DirectoryPathOverride { get; set; }
    private static string DirectoryPath => DirectoryPathOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JNest");
    private static readonly object Gate = new();
    private static byte[]? _salt;
    private static byte[]? _hash;
    private static int _failedAttempts;
    private static int _consecutiveLockouts;
    private static long _retryAfterTickMs;
    private const int MaxFailedAttemptsBeforeCooldown = 5;
    private const long BaseCooldownDurationMs = 30_000;
    private const long MaxCooldownDurationMs = 600_000;

    internal static bool IsConfigured
    {
        get { lock (Gate) return _hash is not null; }
    }

    internal static bool IsRemovalRequest(bool changingExisting, string password, string confirmation)
        => changingExisting && password.Length == 0 && confirmation.Length == 0;

    internal static void DeleteLegacyCredential()
    {
        var path = Path.Combine(DirectoryPath, "lock-credential.json");
        if (File.Exists(path)) File.Delete(path);
    }

    internal static void SetPassword(string password)
    {
        Validate(password);
        lock (Gate)
        {
            if (_hash is not null)
                throw new InvalidOperationException("Credential exists; verify the old password before replacing it.");
            WriteCredential(password);
            ResetRateLimitCore();
        }
    }

    internal static void ChangePassword(string oldPassword, string newPassword)
    {
        Validate(newPassword);
        lock (Gate)
        {
            ThrowIfRateLimitedCore();
            if (!VerifyAndTrackCore(oldPassword))
                throw new UnauthorizedAccessException("Invalid current lock password.");
            WriteCredential(newPassword);
        }
    }

    internal static void RemovePassword(string currentPassword)
    {
        lock (Gate)
        {
            if (JNestLockPersistence.IsLocked)
                throw new InvalidOperationException("Unlock JNest before removing its password.");
            ThrowIfRateLimitedCore();
            if (!VerifyAndTrackCore(currentPassword))
                throw new UnauthorizedAccessException("Invalid current lock password.");
            ClearCredential();
            ResetRateLimitCore();
        }
    }

    internal static bool Verify(string password)
    {
        lock (Gate) return VerifyCore(password);
    }

    internal enum VerifyOutcome { Succeeded, InvalidPassword, RateLimited, CooldownTriggered }

    internal static VerifyOutcome VerifyWithRateLimit(string password)
    {
        lock (Gate)
        {
            if (IsRateLimitedCore()) return VerifyOutcome.RateLimited;
            if (VerifyCore(password))
            {
                ResetRateLimitCore();
                return VerifyOutcome.Succeeded;
            }
            return RecordFailureCore() ? VerifyOutcome.CooldownTriggered : VerifyOutcome.InvalidPassword;
        }
    }

    internal static bool IsRateLimited()
    {
        lock (Gate) return IsRateLimitedCore();
    }

    private static bool IsRateLimitedCore()
        => _retryAfterTickMs > 0 && Environment.TickCount64 < _retryAfterTickMs;

    private static void ThrowIfRateLimitedCore()
    {
        if (IsRateLimitedCore())
            throw new TimeoutException("Too many failed lock password attempts. Please retry later.");
    }

    private static bool VerifyAndTrackCore(string password)
    {
        if (VerifyCore(password))
        {
            ResetRateLimitCore();
            return true;
        }
        RecordFailureCore();
        return false;
    }

    private static bool RecordFailureCore()
    {
        _failedAttempts++;
        if (_failedAttempts >= MaxFailedAttemptsBeforeCooldown)
        {
            // Exponential backoff across consecutive lockouts: 30s -> 60s -> 120s -> 240s -> 600s cap (T13).
            var multiplier = 1L << Math.Min(_consecutiveLockouts, 4);
            var cooldownMs = Math.Min(MaxCooldownDurationMs, BaseCooldownDurationMs * multiplier);
            _retryAfterTickMs = Environment.TickCount64 + cooldownMs;
            _failedAttempts = 0;
            _consecutiveLockouts++;
            return true;
        }
        return false;
    }

    private static void ResetRateLimitCore()
    {
        _failedAttempts = 0;
        _consecutiveLockouts = 0;
        _retryAfterTickMs = 0;
    }

    private static bool VerifyCore(string password)
    {
        if (_salt is null || _hash is null) return false;
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, _salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        try { return CryptographicOperations.FixedTimeEquals(actual, _hash); }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }

    private static void Validate(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 6)
            throw new ArgumentException("Lock password must contain at least six characters.", nameof(password));
    }

    private static void WriteCredential(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        ClearCredential();
        _salt = salt;
        _hash = hash;
    }

    private static void ClearCredential()
    {
        if (_salt is not null) CryptographicOperations.ZeroMemory(_salt);
        if (_hash is not null) CryptographicOperations.ZeroMemory(_hash);
        _salt = null;
        _hash = null;
    }
}
