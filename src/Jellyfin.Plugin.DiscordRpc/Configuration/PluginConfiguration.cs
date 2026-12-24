using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.DiscordRpc.Configuration;

/// <summary>
/// Global plugin configuration stored in Jellyfin's plugin configuration folder.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public const string BuiltInApplicationId = "1213221150495342674";
    public const string BuiltInFallbackLogoUrl =
        "https://raw.githubusercontent.com/jellyfin/jellyfin-ux/master/branding/Android/mipmap-xxxhdpi/ic_launcher.png";

    public string DefaultApplicationId { get; set; } = BuiltInApplicationId;

    public string DefaultAppName { get; set; } = "Jellyfin";

    public string PublicServerUrl { get; set; } = string.Empty;

    public string FallbackLogoUrl { get; set; } = BuiltInFallbackLogoUrl;

    public bool EnablePluginPages { get; set; } = true;

    public List<UserDiscordConfig> Users { get; set; } = new();
}

/// <summary>
/// Per-user Discord Rich Presence configuration.
/// DiscordToken is stored server-side only and never returned in HTTP GET responses.
/// </summary>
public class UserDiscordConfig
{
    public Guid UserId { get; set; }

    public string DiscordToken { get; set; } = string.Empty;

    public string DiscordUsername { get; set; } = string.Empty;

    public string CustomApplicationId { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public bool ShowWhenPaused { get; set; } = true;

    public bool ShowProgressBar { get; set; } = true;

    public bool ShowArtwork { get; set; } = true;

    /// <summary>
    /// Either "app" (default: show app name in member list) or "title" (show media title).
    /// </summary>
    public string StatusDisplayMode { get; set; } = "app";

    public bool ShowClientName { get; set; } = true;

    /// <summary>
    /// Comma-separated client name substrings to ignore (case-insensitive).
    /// </summary>
    public string IgnoredClients { get; set; } = string.Empty;
}
