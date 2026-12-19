using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Web;

/// <summary>
/// Makes jellyfin-web load the Clipper client script, preferably through the File Transformation plugin
/// (no files are modified), otherwise by adding a script tag to index.html.
/// </summary>
public sealed class ScriptInjectionService : IHostedService
{
    /// <summary>
    /// Id of our transformation registered with File Transformation.
    /// </summary>
    public static readonly Guid TransformationId = Guid.Parse("2d35383e-c375-4dc1-8b76-8440bcffaab1");

    private readonly IApplicationPaths _paths;
    private readonly ILogger<ScriptInjectionService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScriptInjectionService"/> class.
    /// </summary>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public ScriptInjectionService(IApplicationPaths paths, ILogger<ScriptInjectionService> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// Gets the version string appended to the script URL.
    /// </summary>
    internal static string ScriptVersion => Plugin.Instance?.ScriptVersion ?? "1";

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (TryRegisterWithFileTransformation())
        {
            _logger.LogInformation("Clipper: client script registered with the File Transformation plugin");

            // Undo an earlier direct injection so the script is not loaded twice.
            IndexHtmlInjector.TryRemove(_paths.WebPath, _logger);
            return Task.CompletedTask;
        }

        if (Plugin.Instance?.Configuration.InjectIntoIndexHtml ?? true)
        {
            if (IndexHtmlInjector.TryInject(_paths.WebPath, ScriptVersion, _logger))
            {
                _logger.LogInformation("Clipper: client script added to jellyfin-web index.html");
            }
        }
        else
        {
            IndexHtmlInjector.TryRemove(_paths.WebPath, _logger);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private bool TryRegisterWithFileTransformation()
    {
        try
        {
            // File Transformation lives in another load context, so it is called through reflection.
            var assembly = AssemblyLoadContext.All
                .SelectMany(context => context.Assemblies)
                .FirstOrDefault(a => a.FullName?.Contains(".FileTransformation", StringComparison.Ordinal) ?? false);

            var register = assembly?.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface")?.GetMethod("RegisterTransformation");
            var payloadType = register?.GetParameters().FirstOrDefault()?.ParameterType;

            // The payload is a Newtonsoft JObject; build it with JObject.Parse so we need no Newtonsoft reference.
            var parse = payloadType?.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            if (register is null || parse is null)
            {
                return false;
            }

            var json = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["id"] = TransformationId.ToString(),
                ["fileNamePattern"] = "index.html",
                ["callbackAssembly"] = typeof(ScriptInjectionService).Assembly.FullName,
                ["callbackClass"] = typeof(FileTransformationCallbacks).FullName,
                ["callbackMethod"] = nameof(FileTransformationCallbacks.TransformIndexHtml)
            });

            register.Invoke(null, [parse.Invoke(null, [json])]);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Clipper: registering with File Transformation failed, falling back to index.html");
            return false;
        }
    }
}

/// <summary>
/// Callbacks invoked by the File Transformation plugin.
/// </summary>
public static class FileTransformationCallbacks
{
    /// <summary>
    /// Adds the Clipper script tag to index.html as it is served.
    /// </summary>
    /// <param name="payload">The file contents.</param>
    /// <returns>The transformed file.</returns>
    public static string TransformIndexHtml(TransformationPayload payload)
        => IndexHtmlInjector.InjectInto(payload.Contents ?? string.Empty, ScriptInjectionService.ScriptVersion);
}

/// <summary>
/// The payload File Transformation passes to callbacks.
/// </summary>
public sealed class TransformationPayload
{
    /// <summary>
    /// Gets or sets the current file contents.
    /// </summary>
    [JsonPropertyName("contents")]
    public string? Contents { get; set; }
}
