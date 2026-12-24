namespace Jellyfin.Plugin.DiscordRpc.Models;

public enum MediaKind
{
    Other = 0,
    Movie = 1,
    Episode = 2,
    Audio = 3,
    LiveTv = 4,
}

public sealed record PlaybackSnapshot
{
    public required bool IsActive { get; init; }
    public MediaKind Kind { get; init; } = MediaKind.Other;
    public bool IsPaused { get; init; }
    public bool IsLive { get; init; }
    public string Title { get; init; } = string.Empty;
    public string SeriesName { get; init; } = string.Empty;
    public string EpisodeTitle { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Album { get; init; } = string.Empty;
    public int? Year { get; init; }
    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }
    public long PositionMs { get; init; }
    public long? DurationMs { get; init; }
    public string ClientName { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string? PosterItemId { get; init; }
    public string? ImdbId { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
