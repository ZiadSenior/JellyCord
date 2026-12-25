using Jellyfin.Plugin.DiscordRpc.Configuration;
using Jellyfin.Plugin.DiscordRpc.Models;
using Jellyfin.Plugin.DiscordRpc.Services;
using Xunit;

namespace Jellyfin.Plugin.DiscordRpc.Tests;

public class DiscordPresenceFormatterTests
{
    [Theory]
    [InlineData("1234567890123456789", true)]
    [InlineData("12345", false)]
    [InlineData("158572372008789618a", false)]
    [InlineData("", false)]
    public void IsValidAppId_ValidatesDigitsAndLength(string raw, bool expected)
    {
        Assert.Equal(expected, DiscordPresenceFormatter.IsValidAppId(raw));
    }

    [Theory]
    [InlineData("Jellyfin Origin", "AFinity, jellyfin origin", true)]
    [InlineData("AFinity Android", "AFinity", true)]
    [InlineData("Jellyfin Web", "AFinity, Swiftfin", false)]
    [InlineData("Jellyfin Web", "", false)]
    public void IsClientIgnored_MatchesCaseInsensitiveSubstrings(string client, string csv, bool expected)
    {
        Assert.Equal(expected, DiscordPresenceFormatter.IsClientIgnored(client, csv));
    }

    [Theory]
    [InlineData("https://jellyfin.example.com", true)]
    [InlineData("https://images.metahub.space/poster/small/tt0816692/img", true)]
    [InlineData("https://172.32.0.1", true)]
    [InlineData("https://100.63.0.1", true)]
    [InlineData("http://localhost:8096", false)]
    [InlineData("http://127.0.0.1:8096", false)]
    [InlineData("http://192.168.1.50:8096", false)]
    [InlineData("http://10.0.0.5:8096", false)]
    [InlineData("http://172.16.0.1:8096", false)]
    [InlineData("http://172.31.255.255:8096", false)]
    [InlineData("http://100.64.1.2:8096", false)]
    [InlineData("http://100.127.255.254:8096", false)]
    [InlineData("http://169.254.1.1:8096", false)]
    [InlineData("http://nas.local:8096", false)]
    [InlineData("http://jf.lan", false)]
    [InlineData("http://jf.internal", false)]
    [InlineData("ftp://example.com", false)]
    [InlineData("", false)]
    public void IsPublicHttpUrl_FiltersPrivateAddresses(string url, bool expected)
    {
        Assert.Equal(expected, DiscordPresenceFormatter.IsPublicHttpUrl(url));
    }

    [Fact]
    public void PickArtworkUrl_PrefersPublicServerThenImdbFallback()
    {
        var pb = new PlaybackSnapshot
        {
            IsActive = true,
            PosterItemId = "abc123",
            ImdbId = "tt0816692",
        };

        Assert.Equal(
            "https://jf.example.com/Items/abc123/Images/Primary?maxWidth=512",
            DiscordPresenceFormatter.PickArtworkUrl(pb, "https://jf.example.com/"));

        Assert.Equal(
            "https://images.metahub.space/poster/small/tt0816692/img",
            DiscordPresenceFormatter.PickArtworkUrl(pb, "http://192.168.1.50:8096"));

        var noImdb = pb with { ImdbId = null };
        Assert.Null(DiscordPresenceFormatter.PickArtworkUrl(noImdb, "http://192.168.1.50:8096"));
    }

    [Fact]
    public void BuildActivity_FormatsMovieWithTimestampsAndAssets()
    {
        var pb = new PlaybackSnapshot
        {
            IsActive = true,
            Kind = MediaKind.Movie,
            Title = "Interstellar",
            Year = 2014,
            ClientName = "Jellyfin Origin",
            PositionMs = 600_000,
            DurationMs = 10_000_000,
        };
        var cfg = new UserDiscordConfig { ShowClientName = true, ShowProgressBar = true, ShowArtwork = true };
        const long nowMs = 1_798_000_000_000;

        var act = DiscordPresenceFormatter.BuildActivity(
            pb, cfg, "1234567890123456789", "Jellyfin", nowMs, "mp:external/poster", "mp:external/logo");

        Assert.NotNull(act);
        Assert.Equal("Jellyfin", act!["name"]!.GetValue<string>());
        Assert.Equal(3, act["type"]!.GetValue<int>());
        Assert.Equal("1234567890123456789", act["application_id"]!.GetValue<string>());
        Assert.Null(act["status_display_type"]);
        Assert.Equal("Interstellar (2014)", act["details"]!.GetValue<string>());
        Assert.Equal("Watching on Jellyfin Origin", act["state"]!.GetValue<string>());
        Assert.Equal(nowMs - 600_000, act["timestamps"]!["start"]!.GetValue<long>());
        Assert.Equal(nowMs - 600_000 + 10_000_000, act["timestamps"]!["end"]!.GetValue<long>());
        Assert.Equal("mp:external/poster", act["assets"]!["large_image"]!.GetValue<string>());
        Assert.Equal("mp:external/logo", act["assets"]!["small_image"]!.GetValue<string>());
    }

