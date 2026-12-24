using System.Collections.Concurrent;

namespace Jellyfin.Plugin.DiscordRpc.Services;

public sealed class DiscordArtworkResolver
{
    private static readonly TimeSpan SuccessTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(5);

    private readonly DiscordApiClient _apiClient;
    private readonly ConcurrentDictionary<(string AppId, string Url), CacheEntry> _cache = new();

    public DiscordArtworkResolver(DiscordApiClient apiClient)
    {
        _apiClient = apiClient;
    }

    public async Task<string?> ResolveAsync(
        string appId,
        string token,
        string? imageUrl,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(appId) ||
            string.IsNullOrWhiteSpace(token) ||
            string.IsNullOrWhiteSpace(imageUrl))
        {
            return null;
        }

        var key = (appId, imageUrl);
        var now = DateTimeOffset.UtcNow;
        if (_cache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
        {
            return cached.AssetPath;
        }

        var resolved = await _apiClient.ResolveExternalAssetAsync(appId, token, imageUrl, cancellationToken)
            .ConfigureAwait(false);

        _cache[key] = new CacheEntry(
            resolved,
            now + (resolved is null ? FailureTtl : SuccessTtl));

        // Keep cache bounded
        if (_cache.Count > 512)
        {
            foreach (var kv in _cache)
            {
                if (kv.Value.ExpiresAt <= now)
                {
                    _cache.TryRemove(kv.Key, out _);
                }
            }
        }

        return resolved;
    }

    public void Clear() => _cache.Clear();

    private sealed record CacheEntry(string? AssetPath, DateTimeOffset ExpiresAt);
}
