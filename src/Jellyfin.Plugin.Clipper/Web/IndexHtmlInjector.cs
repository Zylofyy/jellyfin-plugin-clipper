using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Web;

/// <summary>
/// Adds the Clipper script tag to jellyfin-web's index.html.
/// </summary>
public static partial class IndexHtmlInjector
{
    private const string Marker = "data-clipper-plugin";

    /// <summary>
    /// Builds the script tag. The URL is relative to /web/ so it keeps working behind a base URL or reverse proxy.
    /// </summary>
    /// <param name="version">Cache-busting version.</param>
    /// <returns>The tag.</returns>
    public static string ScriptTag(string version)
        => "<script " + Marker + " defer=\"defer\" src=\"../Clipper/clipper.js?v=" + Uri.EscapeDataString(version) + "\"></script>";

    /// <summary>
    /// Returns <paramref name="html"/> with exactly one, current, Clipper script tag.
    /// </summary>
    /// <param name="html">The page.</param>
    /// <param name="version">Cache-busting version.</param>
    /// <returns>The patched page.</returns>
    public static string InjectInto(string html, string version)
    {
        var cleaned = RemoveFrom(html);
        var tag = ScriptTag(version);
        var bodyEnd = cleaned.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyEnd < 0 ? cleaned + tag : cleaned.Insert(bodyEnd, tag);
    }

    /// <summary>
    /// Removes any Clipper script tag from <paramref name="html"/>.
    /// </summary>
    /// <param name="html">The page.</param>
    /// <returns>The cleaned page.</returns>
    public static string RemoveFrom(string html) => ExistingTag().Replace(html, string.Empty);

    /// <summary>
    /// Writes the script tag into index.html on disk.
    /// </summary>
    /// <param name="webPath">jellyfin-web folder.</param>
    /// <param name="version">Cache-busting version.</param>
    /// <param name="logger">Logger.</param>
    /// <returns>True when index.html now contains the tag.</returns>
    public static bool TryInject(string webPath, string version, ILogger logger)
        => TryRewrite(webPath, html => InjectInto(html, version), logger, "add the Clipper script to");

    /// <summary>
    /// Removes the script tag from index.html on disk.
    /// </summary>
    /// <param name="webPath">jellyfin-web folder.</param>
    /// <param name="logger">Logger.</param>
    public static void TryRemove(string webPath, ILogger logger)
        => TryRewrite(webPath, RemoveFrom, logger, "remove the Clipper script from");

    private static bool TryRewrite(string webPath, Func<string, string> transform, ILogger logger, string action)
    {
        if (string.IsNullOrEmpty(webPath))
        {
            return false;
        }

        var indexPath = Path.Combine(webPath, "index.html");
        try
        {
            if (!File.Exists(indexPath))
            {
                logger.LogDebug("Clipper: {Path} does not exist (web client not hosted by this server?)", indexPath);
                return false;
            }

            var html = File.ReadAllText(indexPath);
            var updated = transform(html);
            if (!string.Equals(html, updated, StringComparison.Ordinal))
            {
                File.WriteAllText(indexPath, updated);
                logger.LogInformation("Clipper: updated {Path}", indexPath);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                "Clipper could not {Action} {Path} ({Message}). Install the File Transformation plugin, or load ../Clipper/clipper.js with a JavaScript injector plugin.",
                action,
                indexPath,
                ex.Message);
            return false;
        }
    }

    [GeneratedRegex(@"<script[^>]*\bdata-clipper-plugin\b[^>]*>\s*</script>", RegexOptions.IgnoreCase)]
    private static partial Regex ExistingTag();
}
