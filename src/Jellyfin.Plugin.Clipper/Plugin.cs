using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Clipper.Configuration;
using Jellyfin.Plugin.Clipper.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper;

/// <summary>
/// The Clipper plugin: adds a "Create clip" button to the web video player.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// The plugin id.
    /// </summary>
    public const string PluginId = "d397c4b8-86c9-41bf-af83-6f43ce3f36d4";

    private readonly IApplicationPaths _applicationPaths;
    private readonly ILogger<Plugin> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    /// <param name="xmlSerializer">Instance of the <see cref="IXmlSerializer"/> interface.</param>
    /// <param name="logger">The logger.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin> logger)
        : base(applicationPaths, xmlSerializer)
    {
        _applicationPaths = applicationPaths;
        _logger = logger;
        Instance = this;
        MigrateConfiguration();
    }

    /// <summary>
    /// Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Clipper";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse(PluginId);

    /// <inheritdoc />
    public override string Description => "Cut clips out of whatever you are watching and save them into a library.";

    /// <summary>
    /// Gets a short version string used to bust client caches of the injected script.
    /// </summary>
    public string ScriptVersion => Version.ToString();

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "Clipper",
                EnableInMainMenu = false,
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html"
            }
        ];
    }

    private void MigrateConfiguration()
    {
        var config = Configuration;
        if (config.ConfigVersion >= 1)
        {
            return;
        }

        // 1.0.x capped clips at 10 minutes by default. Clips are unlimited now; keep a limit an admin chose themselves.
        if (config.MaxClipLengthSeconds == 600)
        {
            config.MaxClipLengthSeconds = 0;
            _logger.LogInformation("Clipper: removed the old default 10 minute clip length limit");
        }

        config.ConfigVersion = 1;
        SaveConfiguration();
    }

    /// <inheritdoc />
    public override void OnUninstalling()
    {
        // Leave jellyfin-web's index.html exactly as we found it.
        IndexHtmlInjector.TryRemove(_applicationPaths.WebPath, _logger);
        base.OnUninstalling();
    }
}
