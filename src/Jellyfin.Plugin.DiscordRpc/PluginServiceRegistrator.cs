using Jellyfin.Plugin.DiscordRpc.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.DiscordRpc;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<DiscordOAuthClient>();
        serviceCollection.AddSingleton<DiscordApiClient>();
        serviceCollection.AddSingleton<DiscordArtworkResolver>();
        serviceCollection.AddSingleton<DiscordRpcManager>();
        serviceCollection.AddSingleton<PluginPagesRegistrar>();
        serviceCollection.AddHostedService<PlaybackSessionMonitor>();
    }
}
