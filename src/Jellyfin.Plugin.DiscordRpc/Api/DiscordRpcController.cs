using System.Net;
using System.Reflection;
using System.Security.Claims;
using Jellyfin.Plugin.DiscordRpc.Configuration;
using Jellyfin.Plugin.DiscordRpc.Models;
using Jellyfin.Plugin.DiscordRpc.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.DiscordRpc.Api;

[ApiController]
[Route("DiscordRpc")]
public sealed class DiscordRpcController : ControllerBase
{
    private readonly IUserManager _userManager;
    private readonly DiscordOAuthClient _oauthClient;
    private readonly DiscordApiClient _discordApi;
    private readonly DiscordRpcManager _rpcManager;
    private readonly DiscordArtworkResolver _artworkResolver;
    private readonly PluginPagesRegistrar _pluginPages;

    public DiscordRpcController(
        IUserManager userManager,
        DiscordOAuthClient oauthClient,
        DiscordApiClient discordApi,
        DiscordRpcManager rpcManager,
        DiscordArtworkResolver artworkResolver,
        PluginPagesRegistrar pluginPages)
    {
        _userManager = userManager;
        _oauthClient = oauthClient;
        _discordApi = discordApi;
        _rpcManager = rpcManager;
        _artworkResolver = artworkResolver;
        _pluginPages = pluginPages;
    }

    [HttpGet("UserPage")]
    [Authorize]
    [Produces("text/html")]
    public IActionResult GetUserPage()
    {
        var asm = Assembly.GetExecutingAssembly();
        const string resourceName = "Jellyfin.Plugin.DiscordRpc.Web.userPage.html";
        using var stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return NotFound("User page resource not found.");
        }

