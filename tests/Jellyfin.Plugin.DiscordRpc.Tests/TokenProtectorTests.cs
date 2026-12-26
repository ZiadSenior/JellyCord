using System.Security.Cryptography;
using Jellyfin.Plugin.DiscordRpc.Services;
using Xunit;

namespace Jellyfin.Plugin.DiscordRpc.Tests;

public class TokenProtectorTests
{
    private static byte[] MakeKey(byte seed)
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(seed + i);
        }

        return key;
    }

    [Theory]
    [InlineData("simple-oauth-token-12345")]
    [InlineData("unicode-токен-🔑-مرحبا-日本語")]
    public void RoundTrip_ProtectAndUnprotect_RestoresOriginal(string token)
    {
        var protector = new TokenProtector(MakeKey(1));

        var protectedVal = protector.Protect(token);

        Assert.True(TokenProtector.IsProtected(protectedVal));
        Assert.StartsWith(TokenProtector.Prefix, protectedVal);
        Assert.NotEqual(token, protectedVal);

        var restored = protector.Unprotect(protectedVal, out var failed);
        Assert.False(failed);
        Assert.Equal(token, restored);
    }

    [Fact]
    public void Protect_UsesRandomNoncePerCall()
    {
        var protector = new TokenProtector(MakeKey(7));
        const string token = "same-access-token";

        var first = protector.Protect(token);
        var second = protector.Protect(token);

        Assert.NotEqual(first, second);
        Assert.Equal(token, protector.Unprotect(first));
        Assert.Equal(token, protector.Unprotect(second));
    }

    [Fact]
    public void Protect_IsIdempotent()
    {
        var protector = new TokenProtector(MakeKey(11));
        const string token = "idempotent-token";

        var once = protector.Protect(token);
        var twice = protector.Protect(once);

        Assert.Equal(once, twice);
        Assert.Equal(token, protector.Unprotect(twice, out var failed));
        Assert.False(failed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NullOrEmpty_ReturnsEmptyWithoutFailure(string? value)
    {
        var protector = new TokenProtector(MakeKey(3));

        Assert.Equal(string.Empty, protector.Protect(value));
        var restored = protector.Unprotect(value, out var failed);
        Assert.False(failed);
        Assert.Equal(string.Empty, restored);
    }

    [Fact]
    public void Unprotect_LegacyPlaintext_PassesThrough()
    {
        var protector = new TokenProtector(MakeKey(5));

        var restored = protector.Unprotect("raw-legacy-token", out var failed);

        Assert.False(failed);
        Assert.Equal("raw-legacy-token", restored);
    }

    [Fact]
    public void Unprotect_WrongKey_FailsSafely()
    {
        var protectorA = new TokenProtector(MakeKey(1));
        var protectorB = new TokenProtector(MakeKey(99));

        var ciphertext = protectorA.Protect("secret-token");
        var restored = protectorB.Unprotect(ciphertext, out var failed);

        Assert.True(failed);
        Assert.Equal(string.Empty, restored);
    }

    [Theory]
    [InlineData("enc:v1:not-valid-base64!!!")]
    [InlineData("enc:v1:")]
    [InlineData("enc:v1:AQIDBA==")]
    public void Unprotect_CorruptOrTruncated_FailsSafely(string badValue)
    {
        var protector = new TokenProtector(MakeKey(13));

        var restored = protector.Unprotect(badValue, out var failed);

        Assert.True(failed);
        Assert.Equal(string.Empty, restored);
    }

    [Fact]
    public void Unprotect_TamperedCiphertext_FailsSafely()
    {
        var protector = new TokenProtector(MakeKey(21));
        var protectedVal = protector.Protect("tamper-check-token");
        var raw = Convert.FromBase64String(protectedVal[TokenProtector.Prefix.Length..]);
        raw[^1] ^= 0xFF;
        var tampered = TokenProtector.Prefix + Convert.ToBase64String(raw);

        var restored = protector.Unprotect(tampered, out var failed);

        Assert.True(failed);
        Assert.Equal(string.Empty, restored);
    }

    [Fact]
    public void KeyFile_PersistsAcrossInstances()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "jellycord-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var keyPath = Path.Combine(tempDir, "jellycord.key");
            var instanceA = new TokenProtector(keyPath);
            Assert.True(File.Exists(keyPath));

            var ciphertext = instanceA.Protect("persisted-oauth-token");

            var instanceB = new TokenProtector(keyPath);
            var restored = instanceB.Unprotect(ciphertext, out var failed);

            Assert.False(failed);
            Assert.Equal("persisted-oauth-token", restored);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void KeyFile_CorruptKey_RegeneratesValidKey()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "jellycord-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            var keyPath = Path.Combine(tempDir, "jellycord.key");
            File.WriteAllText(keyPath, "not-a-valid-key");

            var protector = new TokenProtector(keyPath);
            var ciphertext = protector.Protect("recovered-token");

            Assert.Equal("recovered-token", protector.Unprotect(ciphertext, out var failed));
            Assert.False(failed);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Constructor_InvalidKeyLength_Throws()
    {
        Assert.Throws<ArgumentException>(() => new TokenProtector(RandomNumberGenerator.GetBytes(16)));
    }
}
