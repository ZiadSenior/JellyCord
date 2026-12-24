using Jellyfin.Plugin.DiscordRpc.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordRpc.Services;

public sealed class PlaybackSessionMonitor : IHostedService
{
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly DiscordRpcManager _rpcManager;
    private readonly PluginPagesRegistrar _pluginPages;
    private readonly ILogger<PlaybackSessionMonitor> _logger;
    private Timer? _pruneTimer;
    private Timer? _delayedRegTimer;

    public PlaybackSessionMonitor(
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        DiscordRpcManager rpcManager,
        PluginPagesRegistrar pluginPages,
        ILogger<PlaybackSessionMonitor> logger)
    {
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _rpcManager = rpcManager;
        _pluginPages = pluginPages;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _pruneTimer = new Timer(_ => _rpcManager.PruneStaleSessions(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        _pluginPages.SyncRegistration();
        // Re-sync once after startup in case Plugin Pages finished initializing later
        _delayedRegTimer = new Timer(_ => _pluginPages.SyncRegistration(), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        _logger.LogInformation("Discord RPC PlaybackSessionMonitor started.");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _pruneTimer?.Dispose();
        _pruneTimer = null;
        _delayedRegTimer?.Dispose();
        _delayedRegTimer = null;
        _pluginPages.Unregister();
        await _rpcManager.ShutdownAllAsync().ConfigureAwait(false);
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e) => HandleProgress(e);

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e) => HandleProgress(e);

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            var session = e.Session;
            if (session is null || session.UserId == Guid.Empty)
            {
                return;
            }

            _rpcManager.RemoveSession(session.UserId, session.Id);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error handling PlaybackStopped");
        }
    }

    private void HandleProgress(PlaybackProgressEventArgs e)
    {
        try
        {
            var session = e.Session;
            var item = e.Item;
            if (item is null && session?.NowPlayingItem is { Id: var npId } && npId != Guid.Empty)
            {
                item = _libraryManager.GetItemById(npId);
            }

            if (session is null || item is null || session.UserId == Guid.Empty)
            {
                return;
            }

            var snapshot = BuildSnapshot(session, item, e.PlaybackPositionTicks, e.IsPaused);
            if (snapshot is not null)
            {
                _rpcManager.UpdateSession(session.UserId, snapshot);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error handling playback event");
        }
    }

    private PlaybackSnapshot? BuildSnapshot(SessionInfo session, BaseItem item, long? positionTicks, bool isPaused)
    {
        var posTicks = positionTicks ?? session.PlayState?.PositionTicks ?? 0;
        var posMs = posTicks / TimeSpan.TicksPerMillisecond;
        var runTicks = item.RunTimeTicks;
        long? durMs = runTicks is > 0 ? runTicks.Value / TimeSpan.TicksPerMillisecond : null;
        var paused = isPaused || (session.PlayState?.IsPaused ?? false);
        var client = session.Client ?? string.Empty;

        string? imdbId = item.GetProviderId(MetadataProvider.Imdb);
        var posterItemId = item.Id != Guid.Empty ? item.Id.ToString("N") : null;

        switch (item)
        {
            case Episode ep:
            {
                var series = ep.SeriesId != Guid.Empty ? _libraryManager.GetItemById(ep.SeriesId) as Series : null;
                var seriesImdbId = series?.GetProviderId(MetadataProvider.Imdb);
                if (!string.IsNullOrWhiteSpace(seriesImdbId))
                {
                    imdbId = seriesImdbId;
                }

                var epPoster = series is not null && series.Id != Guid.Empty
                    ? series.Id.ToString("N")
                    : posterItemId;

                return new PlaybackSnapshot
                {
                    IsActive = true,
                    Kind = MediaKind.Episode,
                    IsPaused = paused,
                    IsLive = false,
                    Title = ep.Name ?? string.Empty,
                    SeriesName = !string.IsNullOrWhiteSpace(ep.SeriesName) ? ep.SeriesName : series?.Name ?? string.Empty,
                    EpisodeTitle = ep.Name ?? string.Empty,
                    SeasonNumber = ep.ParentIndexNumber,
                    EpisodeNumber = ep.IndexNumber,
                    Year = series?.ProductionYear ?? ep.ProductionYear,
                    PositionMs = posMs,
                    DurationMs = durMs,
                    ClientName = client,
                    SessionId = session.Id,
                    PosterItemId = epPoster,
                    ImdbId = imdbId,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };
            }

            case Movie mv:
                return new PlaybackSnapshot
                {
                    IsActive = true,
                    Kind = MediaKind.Movie,
                    IsPaused = paused,
                    IsLive = false,
                    Title = mv.Name ?? string.Empty,
                    Year = mv.ProductionYear,
                    PositionMs = posMs,
                    DurationMs = durMs,
                    ClientName = client,
                    SessionId = session.Id,
                    PosterItemId = posterItemId,
                    ImdbId = imdbId,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };

            case Audio au:
                return new PlaybackSnapshot
                {
                    IsActive = true,
                    Kind = MediaKind.Audio,
                    IsPaused = paused,
                    IsLive = false,
                    Title = au.Name ?? string.Empty,
                    Artist = au.Artists?.FirstOrDefault() ?? au.AlbumArtists?.FirstOrDefault() ?? string.Empty,
                    Album = au.Album ?? string.Empty,
                    Year = au.ProductionYear,
                    PositionMs = posMs,
                    DurationMs = durMs,
                    ClientName = client,
                    SessionId = session.Id,
                    PosterItemId = au.ParentId != Guid.Empty ? au.ParentId.ToString("N") : posterItemId,
                    ImdbId = imdbId,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };

            default:
            {
                var isLive = string.Equals(item.GetType().Name, "LiveTvChannel", StringComparison.OrdinalIgnoreCase)
                             || durMs is null or <= 0;
                return new PlaybackSnapshot
                {
                    IsActive = true,
                    Kind = isLive ? MediaKind.LiveTv : MediaKind.Other,
                    IsPaused = paused,
                    IsLive = isLive,
                    Title = item.Name ?? string.Empty,
                    Year = item.ProductionYear,
                    PositionMs = posMs,
                    DurationMs = durMs,
                    ClientName = client,
                    SessionId = session.Id,
                    PosterItemId = posterItemId,
                    ImdbId = imdbId,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };
            }
        }
    }
}
