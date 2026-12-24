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
    private readonly DiscordApiClient _discordApi;
    private readonly DiscordRpcManager _rpcManager;
    private readonly DiscordArtworkResolver _artworkResolver;
    private readonly PluginPagesRegistrar _pluginPages;

    public DiscordRpcController(
        IUserManager userManager,
        DiscordApiClient discordApi,
        DiscordRpcManager rpcManager,
        DiscordArtworkResolver artworkResolver,
        PluginPagesRegistrar pluginPages)
    {
        _userManager = userManager;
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
        var resourceName = "Jellyfin.Plugin.DiscordRpc.Web.userPage.html";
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
    public async Task<ActionResult<UserSettingsDto>> UpdateMySettings(
        [FromBody] UpdateUserSettingsRequest request,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId == Guid.Empty)
        {
            return Unauthorized();
        }

        var (ok, error, dto) = await SaveUserSettingsAsync(userId, request, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return BadRequest(new ActionResultDto(false, error ?? "Invalid settings."));
        }

        return Ok(dto);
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

        await ClearUserTokenAsync(userId).ConfigureAwait(false);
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
        if (cfg is null || string.IsNullOrEmpty(cfg.DiscordToken))
        {
            return BadRequest(new ActionResultDto(false, "Link your Discord token first."));
        }

        await _rpcManager.SendTestPresenceAsync(userId).ConfigureAwait(false);
        return Ok(new ActionResultDto(true, "Sending test presence for 30 seconds."));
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
        if (!string.IsNullOrEmpty(pubUrl) && !Uri.TryCreate(pubUrl, UriKind.Absolute, out _))
        {
            return BadRequest(new ActionResultDto(false, "Public Server URL must be a valid http:// or https:// URL."));
        }

        var logoUrl = request.FallbackLogoUrl?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(logoUrl) && !Uri.TryCreate(logoUrl, UriKind.Absolute, out _))
        {
            return BadRequest(new ActionResultDto(false, "Fallback Logo URL must be a valid URL."));
        }

        plugin.UpdateConfig(cfg =>
        {
            cfg.DefaultApplicationId = string.IsNullOrEmpty(appId) ? PluginConfiguration.BuiltInApplicationId : appId;
            cfg.DefaultAppName = string.IsNullOrWhiteSpace(request.DefaultAppName) ? "Jellyfin" : request.DefaultAppName.Trim();
            cfg.PublicServerUrl = pubUrl.TrimEnd('/');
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
        [FromBody] UpdateUserSettingsRequest request,
        CancellationToken cancellationToken)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        var (ok, error, dto) = await SaveUserSettingsAsync(userId, request, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return BadRequest(new ActionResultDto(false, error ?? "Invalid settings."));
        }

        return Ok(dto);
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

        await ClearUserTokenAsync(userId).ConfigureAwait(false);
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
        if (cfg is null || string.IsNullOrEmpty(cfg.DiscordToken))
        {
            return BadRequest(new ActionResultDto(false, "Link a Discord token for this user first."));
        }

        await _rpcManager.SendTestPresenceAsync(userId).ConfigureAwait(false);
        return Ok(new ActionResultDto(true, "Sending test presence for 30 seconds."));
    }

    private async Task<(bool Ok, string? Error, UserSettingsDto? Dto)> SaveUserSettingsAsync(
        Guid userId,
        UpdateUserSettingsRequest request,
        CancellationToken cancellationToken)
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

        string? newToken = null;
        string? newDiscordUsername = null;
        if (!string.IsNullOrWhiteSpace(request.DiscordToken))
        {
            var sanitized = DiscordPresenceFormatter.SanitizeToken(request.DiscordToken);
            if (string.IsNullOrEmpty(sanitized))
            {
                return (false, "Discord token format is invalid.", null);
            }

            var (valid, displayName, error) = await _discordApi.ValidateTokenAsync(sanitized, cancellationToken).ConfigureAwait(false);
            if (!valid)
            {
                return (false, error ?? "Discord rejected this token.", null);
            }

            newToken = sanitized;
            newDiscordUsername = displayName;
        }

        var mode = string.Equals(request.StatusDisplayMode, "title", StringComparison.OrdinalIgnoreCase)
            ? "title"
            : "app";

        plugin.UpdateConfig(cfg =>
        {
            var u = Plugin.GetOrCreateUser(cfg, userId);
            if (newToken is not null)
            {
                u.DiscordToken = newToken;
                u.DiscordUsername = newDiscordUsername ?? string.Empty;
            }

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

    private async Task ClearUserTokenAsync(Guid userId)
    {
        Plugin.Instance?.UpdateConfig(cfg =>
        {
            var u = cfg.Users.FirstOrDefault(x => x.UserId == userId);
            if (u is not null)
            {
                u.DiscordToken = string.Empty;
                u.DiscordUsername = string.Empty;
            }
        });

        await _rpcManager.DisconnectUserAsync(userId).ConfigureAwait(false);
    }

    private UserSettingsDto BuildUserDto(Guid userId, string? knownUsername = null)
    {
        var global = Plugin.Instance?.ReadConfigSnapshot() ?? new PluginConfiguration();
        var cfg = global.Users.FirstOrDefault(x => x.UserId == userId) ?? new UserDiscordConfig { UserId = userId };
        var username = knownUsername ?? _userManager.GetUserById(userId)?.Username ?? userId.ToString("N");

        return new UserSettingsDto(
            userId,
            username,
            !string.IsNullOrEmpty(cfg.DiscordToken),
            cfg.DiscordUsername,
            _rpcManager.GetStatus(userId),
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
