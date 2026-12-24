using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordRpc.Services;

/// <summary>
/// Optional integration with IAmParadox27's Plugin Pages (v3+).
/// Uses reflection so the plugin works with or without Plugin Pages installed.
/// </summary>
public sealed class PluginPagesRegistrar
{
    public const string PageId = "jellyfin_discord_rpc";
    private const string PageJson =
        "{\"Id\":\"jellyfin_discord_rpc\",\"Url\":\"/DiscordRpc/UserPage\",\"DisplayText\":\"Discord RPC\",\"Icon\":\"chat\",\"Version\":1}";

    private readonly ILogger<PluginPagesRegistrar> _logger;

    public PluginPagesRegistrar(ILogger<PluginPagesRegistrar> logger)
    {
        _logger = logger;
    }

    public bool IsPluginPagesInstalled() => FindPluginInterfaceType() is not null;

    public void SyncRegistration()
    {
        var enabled = Plugin.Instance?.ReadConfigSnapshot().EnablePluginPages ?? true;
        if (enabled)
        {
            Register();
        }
        else
        {
            Unregister();
        }
    }

    public void Register()
    {
        try
        {
            var iface = FindPluginInterfaceType();
            if (iface is null)
            {
                _logger.LogInformation("Plugin Pages not detected; Discord RPC remains available in Admin Dashboard.");
                return;
            }

            var registerMethod = iface.GetMethod("RegisterPage", BindingFlags.Public | BindingFlags.Static);
            if (registerMethod is null)
            {
                return;
            }

            var parameters = registerMethod.GetParameters();
            if (parameters.Length != 1)
            {
                return;
            }

            // Use Newtonsoft.Json.Linq.JObject from the Plugin Pages assembly load context
            var paramType = parameters[0].ParameterType;
            var parseMethod = paramType.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            if (parseMethod is null)
            {
                return;
            }

            var jObject = parseMethod.Invoke(null, [PageJson]);
            if (jObject is null)
            {
                return;
            }

            // Ensure idempotent re-registration when called again after startup
            var removeMethod = iface.GetMethod("RemovePage", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            removeMethod?.Invoke(null, [PageId]);

            registerMethod.Invoke(null, [jObject]);
            _logger.LogInformation("Registered Discord RPC user page with Plugin Pages.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to register page with Plugin Pages.");
        }
    }

    public void Unregister()
    {
        try
        {
            var iface = FindPluginInterfaceType();
            var removeMethod = iface?.GetMethod("RemovePage", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            removeMethod?.Invoke(null, [PageId]);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to unregister page from Plugin Pages.");
        }
    }

    private static Type? FindPluginInterfaceType()
    {
        var asm = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, "Jellyfin.Plugin.PluginPages", StringComparison.OrdinalIgnoreCase));
        return asm?.GetTypes().FirstOrDefault(t => string.Equals(t.Name, "PluginInterface", StringComparison.Ordinal));
    }
}
