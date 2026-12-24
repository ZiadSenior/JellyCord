using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordRpc.Services;

public sealed class DiscordApiClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DiscordApiClient> _logger;

    public DiscordApiClient(IHttpClientFactory httpClientFactory, ILogger<DiscordApiClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<(bool Ok, string DisplayName, string? Error)> FetchCurrentUserAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://discord.com/api/v10/users/@me");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.TryAddWithoutValidation("User-Agent", DiscordOAuthClient.OAuthUserAgent);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Discord /users/@me returned HTTP {StatusCode}", (int)resp.StatusCode);
                return (false, string.Empty, $"Discord rejected authorization (HTTP {(int)resp.StatusCode}).");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
            {
                return (false, string.Empty, "Unexpected response from Discord.");
            }

            var username = root.TryGetProperty("username", out var uEl) && uEl.ValueKind == JsonValueKind.String
                ? uEl.GetString() ?? idEl.GetString() ?? "Unknown"
                : idEl.GetString() ?? "Unknown";

            var globalName = root.TryGetProperty("global_name", out var gEl) && gEl.ValueKind == JsonValueKind.String
                ? gEl.GetString() ?? string.Empty
                : string.Empty;

            var display = !string.IsNullOrWhiteSpace(globalName) &&
                          !string.Equals(globalName, username, StringComparison.OrdinalIgnoreCase)
                ? $"{globalName} (@{username})"
                : $"@{username}";

            return (true, display, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch Discord current user");
            return (false, string.Empty, "Could not reach Discord API.");
        }
    }

    public static bool IsAcceptableImageContentType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return true;
        }

        var mt = mediaType.Trim();
        return mt.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(mt, "application/octet-stream", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string?> ResolveExternalAssetAsync(
        string appId,
        string accessToken,
        string imageUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await IsReachableImageUrlAsync(imageUrl, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);

            var endpoint = $"https://discord.com/api/v10/applications/{Uri.EscapeDataString(appId)}/external-assets";
            var payload = JsonSerializer.Serialize(new { urls = new[] { imageUrl } });

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.TryAddWithoutValidation("User-Agent", DiscordOAuthClient.OAuthUserAgent);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Discord external-assets returned HTTP {StatusCode} for {Url}", (int)resp.StatusCode, imageUrl);
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            var first = doc.RootElement[0];
            if (!first.TryGetProperty("external_asset_path", out var pathEl) || pathEl.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var path = pathEl.GetString();
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            return path.StartsWith("mp:", StringComparison.Ordinal) ? path : $"mp:{path}";
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve Discord external asset for {Url}", imageUrl);
            return null;
        }
    }

    private async Task<bool> IsReachableImageUrlAsync(string imageUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);

            using var headReq = new HttpRequestMessage(HttpMethod.Head, imageUrl);
            using var headResp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var resp = headResp;
            HttpResponseMessage? getResp = null;
            if (headResp.StatusCode is System.Net.HttpStatusCode.MethodNotAllowed or System.Net.HttpStatusCode.NotImplemented)
            {
                using var getReq = new HttpRequestMessage(HttpMethod.Get, imageUrl);
                getResp = await client.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                resp = getResp;
            }

            try
            {
                var contentType = resp.Content.Headers.ContentType?.MediaType;
                if (!resp.IsSuccessStatusCode || !IsAcceptableImageContentType(contentType))
                {
                    _logger.LogWarning(
                        "Skipping unreachable artwork URL (HTTP {StatusCode}, content-type={ContentType}): {Url}",
                        (int)resp.StatusCode,
                        contentType ?? "none",
                        imageUrl);
                    return false;
                }

                return true;
            }
            finally
            {
                getResp?.Dispose();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Skipping unreachable artwork URL: {Url}", imageUrl);
            return false;
        }
    }
}