    [Fact]
    public void BuildActivity_FormatsPausedEpisodeAndStatusDisplayTitle()
    {
        var pb = new PlaybackSnapshot
        {
            IsActive = true,
            Kind = MediaKind.Episode,
            IsPaused = true,
            SeriesName = "Breaking Bad",
            EpisodeTitle = "Pilot",
            SeasonNumber = 1,
            EpisodeNumber = 1,
            PositionMs = 120_000,
            DurationMs = 3_480_000,
        };
        var cfg = new UserDiscordConfig
        {
            ShowWhenPaused = true,
            ShowProgressBar = true,
            ShowArtwork = true,
            StatusDisplayMode = "title",
        };

        var act = DiscordPresenceFormatter.BuildActivity(pb, cfg, "1234567890123456789", "Jellyfin", 1_798_000_000_000, null, "mp:external/logo");
        Assert.NotNull(act);
        Assert.Equal(2, act!["status_display_type"]!.GetValue<int>());
        Assert.Equal("Breaking Bad", act["details"]!.GetValue<string>());
        Assert.Equal("Paused · S01E01 · Pilot", act["state"]!.GetValue<string>());
        Assert.Null(act["timestamps"]);
        Assert.Equal("mp:external/logo", act["assets"]!["large_image"]!.GetValue<string>());
        Assert.Null(act["assets"]!["small_image"]);

        cfg.ShowWhenPaused = false;
        Assert.Null(DiscordPresenceFormatter.BuildActivity(pb, cfg, null, "Jellyfin", 1_798_000_000_000, null, null));
    }

    [Fact]
    public void BuildActivity_FormatsAudioAndLiveTv()
    {
        var audio = new PlaybackSnapshot
        {
            IsActive = true,
            Kind = MediaKind.Audio,
            Title = "Time",
            Artist = "Hans Zimmer",
            Album = "Inception",
            PositionMs = 30_000,
            DurationMs = 275_000,
        };
        var cfg = new UserDiscordConfig();
        var act = DiscordPresenceFormatter.BuildActivity(audio, cfg, "1234567890123456789", "Jellyfin", 1_000_000, null, null);
        Assert.NotNull(act);
        Assert.Equal(2, act!["type"]!.GetValue<int>());
        Assert.Equal("Time", act["details"]!.GetValue<string>());
        Assert.Equal("Hans Zimmer · Inception", act["state"]!.GetValue<string>());

        var live = new PlaybackSnapshot
        {
            IsActive = true,
            Kind = MediaKind.LiveTv,
            IsLive = true,
            Title = "News HD",
            ClientName = "Web",
        };
        var liveAct = DiscordPresenceFormatter.BuildActivity(live, cfg, "1234567890123456789", "Jellyfin", 1_000_000, null, null);
        Assert.NotNull(liveAct);
        Assert.Equal(3, liveAct!["type"]!.GetValue<int>());
        Assert.Equal("Live TV on Web", liveAct["state"]!.GetValue<string>());
        Assert.Null(liveAct["timestamps"]);
    }

