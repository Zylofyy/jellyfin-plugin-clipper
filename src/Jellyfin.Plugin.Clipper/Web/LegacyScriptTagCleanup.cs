using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Web;

/// <summary>
/// Clipper 1.0.0 wrote its script tag into jellyfin-web's index.html on disk. The script is now added as the page is
/// served (<see cref="ClientScriptMiddleware"/>), so remove any tag left in the file.
/// </summary>
public sealed class LegacyScriptTagCleanup : IHostedService
{
    private readonly IApplicationPaths _paths;
    private readonly ILogger<LegacyScriptTagCleanup> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LegacyScriptTagCleanup"/> class.
    /// </summary>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public LegacyScriptTagCleanup(IApplicationPaths paths, ILogger<LegacyScriptTagCleanup> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        IndexHtmlInjector.TryRemove(_paths.WebPath, _logger);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
