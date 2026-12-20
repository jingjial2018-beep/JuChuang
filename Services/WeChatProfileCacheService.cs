using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JuChuang.Services;

public sealed record CachedWeChatProfile(
    string IdentityKey,
    string AccountId,
    string Nickname,
    string? AvatarPath,
    DateTime UpdatedUtc);

/// <summary>
/// 聚窗自己的只读资料缓存层。
/// 仅保存已经从微信本地资料成功解析出的昵称，并把已存在的本地头像复制到
/// %LOCALAPPDATA%\JuChuang\profile-cache。不会保存数据库密钥、解密数据库或聊天数据。
/// </summary>
public sealed class WeChatProfileCacheService
{
    internal static string? CacheRootOverride { get; set; }
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, CachedWeChatProfile> _profiles =
        new(StringComparer.OrdinalIgnoreCase);

    private static string CacheRoot => CacheRootOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JuChuang",
        "profile-cache");

    private static string IndexPath => Path.Combine(CacheRoot, "profiles.json");

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };
    private readonly Dictionary<string, (long LastWriteUtcTicks, long Length, bool Valid)> _avatarValidationCache =
        new(StringComparer.OrdinalIgnoreCase);

    public WeChatProfileCacheService()
    {
        LoadIndex();
    }

    private bool IsUsableImageCached(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0)
            {
                _avatarValidationCache.Remove(path);
                return false;
            }

            if (_avatarValidationCache.TryGetValue(path, out var cached)
                && cached.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks
                && cached.Length == info.Length)
            {
                return cached.Valid;
            }

            var valid = IsUsableImage(path);
            _avatarValidationCache[path] = (info.LastWriteTimeUtc.Ticks, info.Length, valid);
            return valid;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGet(
        string identityKey,
        string accountId,
        out WeChatLocalProfile profile)
    {
        profile = null!;
        if (string.IsNullOrWhiteSpace(identityKey)
            || string.IsNullOrWhiteSpace(accountId))
        {
            return false;
        }

        lock (_syncRoot)
        {
            if (!_profiles.TryGetValue(identityKey, out var cached)
                || !cached.AccountId.Equals(accountId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var avatarPath = IsUsableImageCached(cached.AvatarPath)
                ? cached.AvatarPath
                : null;
            var nickname = string.IsNullOrWhiteSpace(cached.Nickname)
                ? accountId
                : cached.Nickname.Trim();

            profile = new WeChatLocalProfile(accountId, nickname, avatarPath);
            return true;
        }
    }

    /// <summary>
    /// 将新读取到的资料与已有缓存合并。新头像有效时复制到聚窗目录；
    /// 新头像缺失时保留同一账号以前的缓存头像。
    /// </summary>
    public WeChatLocalProfile Store(
        string identityKey,
        WeChatLocalProfile liveProfile)
    {
        if (string.IsNullOrWhiteSpace(identityKey))
        {
            return liveProfile;
        }

        lock (_syncRoot)
        {
            _profiles.TryGetValue(identityKey, out var existing);
            var sameAccount = existing is not null
                && existing.AccountId.Equals(
                    liveProfile.AccountId,
                    StringComparison.OrdinalIgnoreCase);

            var nickname = !string.IsNullOrWhiteSpace(liveProfile.Nickname)
                ? liveProfile.Nickname.Trim()
                : sameAccount && !string.IsNullOrWhiteSpace(existing!.Nickname)
                    ? existing.Nickname
                    : liveProfile.AccountId;

            var avatarPath = CopyAvatarToCache(identityKey, liveProfile.AvatarPath);
            if (avatarPath is null
                && sameAccount
                && IsUsableImageCached(existing!.AvatarPath))
            {
                avatarPath = existing.AvatarPath;
            }

            // 同一个 identityKey 如果对应的 AccountId 已经变化，不复用旧账号头像。
            if (!sameAccount && avatarPath is null)
            {
                DeleteCachedAvatar(identityKey);
            }

            var cached = new CachedWeChatProfile(
                identityKey,
                liveProfile.AccountId,
                nickname,
                avatarPath,
                DateTime.UtcNow);
            _profiles[identityKey] = cached;
            SaveIndex();

            return new WeChatLocalProfile(
                liveProfile.AccountId,
                cached.Nickname,
                cached.AvatarPath);
        }
    }

    private void LoadIndex()
    {
        try
        {
            if (!File.Exists(IndexPath))
            {
                return;
            }

            var profiles = JsonSerializer.Deserialize<List<CachedWeChatProfile>>(
                File.ReadAllText(IndexPath));
            if (profiles is null)
            {
                return;
            }

            foreach (var profile in profiles)
            {
                if (string.IsNullOrWhiteSpace(profile.IdentityKey)
                    || string.IsNullOrWhiteSpace(profile.AccountId))
                {
                    continue;
                }

                _profiles[profile.IdentityKey] = profile;
            }
        }
        catch
        {
            // 缓存损坏不能影响窗口管理主流程。
        }
    }

    private void SaveIndex()
    {
        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(CacheRoot);
            tempPath = $"{IndexPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(
                _profiles.Values
                    .OrderBy(profile => profile.IdentityKey, StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                SerializerOptions);
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, IndexPath, overwrite: true);
            tempPath = null;
        }
        catch
        {
            // 缓存写入失败时继续使用当前内存资料。
        }
        finally
        {
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }

    private static string? CopyAvatarToCache(string identityKey, string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(CacheRoot);
            var extension = DetectImageExtension(sourcePath);
            if (extension is null)
            {
                return null;
            }

            var baseName = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(identityKey)))
                .ToLowerInvariant();
            var contentHash = ComputeFileHashPrefix(sourcePath);
            if (contentHash is null)
            {
                return null;
            }

            // Include content hash so updated avatars write to a new path without
            // colliding with WPF's OnDemand file lock on the previous avatar file.
            var destination = Path.Combine(CacheRoot, $"avatar-{baseName}-{contentHash}{extension}");

            if (Path.GetFullPath(sourcePath).Equals(
                    Path.GetFullPath(destination),
                    StringComparison.OrdinalIgnoreCase))
            {
                return IsUsableImage(destination) ? destination : null;
            }

            if (File.Exists(destination) && IsUsableImage(destination))
            {
                CleanupOlderAvatars(baseName, destination);
                return destination;
            }

            // Stage and validate once before moving into place.
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(sourcePath, temporary);
                if (!IsUsableImage(temporary)) return null;
                File.Move(temporary, destination, overwrite: true);
                CleanupOlderAvatars(baseName, destination);
                return destination;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
            }
        }
        catch
        {
            return null;
        }
    }

    private static string? ComputeFileHashPrefix(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private static void CleanupOlderAvatars(string baseName, string keepFullPath)
    {
        try
        {
            var keep = Path.GetFullPath(keepFullPath);
            foreach (var file in Directory.EnumerateFiles(CacheRoot, $"avatar-{baseName}*"))
            {
                if (Path.GetFullPath(file).Equals(keep, StringComparison.OrdinalIgnoreCase))
                    continue;
                try { File.Delete(file); }
                catch { /* Previous file may still be held by WPF until layout updates. */ }
            }
        }
        catch
        {
        }
    }

    private static void DeleteCachedAvatar(string identityKey)
    {
        try
        {
            if (!Directory.Exists(CacheRoot))
            {
                return;
            }

            var baseName = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(identityKey)))
                .ToLowerInvariant();
            foreach (var file in Directory.EnumerateFiles(
                         CacheRoot,
                         $"avatar-{baseName}*"))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // 图片可能正在被 WPF 解码；下一次覆盖即可。
                }
            }
        }
        catch
        {
        }
    }

    private static bool IsUsableImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        if (DetectImageExtension(path) is null) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return false;
            var frame = decoder.Frames[0];
            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0
                || (long)frame.PixelWidth * frame.PixelHeight > 16_000_000) return false;
            // Force the decoder to read all pixel data, not only image headers.
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var stride = checked(frame.PixelWidth * 4);
            var pixels = new byte[checked(stride * frame.PixelHeight)];
            converted.CopyPixels(pixels, stride, 0);
            return true;
        }
        catch { return false; }
    }

    private static string? DetectImageExtension(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[12];
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var read = stream.Read(header);
            if (read >= 3
                && header[0] == 0xFF
                && header[1] == 0xD8
                && header[2] == 0xFF)
            {
                return ".jpg";
            }

            if (read >= 8
                && header[..8].SequenceEqual(
                    new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            {
                return ".png";
            }

            if (read >= 6
                && (header[..6].SequenceEqual("GIF87a"u8)
                    || header[..6].SequenceEqual("GIF89a"u8)))
            {
                return ".gif";
            }

            return null;
        }
        catch
        {
            return null;
        }
    }
}
