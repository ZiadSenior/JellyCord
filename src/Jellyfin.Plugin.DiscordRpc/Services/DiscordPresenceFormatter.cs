using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.DiscordRpc.Configuration;
using Jellyfin.Plugin.DiscordRpc.Models;

namespace Jellyfin.Plugin.DiscordRpc.Services;

public static class DiscordPresenceFormatter
{
    public const int MaxTextLength = 128;

    public static string SanitizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var s = raw.Trim();
        if (s.Length >= 2 &&
            ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
        {
            s = s[1..^1].Trim();
        }

        if (s.Length < 20 || s.Length > 256)
        {
            return string.Empty;
        }

        foreach (var ch in s)
        {
            if (ch <= 0x20 || ch >= 0x7f)
            {
                return string.Empty;
            }
        }

        return s;
    }

    public static bool IsValidAppId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var s = raw.Trim();
        if (s.Length < 16 || s.Length > 24)
        {
            return false;
        }

        foreach (var ch in s)
        {
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsClientIgnored(string? clientName, string? ignoredClientsCsv)
    {
        if (string.IsNullOrWhiteSpace(clientName) || string.IsNullOrWhiteSpace(ignoredClientsCsv))
        {
            return false;
        }

        foreach (var part in ignoredClientsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0 && clientName.Contains(part, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsPublicHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.DnsSafeHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (host is "localhost" or "::1" or "0.0.0.0")
        {
            return false;
        }

        if (host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".lan", StringComparison.Ordinal) ||
            host.EndsWith(".home", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || IsUniqueLocalV6(ip))
                {
                    return false;
                }
            }
            else if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 0 || b[0] == 10 || b[0] == 127)
                {
                    return false;
                }

                if (b[0] == 169 && b[1] == 254)
                {
                    return false;
                }

                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                {
                    return false;
                }

                if (b[0] == 192 && b[1] == 168)
                {
                    return false;
                }

                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                {
                    // CGNAT / Tailscale
                    return false;
                }
            }
        }

