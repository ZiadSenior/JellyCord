using Jellyfin.Plugin.DiscordRpc.Configuration;
using Jellyfin.Plugin.DiscordRpc.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.DiscordRpc;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    private readonly object _configLock = new();
    private readonly TokenProtector _tokenProtector;

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        _tokenProtector = new TokenProtector(Path.Combine(applicationPaths.DataPath, "jellycord.key"));
        lock (_configLock)
        {
            var dirty = false;
            if (string.Equals(
                    Configuration.FallbackLogoUrl?.Trim(),
                    PluginConfiguration.LegacyBrokenFallbackLogoUrl,
                    StringComparison.OrdinalIgnoreCase))
            {
                Configuration.FallbackLogoUrl = PluginConfiguration.BuiltInFallbackLogoUrl;
                dirty = true;
            }

            if (ProtectAllTokensLocked(Configuration))
            {
                dirty = true;
            }

            if (dirty)
            {
                SaveConfiguration();
            }
        }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "JellyCord";

    public override Guid Id => Guid.Parse("d4c0a9e2-7b31-4f88-9c5d-2e6a1b8f0471");

    public override string Description =>
        "Show what users are watching on Discord Rich Presence across all Jellyfin clients using official Discord Social SDK OAuth2, with Admin Dashboard and Plugin Pages support.";

    public PluginConfiguration ReadConfigSnapshot()
    {
        lock (_configLock)
        {
            var cfg = Configuration;
            return new PluginConfiguration
            {
                DefaultApplicationId = cfg.DefaultApplicationId,
                DefaultAppName = cfg.DefaultAppName,
                PublicServerUrl = cfg.PublicServerUrl,
                OAuthRedirectUri = cfg.OAuthRedirectUri,
                FallbackLogoUrl = cfg.FallbackLogoUrl,
                EnablePluginPages = cfg.EnablePluginPages,
                Users = cfg.Users.Select(CloneUser).ToList(),
            };
        }
    }

    public UserDiscordConfig? GetUserConfigSnapshot(Guid userId)
    {
        lock (_configLock)
        {
            var u = Configuration.Users.FirstOrDefault(x => x.UserId == userId);
            return u is null ? null : CloneUser(u);
        }
    }

    public UserDiscordConfig UpdateConfig(Func<PluginConfiguration, UserDiscordConfig> updater)
    {
        lock (_configLock)
        {
            var result = updater(Configuration);
            ProtectAllTokensLocked(Configuration);
            SaveConfiguration();
            return CloneUser(result);
        }
    }

    public void UpdateConfig(Action<PluginConfiguration> updater)
    {
        lock (_configLock)
        {
            updater(Configuration);
            ProtectAllTokensLocked(Configuration);
            SaveConfiguration();
        }
    }

    public static UserDiscordConfig GetOrCreateUser(PluginConfiguration cfg, Guid userId)
    {
        var user = cfg.Users.FirstOrDefault(x => x.UserId == userId);
        if (user is null)
        {
            user = new UserDiscordConfig { UserId = userId };
            cfg.Users.Add(user);
        }

        return user;
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "Discord RPC",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.configPage.html",
                EnableInMainMenu = true,
            },
        ];
    }

    private bool ProtectAllTokensLocked(PluginConfiguration cfg)
    {
        var changed = false;
        foreach (var u in cfg.Users)
        {
            if (!string.IsNullOrEmpty(u.AccessToken) && !TokenProtector.IsProtected(u.AccessToken))
            {
                u.AccessToken = _tokenProtector.Protect(u.AccessToken);
                changed = true;
            }

            if (!string.IsNullOrEmpty(u.RefreshToken) && !TokenProtector.IsProtected(u.RefreshToken))
            {
                u.RefreshToken = _tokenProtector.Protect(u.RefreshToken);
                changed = true;
            }
        }

        return changed;
    }

    private UserDiscordConfig CloneUser(UserDiscordConfig u) => new()
    {
        UserId = u.UserId,
        AccessToken = _tokenProtector.Unprotect(u.AccessToken),
        RefreshToken = _tokenProtector.Unprotect(u.RefreshToken),
        TokenExpiresAtMs = u.TokenExpiresAtMs,
        OAuthClientId = u.OAuthClientId,
        DiscordUsername = u.DiscordUsername,
        CustomApplicationId = u.CustomApplicationId,
        Enabled = u.Enabled,
        ShowWhenPaused = u.ShowWhenPaused,
        ShowProgressBar = u.ShowProgressBar,
        ShowArtwork = u.ShowArtwork,
        StatusDisplayMode = u.StatusDisplayMode,
        ShowClientName = u.ShowClientName,
        IgnoredClients = u.IgnoredClients,
    };
}