        using var reader = new StreamReader(stream);
        return Content(reader.ReadToEnd(), "text/html; charset=utf-8");
    }

    [HttpGet("Me")]
    [Authorize]
    public ActionResult<UserSettingsDto> GetMySettings()
    {
        var userId = GetCurrentUserId();
        if (userId == Guid.Empty)
        {
            return Unauthorized();
        }

        return Ok(BuildUserDto(userId));
    }

    [HttpPost("Me")]
    [Authorize]
    public async Task<ActionResult<UserSettingsDto>> UpdateMySettings([FromBody] UpdateUserSettingsRequest request)
    {
        var userId = GetCurrentUserId();
        if (userId == Guid.Empty)
        {
            return Unauthorized();
        }

        var (ok, error, dto) = await SaveUserSettingsAsync(userId, request).ConfigureAwait(false);
        if (!ok)
        {
            return BadRequest(new ActionResultDto(false, error ?? "Invalid settings."));
        }

        return Ok(dto);
    }

    [HttpPost("Me/OAuth/Start")]
    [Authorize]
    public ActionResult<StartOAuthResponse> StartMyOAuth([FromBody] StartOAuthRequest? request)
    {
        var userId = GetCurrentUserId();
        if (userId == Guid.Empty)
        {
            return Unauthorized();
        }

        return StartOAuthForUser(userId, request);
    }

    [HttpPost("Me/Disconnect")]
    [Authorize]
    public async Task<ActionResult<ActionResultDto>> DisconnectMe()
    {
        var userId = GetCurrentUserId();
        if (userId == Guid.Empty)
        {
            return Unauthorized();
        }

        await ClearUserAuthAsync(userId).ConfigureAwait(false);
        return Ok(new ActionResultDto(true, "Discord disconnected."));
    }

    [HttpPost("Me/Test")]
    [Authorize]
    public async Task<ActionResult<ActionResultDto>> TestMe()
    {
        var userId = GetCurrentUserId();
        if (userId == Guid.Empty)
        {
            return Unauthorized();
        }

        var cfg = Plugin.Instance?.GetUserConfigSnapshot(userId);
        if (cfg is null || string.IsNullOrEmpty(cfg.AccessToken))
        {
            return BadRequest(new ActionResultDto(false, "Sign in with Discord first."));
        }

        await _rpcManager.SendTestPresenceAsync(userId).ConfigureAwait(false);
        return Ok(new ActionResultDto(true, "Sending test presence for 30 seconds."));
    }

    [HttpGet("OAuth/Callback")]
    [AllowAnonymous]
    [Produces("text/html")]
    public async Task<IActionResult> OAuthCallback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        [FromQuery(Name = "error_description")] string? errorDescription,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            var msg = string.IsNullOrWhiteSpace(errorDescription) ? error : errorDescription;
            return HtmlResult("Discord authorization cancelled", msg, null, success: false);
        }

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
        {
            return HtmlResult("Invalid callback", "Missing authorization code or state parameter.", null, success: false);
        }

        var pending = _oauthClient.ConsumeSession(state);
        if (pending is null)
        {
            return HtmlResult(
                "Authorization expired",
                "This Discord sign-in session expired or was already used. Please go back to Jellyfin and try again.",
                null,
                success: false);
        }

        var tokenResult = await _oauthClient.ExchangeCodeAsync(
            pending.ClientId,
            code,
            pending.CodeVerifier,
            pending.RedirectUri,
            cancellationToken).ConfigureAwait(false);

        if (!tokenResult.Ok || string.IsNullOrEmpty(tokenResult.AccessToken))
        {
            return HtmlResult(
                "Authorization failed",
                tokenResult.Error ?? "Could not exchange authorization code with Discord.",
                pending.ReturnUrl,
                success: false);
        }

        var (userOk, displayName, userErr) = await _discordApi.FetchCurrentUserAsync(
            tokenResult.AccessToken,
            cancellationToken).ConfigureAwait(false);

        if (!userOk)
        {
            return HtmlResult(
                "Could not read Discord profile",
                userErr ?? "Discord rejected the access token.",
                pending.ReturnUrl,
                success: false);
        }

        Plugin.Instance?.UpdateConfig(cfg =>
        {
            var u = Plugin.GetOrCreateUser(cfg, pending.UserId);
            u.AccessToken = tokenResult.AccessToken;
            u.RefreshToken = tokenResult.RefreshToken;
            u.TokenExpiresAtMs = tokenResult.ExpiresAtMs;
            u.OAuthClientId = tokenResult.ClientId;
            u.DiscordUsername = displayName;
            return u;
        });

        await _rpcManager.ReloadUserAsync(pending.UserId).ConfigureAwait(false);

        return HtmlResult(
            "Discord connected",
            $"Connected as {displayName}. Redirecting back to Jellyfin…",
            pending.ReturnUrl,
            success: true);
    }

    [HttpGet("Admin/Settings")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<GlobalSettingsDto> GetGlobalSettings()
    {
        var cfg = Plugin.Instance?.ReadConfigSnapshot() ?? new PluginConfiguration();
        return Ok(new GlobalSettingsDto(
            cfg.DefaultApplicationId,
            cfg.DefaultAppName,
            cfg.PublicServerUrl,
            cfg.OAuthRedirectUri,
            cfg.FallbackLogoUrl,
            cfg.EnablePluginPages,
            _pluginPages.IsPluginPagesInstalled()));
    }

    [HttpPost("Admin/Settings")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<GlobalSettingsDto>> UpdateGlobalSettings([FromBody] UpdateGlobalSettingsRequest request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, "Plugin not initialized.");
        }

        var appId = request.DefaultApplicationId?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(appId) && !DiscordPresenceFormatter.IsValidAppId(appId))
        {
            return BadRequest(new ActionResultDto(false, "Default Application ID must be 16-24 digits."));
        }

        var pubUrl = request.PublicServerUrl?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(pubUrl) && !IsHttpUrl(pubUrl))
        {
            return BadRequest(new ActionResultDto(false, "Public Server URL must be a valid http:// or https:// URL."));
        }

        var redirectOverride = request.OAuthRedirectUri?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(redirectOverride) && !IsHttpUrl(redirectOverride))
        {
            return BadRequest(new ActionResultDto(false, "OAuth Redirect URI must be a valid http:// or https:// URL."));
        }

        var logoUrl = request.FallbackLogoUrl?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(logoUrl) && !IsHttpUrl(logoUrl))
        {
            return BadRequest(new ActionResultDto(false, "Fallback Logo URL must be a valid http:// or https:// URL."));
        }

        plugin.UpdateConfig(cfg =>
        {
            cfg.DefaultApplicationId = appId;
            cfg.DefaultAppName = string.IsNullOrWhiteSpace(request.DefaultAppName) ? "Jellyfin" : request.DefaultAppName.Trim();
            cfg.PublicServerUrl = pubUrl.TrimEnd('/');
            cfg.OAuthRedirectUri = redirectOverride;
            cfg.FallbackLogoUrl = string.IsNullOrEmpty(logoUrl) ? PluginConfiguration.BuiltInFallbackLogoUrl : logoUrl;
            cfg.EnablePluginPages = request.EnablePluginPages;
        });

        _artworkResolver.Clear();
        _pluginPages.SyncRegistration();
        await _rpcManager.ReloadAllUsersAsync().ConfigureAwait(false);

        return GetGlobalSettings();
    }

    [HttpGet("Admin/Users")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<IEnumerable<UserSettingsDto>> GetAllUsers()
    {
        var users = _userManager.GetUsers()
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(u => BuildUserDto(u.Id, u.Username))
            .ToList();
        return Ok(users);
    }

    [HttpGet("Admin/Users/{userId:guid}")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<UserSettingsDto> GetUserSettings(Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        return Ok(BuildUserDto(user.Id, user.Username));
    }

    [HttpPost("Admin/Users/{userId:guid}")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<UserSettingsDto>> UpdateUserSettings(
        Guid userId,
        [FromBody] UpdateUserSettingsRequest request)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        var (ok, error, dto) = await SaveUserSettingsAsync(userId, request).ConfigureAwait(false);
        if (!ok)
        {
            return BadRequest(new ActionResultDto(false, error ?? "Invalid settings."));
        }

        return Ok(dto);
    }

    [HttpPost("Admin/Users/{userId:guid}/OAuth/Start")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<StartOAuthResponse> StartUserOAuth(Guid userId, [FromBody] StartOAuthRequest? request)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        return StartOAuthForUser(userId, request);
    }

    [HttpPost("Admin/Users/{userId:guid}/Disconnect")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<ActionResultDto>> DisconnectUser(Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        await ClearUserAuthAsync(userId).ConfigureAwait(false);
        return Ok(new ActionResultDto(true, "Discord disconnected."));
    }

    [HttpPost("Admin/Users/{userId:guid}/Test")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<ActionResultDto>> TestUser(Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        var cfg = Plugin.Instance?.GetUserConfigSnapshot(userId);
        if (cfg is null || string.IsNullOrEmpty(cfg.AccessToken))
        {
            return BadRequest(new ActionResultDto(false, "Sign in with Discord for this user first."));
        }

        await _rpcManager.SendTestPresenceAsync(userId).ConfigureAwait(false);
        return Ok(new ActionResultDto(true, "Sending test presence for 30 seconds."));
    }

    private ActionResult<StartOAuthResponse> StartOAuthForUser(Guid userId, StartOAuthRequest? request)
    {
        var global = Plugin.Instance?.ReadConfigSnapshot() ?? new PluginConfiguration();
        var userCfg = global.Users.FirstOrDefault(x => x.UserId == userId);
        var clientId = ResolveClientId(global, userCfg);
        if (string.IsNullOrEmpty(clientId))
        {
            return BadRequest(new ActionResultDto(
                false,
                "Set a Default Discord Application ID in Dashboard → Plugins → Discord RPC (or a Custom Application ID) before signing in."));
        }
        var redirectUri = ResolveRedirectUri(global, request?.Origin);
        var returnUrl = SanitizeReturnUrl(request?.ReturnUrl);
        var (authorizeUrl, usedRedirect) = _oauthClient.CreateSession(userId, clientId, redirectUri, returnUrl);
        return Ok(new StartOAuthResponse(authorizeUrl, usedRedirect));
    }

    private async Task<(bool Ok, string? Error, UserSettingsDto? Dto)> SaveUserSettingsAsync(
        Guid userId,
        UpdateUserSettingsRequest request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return (false, "Plugin not initialized.", null);
        }

        var customAppId = request.CustomApplicationId?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(customAppId) && !DiscordPresenceFormatter.IsValidAppId(customAppId))
        {
            return (false, "Custom Application ID must be 16-24 digits (or leave empty for server default).", null);
        }

        var mode = string.Equals(request.StatusDisplayMode, "title", StringComparison.OrdinalIgnoreCase)
            ? "title"
            : "app";

        plugin.UpdateConfig(cfg =>
        {
            var u = Plugin.GetOrCreateUser(cfg, userId);
            u.CustomApplicationId = customAppId;
            u.Enabled = request.Enabled;
            u.ShowWhenPaused = request.ShowWhenPaused;
            u.ShowProgressBar = request.ShowProgressBar;
            u.ShowArtwork = request.ShowArtwork;
            u.StatusDisplayMode = mode;
            u.ShowClientName = request.ShowClientName;
            u.IgnoredClients = request.IgnoredClients?.Trim() ?? string.Empty;
            return u;
        });

        await _rpcManager.ReloadUserAsync(userId).ConfigureAwait(false);
        return (true, null, BuildUserDto(userId));
    }

    private async Task ClearUserAuthAsync(Guid userId)
    {
        Plugin.Instance?.UpdateConfig(cfg =>
        {
            var u = cfg.Users.FirstOrDefault(x => x.UserId == userId);
            if (u is not null)
            {
                u.AccessToken = string.Empty;
                u.RefreshToken = string.Empty;
                u.TokenExpiresAtMs = 0;
                u.OAuthClientId = string.Empty;
                u.DiscordUsername = string.Empty;
            }
        });

        await _rpcManager.DisconnectUserAsync(userId).ConfigureAwait(false);
    }

    private string ResolveRedirectUri(PluginConfiguration global, string? requestOrigin)
    {
        if (!string.IsNullOrWhiteSpace(global.OAuthRedirectUri))
        {
            return global.OAuthRedirectUri.Trim();
        }

        if (!string.IsNullOrWhiteSpace(global.PublicServerUrl))
        {
            return $"{global.PublicServerUrl.Trim().TrimEnd('/')}/DiscordRpc/OAuth/Callback";
        }

        if (!string.IsNullOrWhiteSpace(requestOrigin) &&
            Uri.TryCreate(requestOrigin.Trim(), UriKind.Absolute, out var originUri) &&
            (originUri.Scheme == Uri.UriSchemeHttp || originUri.Scheme == Uri.UriSchemeHttps))
        {
            return $"{originUri.GetLeftPart(UriPartial.Authority)}{Request.PathBase}/DiscordRpc/OAuth/Callback";
        }

        return $"{Request.Scheme}://{Request.Host}{Request.PathBase}/DiscordRpc/OAuth/Callback";
    }

    private static string ResolveClientId(PluginConfiguration global, UserDiscordConfig? userCfg)
    {
        if (userCfg is not null && DiscordPresenceFormatter.IsValidAppId(userCfg.CustomApplicationId))
        {
            return userCfg.CustomApplicationId.Trim();
        }

        return DiscordPresenceFormatter.IsValidAppId(global.DefaultApplicationId)
            ? global.DefaultApplicationId.Trim()
            : string.Empty;
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string SanitizeReturnUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "/web/";
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return uri.ToString();
        }

        return "/web/";
    }

    private ContentResult HtmlResult(string title, string message, string? returnUrl, bool success)
    {
        var encTitle = WebUtility.HtmlEncode(title);
        var encMsg = WebUtility.HtmlEncode(message);
        var accent = success ? "#23A55A" : "#DA373C";
        var safeBack = !string.IsNullOrEmpty(returnUrl) ? WebUtility.HtmlEncode(returnUrl) : "/web/";
        var redirectMeta = success && !string.IsNullOrEmpty(returnUrl)
            ? $"<meta http-equiv=\"refresh\" content=\"2;url={safeBack}\" />"
            : string.Empty;

        var html =
            "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\" />" +
            "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\" />" +
            redirectMeta +
            $"<title>{encTitle}</title>" +
            "<style>body{margin:0;background:#101010;color:#fff;font-family:system-ui,-apple-system,Segoe UI,Roboto,sans-serif;display:flex;align-items:center;justify-content:center;min-height:100vh;padding:24px;box-sizing:border-box}" +
            ".card{max-width:460px;width:100%;background:#1b1b1f;border:1px solid rgba(255,255,255,.1);border-top:4px solid " + accent + ";border-radius:12px;padding:28px;text-align:center}" +
            "h1{margin:0 0 10px;font-size:22px}p{margin:0 0 22px;color:#b5bac1;line-height:1.5}" +
            "a{display:inline-block;padding:10px 20px;border-radius:8px;background:#5865F2;color:#fff;text-decoration:none;font-weight:600}</style>" +
            $"</head><body><div class=\"card\"><h1>{encTitle}</h1><p>{encMsg}</p><a href=\"{safeBack}\">Back to Jellyfin</a></div></body></html>";

        return Content(html, "text/html; charset=utf-8");
    }

    private UserSettingsDto BuildUserDto(Guid userId, string? knownUsername = null)
    {
        var global = Plugin.Instance?.ReadConfigSnapshot() ?? new PluginConfiguration();
        var cfg = global.Users.FirstOrDefault(x => x.UserId == userId) ?? new UserDiscordConfig { UserId = userId };
        var username = knownUsername ?? _userManager.GetUserById(userId)?.Username ?? userId.ToString("N");

        return new UserSettingsDto(
            userId,
            username,
            !string.IsNullOrEmpty(cfg.AccessToken),
            cfg.DiscordUsername,
            _rpcManager.GetStatus(userId),
            cfg.TokenExpiresAtMs,
            cfg.Enabled,
            cfg.ShowWhenPaused,
            cfg.ShowProgressBar,
            cfg.ShowArtwork,
            string.Equals(cfg.StatusDisplayMode, "title", StringComparison.OrdinalIgnoreCase) ? "title" : "app",
            cfg.ShowClientName,
            cfg.CustomApplicationId,
            cfg.IgnoredClients,
            global.DefaultApplicationId,
            global.DefaultAppName);
    }

    private Guid GetCurrentUserId()
    {
        var claimVal = User.FindFirst("Jellyfin-UserId")?.Value
                       ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                       ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(claimVal, out var id) ? id : Guid.Empty;
    }
}
