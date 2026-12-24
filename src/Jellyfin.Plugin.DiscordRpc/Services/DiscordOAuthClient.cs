using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordRpc.Services;

public sealed record PendingOAuthSession(
    Guid UserId,
    string ClientId,
    string CodeVerifier,
    string RedirectUri,
    string ReturnUrl,
    DateTimeOffset ExpiresAtUtc);

public sealed record OAuthTokenResult(
    bool Ok,
    string AccessToken,
    string RefreshToken,
    long ExpiresAtMs,
    string ClientId,
    string? Error);

/// <summary>
/// Official Discord Social SDK OAuth2 (PKCE S256) client.
/// Requests "openid sdk.social_layer_presence" so no client secret or user token is required.
/// </summary>
public sealed class DiscordOAuthClient
{
    public const string AuthorizeUrl = "https://discord.com/oauth2/authorize";
    public const string TokenUrl = "https://discord.com/api/v10/oauth2/token";
    public const string RequiredScopes = "openid sdk.social_layer_presence";
    public static readonly string OAuthUserAgent =
        $"DiscordBot (https://github.com/ZiadSenior/JellyCord, {typeof(DiscordOAuthClient).Assembly.GetName().Version?.ToString() ?? "2.1.0.0"})";
    public const long DefaultExpirySeconds = 604_800; // 7 days

    private static readonly TimeSpan SessionTtl = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DiscordOAuthClient> _logger;
    private readonly ConcurrentDictionary<string, PendingOAuthSession> _pending = new(StringComparer.Ordinal);

    public DiscordOAuthClient(IHttpClientFactory httpClientFactory, ILogger<DiscordOAuthClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public (string AuthorizeUrl, string RedirectUri) CreateSession(
        Guid userId,
        string clientId,
        string redirectUri,
        string returnUrl)
    {
        PruneExpired();
        var (verifier, challenge) = GeneratePkcePair();
        var state = GenerateState();
        _pending[state] = new PendingOAuthSession(
            userId,
            clientId.Trim(),
            verifier,
            redirectUri.Trim(),
            returnUrl,
            DateTimeOffset.UtcNow + SessionTtl);

        var url = BuildAuthorizeUrl(clientId.Trim(), redirectUri.Trim(), state, challenge);
        return (url, redirectUri.Trim());
    }

    public PendingOAuthSession? ConsumeSession(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return null;
        }

        if (!_pending.TryRemove(state, out var session))
        {
            return null;
        }

        return session.ExpiresAtUtc >= DateTimeOffset.UtcNow ? session : null;
    }

    public Task<OAuthTokenResult> ExchangeCodeAsync(
        string clientId,
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
        };
        return RequestTokenAsync(clientId, form, previousRefreshToken: null, cancellationToken);
    }

    public Task<OAuthTokenResult> RefreshTokenAsync(
        string clientId,
        string refreshToken,
        CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        };
        return RequestTokenAsync(clientId, form, previousRefreshToken: refreshToken, cancellationToken);
    }

    private async Task<OAuthTokenResult> RequestTokenAsync(
        string clientId,
        Dictionary<string, string> formFields,
        string? previousRefreshToken,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            using var req = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
            {
                Content = new FormUrlEncodedContent(formFields),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", OAuthUserAgent);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
            {
                return ParseTokenResponse(body, clientId, previousRefreshToken, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }

            var errCode = TryReadJsonString(body, "error");
            var errDesc = TryReadJsonString(body, "error_description");
            _logger.LogWarning(
                "Discord OAuth2 token endpoint returned HTTP {StatusCode} (error={Error}, desc={Desc})",
                (int)resp.StatusCode,
                errCode,
                errDesc);

            if ((int)resp.StatusCode == 400 && string.Equals(errCode, "invalid_grant", StringComparison.Ordinal))
            {
                return Fail(clientId, "Discord authorization expired or was revoked. Please sign in again.");
            }

            if ((int)resp.StatusCode is 401 or 403)
            {
                return Fail(
                    clientId,
                    $"Discord rejected the OAuth2 request (HTTP {(int)resp.StatusCode}). Verify Public Client is enabled and the Application ID is correct.");
            }

            return Fail(clientId, $"Discord OAuth2 failed: {errDesc ?? errCode ?? $"HTTP {(int)resp.StatusCode}"}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Discord OAuth2 token request failed");
            return Fail(clientId, "Could not reach Discord OAuth2 endpoint.");
        }
    }

    public static (string Verifier, string Challenge) GeneratePkcePair()
    {
        var bytes = RandomNumberGenerator.GetBytes(64);
        var verifier = Base64UrlEncode(bytes);
        var challenge = Sha256Base64Url(verifier);
        return (verifier, challenge);
    }

    public static string Sha256Base64Url(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Base64UrlEncode(hash);
    }

    public static string GenerateState() => Base64UrlEncode(RandomNumberGenerator.GetBytes(24));

    public static string BuildAuthorizeUrl(
        string clientId,
        string redirectUri,
        string state,
        string codeChallenge,
        string scopes = RequiredScopes)
    {
        static string Enc(string v) => Uri.EscapeDataString(v);
        return $"{AuthorizeUrl}?client_id={Enc(clientId)}" +
               "&response_type=code" +
               $"&redirect_uri={Enc(redirectUri)}" +
               $"&scope={Enc(scopes)}" +
               $"&state={Enc(state)}" +
               "&code_challenge_method=S256" +
               $"&code_challenge={Enc(codeChallenge)}";
    }

    public static OAuthTokenResult ParseTokenResponse(
        string body,
        string clientId,
        string? previousRefreshToken,
        long nowMs)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return Fail(clientId, "Invalid OAuth2 token response from Discord.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail(clientId, "Invalid OAuth2 token response from Discord.");
            }

            var tokenType = GetString(root, "token_type");
            if (!string.Equals(tokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(clientId, "Unexpected OAuth2 token type from Discord.");
            }

            var accessToken = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return Fail(clientId, "Missing access_token in Discord OAuth2 response.");
            }

            var scope = GetString(root, "scope") ?? RequiredScopes;
            var granted = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var required = RequiredScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!required.All(r => granted.Contains(r, StringComparer.Ordinal)))
            {
                return Fail(
                    clientId,
                    "Discord did not grant sdk.social_layer_presence. Enable Discord Social SDK in your Discord Developer Portal app.");
            }

            var refreshToken = root.TryGetProperty("refresh_token", out _)
                ? GetString(root, "refresh_token") ?? string.Empty
                : previousRefreshToken ?? string.Empty;

            var expiresInSec = root.TryGetProperty("expires_in", out var expEl) &&
                               expEl.ValueKind == JsonValueKind.Number &&
                               expEl.TryGetInt64(out var parsedExp) &&
                               parsedExp > 0
                ? parsedExp
                : DefaultExpirySeconds;

            return new OAuthTokenResult(
                Ok: true,
                AccessToken: accessToken,
                RefreshToken: refreshToken,
                ExpiresAtMs: nowMs + (expiresInSec * 1_000L),
                ClientId: clientId,
                Error: null);
        }
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _pending)
        {
            if (kv.Value.ExpiresAtUtc < now)
            {
                _pending.TryRemove(kv.Key, out _);
            }
        }
    }

    private static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string? TryReadJsonString(string body, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? GetString(doc.RootElement, name) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static OAuthTokenResult Fail(string clientId, string error) =>
        new(false, string.Empty, string.Empty, 0, clientId, error);
}
