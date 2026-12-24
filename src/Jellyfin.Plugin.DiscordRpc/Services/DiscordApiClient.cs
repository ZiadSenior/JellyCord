using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordRpc.Services;

public sealed class DiscordApiClient
{
    public const string BrowserUserAgent =
        "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DiscordApiClient> _logger;

    public DiscordApiClient(IHttpClientFactory httpClientFactory, ILogger<DiscordApiClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<(bool Ok, string DisplayName, string? Error)> ValidateTokenAsync(
        string token,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://discord.com/api/v10/users/@me");
            req.Headers.TryAddWithoutValidation("Authorization", token);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);

            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Discord /users/@me returned HTTP {StatusCode}", (int)resp.StatusCode);
                return (false, string.Empty, $"Discord rejected token (HTTP {(int)resp.StatusCode}).");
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
            _logger.LogWarning(ex, "Failed to validate Discord token");
            return (false, string.Empty, "Could not reach Discord to validate token.");
        }
    }

    public async Task<string?> ResolveExternalAssetAsync(
        string appId,
        string token,
        string imageUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);

            var endpoint = $"https://discord.com/api/v10/applications/{Uri.EscapeDataString(appId)}/external-assets";
            var payload = JsonSerializer.Serialize(new { urls = new[] { imageUrl } });

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("Authorization", token);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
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
}
