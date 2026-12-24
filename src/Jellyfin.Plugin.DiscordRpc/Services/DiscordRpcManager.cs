using System.Collections.Concurrent;
using Jellyfin.Plugin.DiscordRpc.Configuration;
using Jellyfin.Plugin.DiscordRpc.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordRpc.Services;

public sealed class DiscordRpcManager
{
    private const string TestSessionId = "__discord_rpc_test__";
    private static readonly TimeSpan StaleSessionAge = TimeSpan.FromMinutes(3);

    private readonly DiscordArtworkResolver _artworkResolver;
    private readonly ILogger<DiscordRpcManager> _logger;
    private readonly ConcurrentDictionary<Guid, DiscordGatewaySession> _gateways = new();
    private readonly ConcurrentDictionary<Guid, object> _userLocks = new();
    private readonly ConcurrentDictionary<Guid, Dictionary<string, PlaybackSnapshot>> _sessions = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _testTimers = new();
    private readonly ConcurrentDictionary<Guid, System.Text.Json.Nodes.JsonObject?> _lastSentActivities = new();

    public DiscordRpcManager(DiscordArtworkResolver artworkResolver, ILogger<DiscordRpcManager> logger)
    {
        _artworkResolver = artworkResolver;
        _logger = logger;
    }

    public string GetStatus(Guid userId)
    {
        var cfg = Plugin.Instance?.GetUserConfigSnapshot(userId);
        if (cfg is null || string.IsNullOrEmpty(cfg.DiscordToken))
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
        var plugin = Plugin.Instance;
        var global = plugin?.ReadConfigSnapshot();
        var userCfg = global?.Users.FirstOrDefault(u => u.UserId == userId);
        if (userCfg is null || string.IsNullOrEmpty(userCfg.DiscordToken))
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

    public async Task ReloadUserAsync(Guid userId)
    {
        var cfg = Plugin.Instance?.GetUserConfigSnapshot(userId);
        if (cfg is null || string.IsNullOrEmpty(cfg.DiscordToken))
        {
            await DisconnectUserAsync(userId).ConfigureAwait(false);
            return;
        }

        var gw = _gateways.GetOrAdd(userId, id => new DiscordGatewaySession(id, cfg.DiscordToken, cfg.Enabled, _logger));
        gw.UpdateConfig(cfg.DiscordToken, cfg.Enabled);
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
        try
        {
            var global = Plugin.Instance?.ReadConfigSnapshot();
            var userCfg = global?.Users.FirstOrDefault(u => u.UserId == userId);
            if (global is null || userCfg is null || string.IsNullOrEmpty(userCfg.DiscordToken) || !userCfg.Enabled)
            {
                _lastSentActivities.TryRemove(userId, out _);
                if (_gateways.TryGetValue(userId, out var existing))
                {
                    existing.UpdateConfig(userCfg?.DiscordToken ?? string.Empty, userCfg?.Enabled ?? false);
                    existing.SetActivity(null);
                }

                return;
            }

            var gw = _gateways.GetOrAdd(userId, id => new DiscordGatewaySession(id, userCfg.DiscordToken, userCfg.Enabled, _logger));
            gw.UpdateConfig(userCfg.DiscordToken, userCfg.Enabled);

            PlaybackSnapshot? active = PickBestSession(userId, userCfg);
            if (active is null)
            {
                _lastSentActivities.TryRemove(userId, out _);
                gw.SetActivity(null);
                return;
            }

            string? largeAsset = null;
            string? smallAsset = null;
            if (userCfg.ShowArtwork)
            {
                var appId = DiscordPresenceFormatter.IsValidAppId(userCfg.CustomApplicationId)
                    ? userCfg.CustomApplicationId.Trim()
                    : DiscordPresenceFormatter.IsValidAppId(global.DefaultApplicationId)
                        ? global.DefaultApplicationId.Trim()
                        : PluginConfiguration.BuiltInApplicationId;

                using var artCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var posterUrl = DiscordPresenceFormatter.PickArtworkUrl(active, global.PublicServerUrl);
                if (!string.IsNullOrWhiteSpace(posterUrl))
                {
                    largeAsset = await _artworkResolver.ResolveAsync(appId, userCfg.DiscordToken, posterUrl, artCts.Token)
                        .ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(global.FallbackLogoUrl))
                {
                    smallAsset = await _artworkResolver.ResolveAsync(appId, userCfg.DiscordToken, global.FallbackLogoUrl, artCts.Token)
                        .ConfigureAwait(false);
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
