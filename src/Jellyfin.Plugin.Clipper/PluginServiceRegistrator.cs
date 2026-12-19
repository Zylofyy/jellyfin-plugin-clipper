using Jellyfin.Plugin.Clipper.Clipping;
using Jellyfin.Plugin.Clipper.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Clipper;

/// <summary>
/// Registers the plugin's services.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<FfmpegRunner>();
        serviceCollection.AddSingleton<ClipJobManager>();
        serviceCollection.AddHostedService<ScriptInjectionService>();
    }
}
