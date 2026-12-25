using Jellyfin.Plugin.DiscordRpc.Services;
using Xunit;

namespace Jellyfin.Plugin.DiscordRpc.Tests;

public class DiscordOAuthClientTests
{
    [Fact]
    public void GeneratePkcePair_ProducesValidS256Pair()
    {
        var (verifier, challenge) = DiscordOAuthClient.GeneratePkcePair();
        Assert.True(verifier.Length >= 43);
        Assert.DoesNotContain('=', verifier);
        Assert.DoesNotContain('+', verifier);
        Assert.DoesNotContain('/', verifier);
        Assert.Equal(DiscordOAuthClient.Sha256Base64Url(verifier), challenge);
    }

    [Fact]
    public void BuildAuthorizeUrl_ContainsPkceAndRequiredScopes()
    {
        var url = DiscordOAuthClient.BuildAuthorizeUrl(
            "1234567890123456789",
            "http://localhost:8096/DiscordRpc/OAuth/Callback",
            "state123",
            "challenge456");

        Assert.StartsWith("https://discord.com/oauth2/authorize?", url);
        Assert.Contains("client_id=1234567890123456789", url);
        Assert.Contains("response_type=code", url);
        Assert.Contains("redirect_uri=http%3A%2F%2Flocalhost%3A8096%2FDiscordRpc%2FOAuth%2FCallback", url);
        Assert.Contains("scope=openid%20sdk.social_layer_presence", url);
        Assert.Contains("state=state123", url);
        Assert.Contains("code_challenge_method=S256", url);
        Assert.Contains("code_challenge=challenge456", url);
    }

    [Fact]
    public void ParseTokenResponse_ValidBearerResponseSucceeds()
    {
        const long nowMs = 1_798_000_000_000;
        const string json = """
            {
                "token_type": "Bearer",
                "access_token": "abc_access",
                "expires_in": 3600,
                "refresh_token": "xyz_refresh",
                "scope": "openid sdk.social_layer_presence"
            }
            """;

        var result = DiscordOAuthClient.ParseTokenResponse(json, "1234567890123456789", null, nowMs);
        Assert.True(result.Ok);
        Assert.Equal("abc_access", result.AccessToken);
        Assert.Equal("xyz_refresh", result.RefreshToken);
        Assert.Equal(nowMs + 3_600_000, result.ExpiresAtMs);
        Assert.Equal("1234567890123456789", result.ClientId);
    }

    [Fact]
    public void ParseTokenResponse_PreservesPreviousRefreshTokenWhenOmitted()
    {
        const string json = """
            {
                "token_type": "Bearer",
                "access_token": "new_access",
                "scope": "openid sdk.social_layer_presence"
            }
            """;

        var result = DiscordOAuthClient.ParseTokenResponse(json, "1234567890123456789", "old_refresh", 1_000);
        Assert.True(result.Ok);
        Assert.Equal("old_refresh", result.RefreshToken);
        Assert.Equal(1_000 + (DiscordOAuthClient.DefaultExpirySeconds * 1_000), result.ExpiresAtMs);
    }

    [Fact]
    public void ParseTokenResponse_RejectsMissingPresenceScope()
    {
        const string json = """
            {
                "token_type": "Bearer",
                "access_token": "abc_access",
                "scope": "openid"
            }
            """;

        var result = DiscordOAuthClient.ParseTokenResponse(json, "1234567890123456789", null, 0);
        Assert.False(result.Ok);
        Assert.Contains("sdk.social_layer_presence", result.Error);
    }

    [Fact]
    public void ParseTokenResponse_RejectsNonBearerTokenType()
    {
        const string json = """
            {
                "token_type": "Basic",
                "access_token": "abc_access",
                "scope": "openid sdk.social_layer_presence"
            }
            """;

        var result = DiscordOAuthClient.ParseTokenResponse(json, "1234567890123456789", null, 0);
        Assert.False(result.Ok);
    }

    [Fact]
    public void OAuthUserAgent_IncludesAssemblyVersion()
    {
        var version = typeof(DiscordOAuthClient).Assembly.GetName().Version?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.Equal($"DiscordBot (https://github.com/ZiadSenior/JellyCord, {version})", DiscordOAuthClient.OAuthUserAgent);
        Assert.Contains("2.1.1.0", DiscordOAuthClient.OAuthUserAgent);
    }
}
