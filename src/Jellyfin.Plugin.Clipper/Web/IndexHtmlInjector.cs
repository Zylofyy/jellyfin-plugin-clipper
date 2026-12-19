using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Web;

/// <summary>
/// Adds the Clipper script tag to jellyfin-web's index.html (as it is served, see <see cref="ClientScriptMiddleware"/>),
/// and removes the tag Clipper 1.0.0 wrote into the file on disk.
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
    /// Removes a Clipper script tag from index.html on disk. Only writes when there is one.
    /// </summary>
    /// <param name="webPath">jellyfin-web folder.</param>
    /// <param name="logger">Logger.</param>
    public static void TryRemove(string webPath, ILogger logger)
    {
        if (string.IsNullOrEmpty(webPath))
        {
            return;
        }

        var indexPath = Path.Combine(webPath, "index.html");
        try
        {
            if (!File.Exists(indexPath))
            {
                return;
            }

            var html = File.ReadAllText(indexPath);
            var cleaned = RemoveFrom(html);
            if (!string.Equals(html, cleaned, StringComparison.Ordinal))
            {
                File.WriteAllText(indexPath, cleaned);
                logger.LogInformation("Clipper: removed the old Clipper script tag from {Path}", indexPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Clipper could not remove its old script tag from {Path}: {Message}", indexPath, ex.Message);
        }
    }

    [GeneratedRegex(@"<script[^>]*\bdata-clipper-plugin\b[^>]*>\s*</script>", RegexOptions.IgnoreCase)]
    private static partial Regex ExistingTag();
}