        return true;
    }

    public static string? PickArtworkUrl(PlaybackSnapshot pb, string? publicServerUrl)
    {
        if (!string.IsNullOrWhiteSpace(pb.PosterItemId) && IsPublicHttpUrl(publicServerUrl))
        {
            var baseUrl = publicServerUrl!.Trim().TrimEnd('/');
            return $"{baseUrl}/Items/{Uri.EscapeDataString(pb.PosterItemId)}/Images/Primary?maxWidth=512";
        }

        if (!string.IsNullOrWhiteSpace(pb.ImdbId))
        {
            var imdb = pb.ImdbId.Trim();
            if (imdb.Length >= 3 && imdb.StartsWith("tt", StringComparison.OrdinalIgnoreCase) && char.IsDigit(imdb[2]))
            {
                return $"https://images.metahub.space/poster/small/{imdb.ToLowerInvariant()}/img";
            }
        }

        return null;
    }

    public static JsonObject? BuildActivity(
        PlaybackSnapshot pb,
        UserDiscordConfig userCfg,
        string? defaultAppId,
        string? defaultAppName,
        long nowEpochMs,
        string? largeAsset,
        string? smallAsset)
    {
        if (!pb.IsActive || (pb.IsPaused && !userCfg.ShowWhenPaused))
        {
            return null;
        }

        var appName = string.IsNullOrWhiteSpace(defaultAppName) ? "Jellyfin" : defaultAppName.Trim();
        var appId = IsValidAppId(userCfg.CustomApplicationId)
            ? userCfg.CustomApplicationId.Trim()
            : IsValidAppId(defaultAppId)
                ? defaultAppId!.Trim()
                : PluginConfiguration.BuiltInApplicationId;

        var activityType = pb.Kind == MediaKind.Audio ? 2 : 3;
        var (details, state, largeText) = FormatText(pb, userCfg.ShowClientName, appName);

        var obj = new JsonObject
        {
            ["name"] = Clamp(appName),
            ["type"] = activityType,
            ["application_id"] = appId,
            ["details"] = Clamp(details),
            ["state"] = Clamp(state),
        };

        if (string.Equals(userCfg.StatusDisplayMode, "title", StringComparison.OrdinalIgnoreCase))
        {
            obj["status_display_type"] = 2;
        }

        if (userCfg.ShowProgressBar && !pb.IsPaused && !pb.IsLive && pb.DurationMs is > 0)
        {
            var durMs = pb.DurationMs.Value;
            var posMs = Math.Clamp(pb.PositionMs, 0, durMs);
            var startMs = nowEpochMs - posMs;
            var endMs = startMs + durMs;
            obj["timestamps"] = new JsonObject
            {
                ["start"] = startMs,
                ["end"] = endMs,
            };
        }

        if (userCfg.ShowArtwork)
        {
            var hasLarge = !string.IsNullOrWhiteSpace(largeAsset);
            var hasSmall = !string.IsNullOrWhiteSpace(smallAsset);
            if (hasLarge || hasSmall)
            {
                var assets = new JsonObject();
                if (hasLarge)
                {
                    assets["large_image"] = largeAsset;
                    assets["large_text"] = Clamp(largeText);
                    if (hasSmall)
                    {
                        assets["small_image"] = smallAsset;
                        assets["small_text"] = Clamp(appName);
                    }
                }
                else
                {
                    assets["large_image"] = smallAsset;
                    assets["large_text"] = Clamp(appName);
                }

                obj["assets"] = assets;
            }
        }

        return obj;
    }

    private static (string Details, string State, string LargeText) FormatText(
        PlaybackSnapshot pb,
        bool showClientName,
        string appName)
    {
        var verb = pb.Kind == MediaKind.Audio ? "Listening" : "Watching";
        var clientSuffix = showClientName && !string.IsNullOrWhiteSpace(pb.ClientName)
            ? $" on {pb.ClientName.Trim()}"
            : string.Empty;

        switch (pb.Kind)
        {
            case MediaKind.Movie:
            {
                var baseTitle = string.IsNullOrWhiteSpace(pb.Title) ? appName : pb.Title.Trim();
                var details = pb.Year is > 0 ? $"{baseTitle} ({pb.Year})" : baseTitle;
                var state = pb.IsPaused ? "Paused" : $"{verb}{clientSuffix}";
                return (details, state, details);
            }

            case MediaKind.Episode:
            {
                var show = !string.IsNullOrWhiteSpace(pb.SeriesName)
                    ? pb.SeriesName.Trim()
                    : !string.IsNullOrWhiteSpace(pb.Title)
                        ? pb.Title.Trim()
                        : appName;

                var epParts = new List<string>(2);
                if (pb.SeasonNumber is > 0 || pb.EpisodeNumber is > 0)
                {
                    epParts.Add($"S{pb.SeasonNumber ?? 0:00}E{pb.EpisodeNumber ?? 0:00}");
                }

                if (!string.IsNullOrWhiteSpace(pb.EpisodeTitle))
                {
                    epParts.Add(pb.EpisodeTitle.Trim());
                }

                var rawState = epParts.Count > 0 ? string.Join(" · ", epParts) : $"{verb}{clientSuffix}";
                var state = pb.IsPaused
                    ? (epParts.Count > 0 ? $"Paused · {rawState}" : "Paused")
                    : rawState;
                var largeText = pb.Year is > 0 ? $"{show} ({pb.Year})" : show;
                return (show, state, largeText);
            }

            case MediaKind.Audio:
            {
                var title = string.IsNullOrWhiteSpace(pb.Title) ? appName : pb.Title.Trim();
                var parts = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(pb.Artist))
                {
                    parts.Add(pb.Artist.Trim());
                }

                if (!string.IsNullOrWhiteSpace(pb.Album))
                {
                    parts.Add(pb.Album.Trim());
                }

                var rawState = parts.Count > 0 ? string.Join(" · ", parts) : $"{verb}{clientSuffix}";
                var state = pb.IsPaused
                    ? (parts.Count > 0 ? $"Paused · {rawState}" : "Paused")
                    : rawState;
                var largeText = !string.IsNullOrWhiteSpace(pb.Album) ? pb.Album.Trim() : title;
                return (title, state, largeText);
            }

            case MediaKind.LiveTv:
            {
                var title = string.IsNullOrWhiteSpace(pb.Title) ? "Live TV" : pb.Title.Trim();
                var state = pb.IsPaused ? "Paused" : $"Live TV{clientSuffix}";
                return (title, state, title);
            }

            default:
            {
                var title = string.IsNullOrWhiteSpace(pb.Title) ? appName : pb.Title.Trim();
                var state = pb.IsPaused ? "Paused" : $"{verb}{clientSuffix}";
                return (title, state, title);
            }
        }
    }

    public static bool IsEffectivelySameActivity(JsonObject? a, JsonObject? b, long timestampToleranceMs = 5_000)
    {
        if (a is null && b is null)
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        if (!string.Equals(GetStr(a, "name"), GetStr(b, "name"), StringComparison.Ordinal) ||
            GetLong(a, "type") != GetLong(b, "type") ||
            !string.Equals(GetStr(a, "application_id"), GetStr(b, "application_id"), StringComparison.Ordinal) ||
            GetLong(a, "status_display_type") != GetLong(b, "status_display_type") ||
            !string.Equals(GetStr(a, "details"), GetStr(b, "details"), StringComparison.Ordinal) ||
            !string.Equals(GetStr(a, "state"), GetStr(b, "state"), StringComparison.Ordinal))
        {
            return false;
        }

        var assetsA = a["assets"] as JsonObject;
        var assetsB = b["assets"] as JsonObject;
        if ((assetsA is null) != (assetsB is null))
        {
            return false;
        }

        if (assetsA is not null && assetsB is not null)
        {
            if (!string.Equals(GetStr(assetsA, "large_image"), GetStr(assetsB, "large_image"), StringComparison.Ordinal) ||
                !string.Equals(GetStr(assetsA, "large_text"), GetStr(assetsB, "large_text"), StringComparison.Ordinal) ||
                !string.Equals(GetStr(assetsA, "small_image"), GetStr(assetsB, "small_image"), StringComparison.Ordinal) ||
                !string.Equals(GetStr(assetsA, "small_text"), GetStr(assetsB, "small_text"), StringComparison.Ordinal))
            {
                return false;
            }
        }

        var tsA = a["timestamps"] as JsonObject;
        var tsB = b["timestamps"] as JsonObject;
        if ((tsA is null) != (tsB is null))
        {
            return false;
        }

        if (tsA is not null && tsB is not null)
        {
            var startA = GetLong(tsA, "start");
            var startB = GetLong(tsB, "start");
            var endA = GetLong(tsA, "end");
            var endB = GetLong(tsB, "end");
            if (startA.HasValue != startB.HasValue || endA.HasValue != endB.HasValue)
            {
                return false;
            }

            if (startA.HasValue && Math.Abs(startA.Value - startB!.Value) > timestampToleranceMs)
            {
                return false;
            }

            if (endA.HasValue && Math.Abs(endA.Value - endB!.Value) > timestampToleranceMs)
            {
                return false;
            }
        }

        return true;
    }

    private static string? GetStr(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s)
            ? s
            : null;

    private static long? GetLong(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<long>(out var n)
            ? n
            : null;

    private static bool IsUniqueLocalV6(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (b[0] & 0xfe) == 0xfc;
    }

    private static string Clamp(string s) => s.Length <= MaxTextLength ? s : s[..MaxTextLength];
}