    [Fact]
    public void IsEffectivelySameActivity_SuppressesJitterButDetectsRealChanges()
    {
        var pb = new PlaybackSnapshot
        {
            IsActive = true,
            Kind = MediaKind.Movie,
            Title = "Interstellar",
            Year = 2014,
            ClientName = "Jellyfin Web",
            PositionMs = 600_000,
            DurationMs = 10_000_000,
        };
        var cfg = new UserDiscordConfig { ShowClientName = true, ShowProgressBar = true, ShowArtwork = true };
        const long nowMs = 1_798_000_000_000;

        var a = DiscordPresenceFormatter.BuildActivity(pb, cfg, "1234567890123456789", "Jellyfin", nowMs, "mp:ext/p", "mp:ext/l");
        // Small 400 ms progress jitter -> suppressed
        var jitter = DiscordPresenceFormatter.BuildActivity(
            pb with { PositionMs = 600_400 }, cfg, "1234567890123456789", "Jellyfin", nowMs, "mp:ext/p", "mp:ext/l");
        Assert.True(DiscordPresenceFormatter.IsEffectivelySameActivity(a, jitter));

        // 10 s seek -> sent
        var seeked = DiscordPresenceFormatter.BuildActivity(
            pb with { PositionMs = 610_000 }, cfg, "1234567890123456789", "Jellyfin", nowMs, "mp:ext/p", "mp:ext/l");
        Assert.False(DiscordPresenceFormatter.IsEffectivelySameActivity(a, seeked));

        // Pause -> sent
        var paused = DiscordPresenceFormatter.BuildActivity(
            pb with { IsPaused = true }, cfg, "1234567890123456789", "Jellyfin", nowMs, "mp:ext/p", "mp:ext/l");
        Assert.False(DiscordPresenceFormatter.IsEffectivelySameActivity(a, paused));

        // Artwork newly resolved -> sent
        var noArt = DiscordPresenceFormatter.BuildActivity(pb, cfg, "1234567890123456789", "Jellyfin", nowMs, null, null);
        Assert.False(DiscordPresenceFormatter.IsEffectivelySameActivity(noArt, a));

        // Null checks
        Assert.True(DiscordPresenceFormatter.IsEffectivelySameActivity(null, null));
        Assert.False(DiscordPresenceFormatter.IsEffectivelySameActivity(a, null));
    }

    [Theory]
    [InlineData("image/png", true)]
    [InlineData("image/jpeg", true)]
    [InlineData("image/webp", true)]
    [InlineData("application/octet-stream", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("text/html", false)]
    [InlineData("application/json", false)]
    [InlineData("text/plain", false)]
    public void IsAcceptableImageContentType_FiltersNonImageResponses(string? contentType, bool expected)
    {
        Assert.Equal(expected, DiscordApiClient.IsAcceptableImageContentType(contentType));
    }

    [Fact]
    public void BuiltInFallbackLogoUrl_IsValidHttpsAndNotLegacyBrokenUrl()
    {
        Assert.False(string.IsNullOrWhiteSpace(PluginConfiguration.BuiltInFallbackLogoUrl));
        Assert.True(Uri.TryCreate(PluginConfiguration.BuiltInFallbackLogoUrl, UriKind.Absolute, out var uri));
        Assert.Equal(Uri.UriSchemeHttps, uri!.Scheme);
        Assert.NotEqual(PluginConfiguration.LegacyBrokenFallbackLogoUrl, PluginConfiguration.BuiltInFallbackLogoUrl);
    }

    [Fact]
    public void BuildActivity_PrefersOAuthClientIdOverCustomAndDefault()
    {
        var pb = new PlaybackSnapshot
        {
            IsActive = true,
            Kind = MediaKind.Movie,
            Title = "Dune",
            PositionMs = 0,
            DurationMs = 1_000_000,
        };
        var cfg = new UserDiscordConfig
        {
            OAuthClientId = "111111111111111111",
            CustomApplicationId = "222222222222222222",
        };

        var act = DiscordPresenceFormatter.BuildActivity(
            pb, cfg, "333333333333333333", "Jellyfin", 1_798_000_000_000, null, null);
        Assert.NotNull(act);
        Assert.Equal("111111111111111111", act!["application_id"]!.GetValue<string>());

        cfg.OAuthClientId = string.Empty;
        var customAct = DiscordPresenceFormatter.BuildActivity(
            pb, cfg, "333333333333333333", "Jellyfin", 1_798_000_000_000, null, null);
        Assert.Equal("222222222222222222", customAct!["application_id"]!.GetValue<string>());

        cfg.CustomApplicationId = string.Empty;
        var defaultAct = DiscordPresenceFormatter.BuildActivity(
            pb, cfg, "333333333333333333", "Jellyfin", 1_798_000_000_000, null, null);
        Assert.Equal("333333333333333333", defaultAct!["application_id"]!.GetValue<string>());
    }

    [Fact]
    public void BuildActivity_ReturnsNull_WhenNoValidApplicationId()
    {
        var pb = new PlaybackSnapshot
        {
            IsActive = true,
            Kind = MediaKind.Movie,
            Title = "Dune",
            PositionMs = 0,
            DurationMs = 1_000_000,
        };
        var cfg = new UserDiscordConfig();

        Assert.Null(DiscordPresenceFormatter.BuildActivity(
            pb, cfg, null, "Jellyfin", 1_798_000_000_000, null, null));
        Assert.Null(DiscordPresenceFormatter.BuildActivity(
            pb, cfg, "", "Jellyfin", 1_798_000_000_000, null, null));
    }
}
