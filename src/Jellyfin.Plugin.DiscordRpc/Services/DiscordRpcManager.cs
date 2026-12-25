using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.DiscordRpc.Configuration;
using Jellyfin.Plugin.DiscordRpc.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordRpc.Services;

public sealed class DiscordRpcManager
{
    private const string TestSessionId = "__discord_rpc_test__";
    private const long ExpiryBufferMs = 5L * 60_000L;
    private static readonly TimeSpan StaleSessionAge = TimeSpan.FromMinutes(3);

    private readonly DiscordOAuthClient _oauthClient;
    private readonly DiscordArtworkResolver _artworkResolver;
    private readonly ILogger<DiscordRpcManager> _logger;
    private readonly ConcurrentDictionary<Guid, DiscordGatewaySession> _gateways = new();
    private readonly ConcurrentDictionary<Guid, object> _userLocks = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _refreshLocks = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _presenceLocks = new();
    private readonly ConcurrentDictionary<Guid, Dictionary<string, PlaybackSnapshot>> _sessions = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _testTimers = new();
    private readonly ConcurrentDictionary<Guid, JsonObject?> _lastSentActivities = new();

    public DiscordRpcManager(
        DiscordOAuthClient oauthClient,
        DiscordArtworkResolver artworkResolver,
        ILogger<DiscordRpcManager> logger)
    {
        _oauthClient = oauthClient;
        _artworkResolver = artworkResolver;
        _logger = logger;
    }

    public string GetStatus(Guid userId)
    {
        var cfg = Plugin.Instance?.GetUserConfigSnapshot(userId);
        if (cfg is null || string.IsNullOrEmpty(cfg.AccessToken))
        {
            return "Not linked";
        }

        if (!cfg.Enabled)
        {
            return "Disabled";
        }

        return _gateways.TryGetValue(userId, out var gw) ? gw.Status : "Idle";
    }

    public void UpdateSession(Guid userId, PlaybackSnapshot snapshot)
    {
        if (userId == Guid.Empty || string.IsNullOrEmpty(snapshot.SessionId))
        {
            return;
        }

        if (snapshot.SessionId != TestSessionId)
        {
            CancelTestTimer(userId);
            RemoveSessionInternal(userId, TestSessionId);
        }

        var userLock = _userLocks.GetOrAdd(userId, _ => new object());
        lock (userLock)
        {
            var dict = _sessions.GetOrAdd(userId, _ => new Dictionary<string, PlaybackSnapshot>(StringComparer.Ordinal));
            dict[snapshot.SessionId] = snapshot;
        }

        _ = RefreshUserPresenceAsync(userId);
    }

    public void RemoveSession(Guid userId, string sessionId)
    {
        if (userId == Guid.Empty || string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        RemoveSessionInternal(userId, sessionId);
        _ = RefreshUserPresenceAsync(userId);
    }

    public void PruneStaleSessions()
    {
        var cutoff = DateTimeOffset.UtcNow - StaleSessionAge;
        foreach (var (userId, dict) in _sessions)
        {
            var changed = false;
            var userLock = _userLocks.GetOrAdd(userId, _ => new object());
            lock (userLock)
            {
                var stale = dict.Where(kv => kv.Key != TestSessionId && kv.Value.UpdatedAtUtc < cutoff)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var sid in stale)
                {
                    dict.Remove(sid);
                    changed = true;
                }
            }

            if (changed)
            {
                _ = RefreshUserPresenceAsync(userId);
            }
        }
    }

