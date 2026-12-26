using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

[assembly: InternalsVisibleTo("Jellyfin.Plugin.DiscordRpc.Tests")]

namespace Jellyfin.Plugin.DiscordRpc.Services;

/// <summary>
/// Encrypts and decrypts Discord OAuth tokens at rest using AES-256-GCM
/// with a per-server random key stored in Jellyfin's persistent data directory.
/// </summary>
public sealed class TokenProtector
{
    public const string Prefix = "enc:v1:";

    private const int KeySizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    private readonly byte[] _key;

    public TokenProtector(string keyFilePath)
    {
        if (string.IsNullOrWhiteSpace(keyFilePath))
        {
            throw new ArgumentException("Key file path must not be empty.", nameof(keyFilePath));
        }

        _key = LoadOrCreateKey(keyFilePath);
    }

    internal TokenProtector(byte[] key)
    {
        if (key is null || key.Length != KeySizeBytes)
        {
            throw new ArgumentException($"Key must be exactly {KeySizeBytes} bytes.", nameof(key));
        }

        _key = (byte[])key.Clone();
    }

    public static bool IsProtected(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        if (IsProtected(plaintext))
        {
            return plaintext;
        }

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var payload = new byte[NonceSizeBytes + TagSizeBytes + plainBytes.Length];
        var nonce = payload.AsSpan(0, NonceSizeBytes);
        var tag = payload.AsSpan(NonceSizeBytes, TagSizeBytes);
        var cipher = payload.AsSpan(NonceSizeBytes + TagSizeBytes);

        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(_key, TagSizeBytes);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        return Prefix + Convert.ToBase64String(payload);
    }

    public string Unprotect(string? stored, out bool failed)
    {
        failed = false;
        if (string.IsNullOrEmpty(stored))
        {
            return string.Empty;
        }

        if (!IsProtected(stored))
        {
            return stored;
        }

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(stored[Prefix.Length..]);
        }
        catch (FormatException)
        {
            failed = true;
            return string.Empty;
        }

        if (payload.Length < NonceSizeBytes + TagSizeBytes)
        {
            failed = true;
            return string.Empty;
        }

        var nonce = payload.AsSpan(0, NonceSizeBytes);
        var tag = payload.AsSpan(NonceSizeBytes, TagSizeBytes);
        var cipher = payload.AsSpan(NonceSizeBytes + TagSizeBytes);
        var plainBytes = new byte[cipher.Length];

        try
        {
            using var aes = new AesGcm(_key, TagSizeBytes);
            aes.Decrypt(nonce, cipher, tag, plainBytes);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (CryptographicException)
        {
            failed = true;
            return string.Empty;
        }
    }

    public string Unprotect(string? stored) => Unprotect(stored, out _);

    private static byte[] LoadOrCreateKey(string keyFilePath)
    {
        if (TryReadKey(keyFilePath, out var existing))
        {
            return existing;
        }

        var dir = Path.GetDirectoryName(keyFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var newKey = RandomNumberGenerator.GetBytes(KeySizeBytes);
        var encoded = Encoding.ASCII.GetBytes(Convert.ToBase64String(newKey));

        try
        {
            using var fs = new FileStream(keyFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            fs.Write(encoded, 0, encoded.Length);
            fs.Flush(flushToDisk: true);
            TryRestrictPermissions(keyFilePath);
            return newKey;
        }
        catch (IOException)
        {
            // Another thread/process may have created the key concurrently; try reading it first.
            if (TryReadKey(keyFilePath, out var concurrentKey))
            {
                return concurrentKey;
            }

            // Existing file is unreadable or corrupt; overwrite atomically.
            var tmpPath = keyFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmpPath, encoded);
            TryRestrictPermissions(tmpPath);
            File.Move(tmpPath, keyFilePath, overwrite: true);
            TryRestrictPermissions(keyFilePath);
            return newKey;
        }
    }

    private static bool TryReadKey(string keyFilePath, out byte[] key)
    {
        key = Array.Empty<byte>();
        try
        {
            if (!File.Exists(keyFilePath))
            {
                return false;
            }

            var text = File.ReadAllText(keyFilePath, Encoding.ASCII).Trim();
            var bytes = Convert.FromBase64String(text);
            if (bytes.Length != KeySizeBytes)
            {
                return false;
            }

            key = bytes;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return false;
        }
    }

    private static void TryRestrictPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
    }
}
