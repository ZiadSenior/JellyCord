namespace Jellyfin.Plugin.DiscordRpc.Models;

public sealed record UserSettingsDto(
    Guid UserId,
    string JellyfinUsername,
    bool IsLinked,
    string DiscordUsername,
    string ConnectionStatus,
    long TokenExpiresAtMs,
    bool Enabled,
    bool ShowWhenPaused,
    bool ShowProgressBar,
    bool ShowArtwork,
    string StatusDisplayMode,
    bool ShowClientName,
    string CustomApplicationId,
    string IgnoredClients,
    string DefaultApplicationId,
    string DefaultAppName);

public sealed record UpdateUserSettingsRequest
{
    public string? CustomApplicationId { get; init; }

    public bool Enabled { get; init; } = true;

    public bool ShowWhenPaused { get; init; } = true;

    public bool ShowProgressBar { get; init; } = true;

    public bool ShowArtwork { get; init; } = true;

    public string StatusDisplayMode { get; init; } = "app";

    public bool ShowClientName { get; init; } = true;

    public string? IgnoredClients { get; init; }
}

public sealed record GlobalSettingsDto(
    string DefaultApplicationId,
    string DefaultAppName,
    string PublicServerUrl,
    string OAuthRedirectUri,
    string FallbackLogoUrl,
    bool EnablePluginPages,
    bool PluginPagesInstalled);

public sealed record UpdateGlobalSettingsRequest
{
    public string? DefaultApplicationId { get; init; }

    public string? DefaultAppName { get; init; }

    public string? PublicServerUrl { get; init; }

    public string? OAuthRedirectUri { get; init; }

    public string? FallbackLogoUrl { get; init; }

    public bool EnablePluginPages { get; init; } = true;
}

public sealed record StartOAuthRequest(string? Origin, string? ReturnUrl);

public sealed record StartOAuthResponse(string AuthorizeUrl, string RedirectUri);

public sealed record ActionResultDto(bool Ok, string Message);