    public Task SendTestPresenceAsync(Guid userId)
    {
        var global = Plugin.Instance?.ReadConfigSnapshot();
        var userCfg = global?.Users.FirstOrDefault(u => u.UserId == userId);
        if (userCfg is null || string.IsNullOrEmpty(userCfg.AccessToken))
        {
            return Task.CompletedTask;
        }

        var appName = string.IsNullOrWhiteSpace(global?.DefaultAppName) ? "Jellyfin" : global!.DefaultAppName;
        var testSnap = new PlaybackSnapshot
        {
            IsActive = true,
            Kind = MediaKind.Movie,
            Title = $"{appName} (Test Presence)",
            ClientName = "Web Dashboard",
            SessionId = TestSessionId,
            PositionMs = 0,
            DurationMs = 30_000,
            IsPaused = false,
            IsLive = false,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        _logger.LogInformation("Starting 30s Discord RPC test presence for user {UserId}", userId);
        _lastSentActivities.TryRemove(userId, out _);
        UpdateSession(userId, testSnap);

        CancelTestTimer(userId);
        var cts = new CancellationTokenSource();
        _testTimers[userId] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false);
                RemoveSession(userId, TestSessionId);
            }
            catch (OperationCanceledException)
            {
            }
        });

        return Task.CompletedTask;
    }

    public async Task<string?> EnsureFreshAccessTokenAsync(Guid userId, bool forceRefresh, CancellationToken cancellationToken)
    {
        var sem = _refreshLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var plugin = Plugin.Instance;
            var global = plugin?.ReadConfigSnapshot();
            var userCfg = global?.Users.FirstOrDefault(u => u.UserId == userId);
            if (plugin is null || global is null || userCfg is null)
            {
                return null;
            }

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var notExpiring = !string.IsNullOrEmpty(userCfg.AccessToken) &&
                              (userCfg.TokenExpiresAtMs == 0 || userCfg.TokenExpiresAtMs > nowMs + ExpiryBufferMs);
            if (!forceRefresh && notExpiring)
            {
                return userCfg.AccessToken;
            }

            if (string.IsNullOrEmpty(userCfg.RefreshToken))
            {
                return notExpiring ? userCfg.AccessToken : null;
            }

            var clientId = ResolveClientId(global, userCfg);
            var refreshed = await _oauthClient.RefreshTokenAsync(clientId, userCfg.RefreshToken, cancellationToken)
                .ConfigureAwait(false);
            if (!refreshed.Ok || string.IsNullOrEmpty(refreshed.AccessToken))
            {
                _logger.LogWarning("OAuth2 refresh failed for user {UserId}: {Error}", userId, refreshed.Error);
                return null;
            }

            plugin.UpdateConfig(cfg =>
            {
                var u = Plugin.GetOrCreateUser(cfg, userId);
                u.AccessToken = refreshed.AccessToken;
                u.RefreshToken = refreshed.RefreshToken;
                u.TokenExpiresAtMs = refreshed.ExpiresAtMs;
                u.OAuthClientId = refreshed.ClientId;
                return u;
            });

            if (_gateways.TryGetValue(userId, out var gw))
            {
                gw.UpdateConfig(refreshed.AccessToken, userCfg.Enabled);
            }

            _logger.LogInformation("Refreshed Discord OAuth2 token for user {UserId}", userId);
            return refreshed.AccessToken;
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task ReloadUserAsync(Guid userId)
    {
        var cfg = Plugin.Instance?.GetUserConfigSnapshot(userId);
        if (cfg is null || string.IsNullOrEmpty(cfg.AccessToken))
        {
            await DisconnectUserAsync(userId).ConfigureAwait(false);
            return;
        }

        var gw = _gateways.GetOrAdd(
            userId,
            id => new DiscordGatewaySession(
                id,
                cfg.AccessToken,
                cfg.Enabled,
                ct => EnsureFreshAccessTokenAsync(id, forceRefresh: true, ct),
                _logger));
        gw.UpdateConfig(cfg.AccessToken, cfg.Enabled);
        _lastSentActivities.TryRemove(userId, out _);
        await RefreshUserPresenceAsync(userId).ConfigureAwait(false);
    }

    public async Task ReloadAllUsersAsync()
    {
        var global = Plugin.Instance?.ReadConfigSnapshot();
        if (global is null)
        {
            return;
        }

        foreach (var u in global.Users)
        {
            await ReloadUserAsync(u.UserId).ConfigureAwait(false);
        }
    }

    public async Task DisconnectUserAsync(Guid userId)
    {
        CancelTestTimer(userId);
        _sessions.TryRemove(userId, out _);
        _lastSentActivities.TryRemove(userId, out _);
        if (_gateways.TryRemove(userId, out var gw))
        {
            await gw.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task ShutdownAllAsync()
    {
        foreach (var (_, cts) in _testTimers)
        {
            cts.Cancel();
            cts.Dispose();
        }

        _testTimers.Clear();
        var all = _gateways.Values.ToList();
        _gateways.Clear();
        _sessions.Clear();
        _lastSentActivities.Clear();
        foreach (var gw in all)
        {
            await gw.DisposeAsync().ConfigureAwait(false);
        }

        _userLocks.Clear();
        _refreshLocks.Clear();
        _presenceLocks.Clear();
    }

    private static string ResolveClientId(PluginConfiguration global, UserDiscordConfig userCfg)
    {
        if (!string.IsNullOrWhiteSpace(userCfg.OAuthClientId) && DiscordPresenceFormatter.IsValidAppId(userCfg.OAuthClientId))
        {
            return userCfg.OAuthClientId.Trim();
        }

        if (DiscordPresenceFormatter.IsValidAppId(userCfg.CustomApplicationId))
        {
            return userCfg.CustomApplicationId.Trim();
        }

        return DiscordPresenceFormatter.IsValidAppId(global.DefaultApplicationId)
            ? global.DefaultApplicationId.Trim()
            : string.Empty;
    }

    private void RemoveSessionInternal(Guid userId, string sessionId)
    {
        if (!_sessions.TryGetValue(userId, out var dict))
        {
            return;
        }

        var userLock = _userLocks.GetOrAdd(userId, _ => new object());
        lock (userLock)
        {
            dict.Remove(sessionId);
        }
    }

    private void CancelTestTimer(Guid userId)
    {
        if (_testTimers.TryRemove(userId, out var old))
        {
            old.Cancel();
            old.Dispose();
        }
    }

    private async Task RefreshUserPresenceAsync(Guid userId)
    {
        var sem = _presenceLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync().ConfigureAwait(false);
        try
        {
            var global = Plugin.Instance?.ReadConfigSnapshot();
            var userCfg = global?.Users.FirstOrDefault(u => u.UserId == userId);
            if (global is null || userCfg is null || string.IsNullOrEmpty(userCfg.AccessToken) || !userCfg.Enabled)
            {
                _lastSentActivities.TryRemove(userId, out _);
                if (_gateways.TryGetValue(userId, out var existing))
                {
                    existing.UpdateConfig(userCfg?.AccessToken ?? string.Empty, userCfg?.Enabled ?? false);
                    existing.SetActivity(null);
                }

                return;
            }

            PlaybackSnapshot? active = PickBestSession(userId, userCfg);
            if (active is null)
            {
                _lastSentActivities.TryRemove(userId, out _);
                if (_gateways.TryGetValue(userId, out var existing))
                {
                    existing.SetActivity(null);
                }

                return;
            }

            var accessToken = await EnsureFreshAccessTokenAsync(userId, forceRefresh: false, CancellationToken.None)
                .ConfigureAwait(false);
            if (string.IsNullOrEmpty(accessToken))
            {
                return;
            }

            var gw = _gateways.GetOrAdd(
                userId,
                id => new DiscordGatewaySession(
                    id,
                    accessToken,
                    userCfg.Enabled,
                    ct => EnsureFreshAccessTokenAsync(id, forceRefresh: true, ct),
                    _logger));
            gw.UpdateConfig(accessToken, userCfg.Enabled);

            string? largeAsset = null;
            string? smallAsset = null;
            if (userCfg.ShowArtwork)
            {
                var appId = ResolveClientId(global, userCfg);
                if (!string.IsNullOrEmpty(appId))
                {
                    using var artCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    var posterUrl = DiscordPresenceFormatter.PickArtworkUrl(active, global.PublicServerUrl);

                    var largeTask = !string.IsNullOrWhiteSpace(posterUrl)
                        ? _artworkResolver.ResolveAsync(appId, accessToken, posterUrl, artCts.Token)
                        : Task.FromResult<string?>(null);
                    var smallTask = !string.IsNullOrWhiteSpace(global.FallbackLogoUrl)
                        ? _artworkResolver.ResolveAsync(appId, accessToken, global.FallbackLogoUrl, artCts.Token)
                        : Task.FromResult<string?>(null);

                    await Task.WhenAll(largeTask, smallTask).ConfigureAwait(false);
                    largeAsset = await largeTask.ConfigureAwait(false);
                    smallAsset = await smallTask.ConfigureAwait(false);
                }
            }

            // Re-read best session in case playback stopped while resolving artwork
            active = PickBestSession(userId, userCfg);
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var activity = active is null
                ? null
                : DiscordPresenceFormatter.BuildActivity(
                    active,
                    userCfg,
                    global.DefaultApplicationId,
                    global.DefaultAppName,
                    nowMs,
                    largeAsset,
                    smallAsset);

            if (_lastSentActivities.TryGetValue(userId, out var prev) &&
                DiscordPresenceFormatter.IsEffectivelySameActivity(prev, activity))
            {
                return;
            }

            if (activity is null)
            {
                _lastSentActivities.TryRemove(userId, out _);
            }
            else
            {
                _lastSentActivities[userId] = activity;
            }

            gw.SetActivity(activity);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error refreshing Discord presence for user {UserId}", userId);
        }
        finally
        {
            sem.Release();
        }
    }

    private PlaybackSnapshot? PickBestSession(Guid userId, UserDiscordConfig userCfg)
    {
        if (!_sessions.TryGetValue(userId, out var dict))
        {
            return null;
        }

        var userLock = _userLocks.GetOrAdd(userId, _ => new object());
        lock (userLock)
        {
            return dict.Values
                .Where(s => s.IsActive &&
                            (s.SessionId == TestSessionId || !DiscordPresenceFormatter.IsClientIgnored(s.ClientName, userCfg.IgnoredClients)))
                .OrderByDescending(s => !s.IsPaused)
                .ThenByDescending(s => s.UpdatedAtUtc)
                .FirstOrDefault();
        }
    }
}
