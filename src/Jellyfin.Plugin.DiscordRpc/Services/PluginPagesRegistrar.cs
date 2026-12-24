using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordRpc.Services;

/// <summary>
/// Optional integration with IAmParadox27's Plugin Pages (v3+).
/// Resolves the live host's IPluginPagesManager via IServiceProvider so it never hits
/// a stale AssemblyLoadContext left behind by Jellyfin in-process restarts.
/// </summary>
public sealed class PluginPagesRegistrar
{
    public const string PageId = "jellyfin_discord_rpc";
    private const string PageJson =
        "{\"Id\":\"jellyfin_discord_rpc\",\"Url\":\"/DiscordRpc/UserPage\",\"DisplayText\":\"Discord RPC\",\"Icon\":\"chat\",\"Version\":1}";

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<PluginPagesRegistrar> _logger;

    public PluginPagesRegistrar(IServiceProvider serviceProvider, ILogger<PluginPagesRegistrar> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public bool IsPluginPagesInstalled() => FindLivePluginPages().Assembly is not null;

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
            var (asm, manager) = FindLivePluginPages();
            if (asm is null)
            {
                _logger.LogInformation("Plugin Pages not detected; Discord RPC remains available in Admin Dashboard.");
                return;
            }

            // Prefer invoking RegisterPluginPage directly on the live DI singleton manager
            if (manager is not null)
            {
                var pageType = asm.GetTypes().FirstOrDefault(t => string.Equals(t.Name, "PluginPage", StringComparison.Ordinal));
                var removeMethod = manager.GetType().GetMethod("RemovePage", [typeof(string)]);
                var regMethod = manager.GetType().GetMethod("RegisterPluginPage");
                if (pageType is not null && regMethod is not null)
                {
                    var page = Activator.CreateInstance(pageType);
                    if (page is not null)
                    {
                        pageType.GetProperty("Id")?.SetValue(page, PageId);
                        pageType.GetProperty("Url")?.SetValue(page, "/DiscordRpc/UserPage");
                        pageType.GetProperty("DisplayText")?.SetValue(page, "Discord RPC");
                        pageType.GetProperty("Icon")?.SetValue(page, "chat");
                        removeMethod?.Invoke(manager, [PageId]);
                        regMethod.Invoke(manager, [page]);
                        _logger.LogInformation(
                            "Registered Discord RPC user page with live Plugin Pages manager ({Version}).",
                            asm.GetName().Version);
                        return;
                    }
                }
            }

            // Fallback: PluginInterface.RegisterPage(JObject) on the resolved assembly
            var iface = asm.GetTypes().FirstOrDefault(t => string.Equals(t.Name, "PluginInterface", StringComparison.Ordinal));
            var registerMethod = iface?.GetMethod("RegisterPage", BindingFlags.Public | BindingFlags.Static);
            var parameters = registerMethod?.GetParameters();
            if (registerMethod is null || parameters is null || parameters.Length != 1)
            {
                return;
            }

            var parseMethod = parameters[0].ParameterType.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            var jObject = parseMethod?.Invoke(null, [PageJson]);
            if (jObject is null)
            {
                return;
            }

            var ifaceRemove = iface?.GetMethod("RemovePage", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            ifaceRemove?.Invoke(null, [PageId]);
            registerMethod.Invoke(null, [jObject]);
            _logger.LogInformation(
                "Registered Discord RPC user page via PluginInterface ({Version}).",
                asm.GetName().Version);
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
            var (asm, manager) = FindLivePluginPages();
            if (asm is null)
            {
                return;
            }

            if (manager is not null)
            {
                var removeMethod = manager.GetType().GetMethod("RemovePage", [typeof(string)]);
                if (removeMethod is not null)
                {
                    removeMethod.Invoke(manager, [PageId]);
                    return;
                }
            }

            var iface = asm.GetTypes().FirstOrDefault(t => string.Equals(t.Name, "PluginInterface", StringComparison.Ordinal));
            var ifaceRemove = iface?.GetMethod("RemovePage", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            ifaceRemove?.Invoke(null, [PageId]);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to unregister page from Plugin Pages.");
        }
    }

    private (Assembly? Assembly, object? Manager) FindLivePluginPages()
    {
        var candidates = AssemblyLoadContext.All
            .SelectMany(c => c.Assemblies)
            .Where(a => string.Equals(a.GetName().Name, "Jellyfin.Plugin.PluginPages", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();

        foreach (var asm in candidates)
        {
            Type? ifaceType;
            try
            {
                ifaceType = asm.GetTypes().FirstOrDefault(t => string.Equals(t.Name, "IPluginPagesManager", StringComparison.Ordinal));
            }
            catch (ReflectionTypeLoadException ex)
            {
                ifaceType = ex.Types.FirstOrDefault(t => t is not null && string.Equals(t.Name, "IPluginPagesManager", StringComparison.Ordinal));
            }

            if (ifaceType is null)
            {
                continue;
            }

            var mgr = _serviceProvider.GetService(ifaceType);
            if (mgr is not null)
            {
                return (asm, mgr);
            }
        }

        return (candidates.LastOrDefault(), null);
    }
}
