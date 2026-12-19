using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.Clipper.Clipping;

/// <summary>
/// Where a clip ends up on disk.
/// </summary>
/// <param name="Directory">Directory the clip is written to.</param>
/// <param name="FilePath">Full path of the clip.</param>
/// <param name="NfoPath">Full path of the clip's .nfo file.</param>
public sealed record ClipDestination(string Directory, string FilePath, string NfoPath);

/// <summary>
/// File name and path helpers.
/// </summary>
public static class ClipPaths
{
    private const int MaxNameLength = 120;

    // Characters that are invalid on at least one of Windows, macOS or Linux, so libraries stay portable.
    private static readonly char[] _invalidChars =
        Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).Distinct().ToArray();

    // Jellyfin's extras naming rules (Emby.Naming NamingOptions.VideoExtraRules). Videos in folders with these names, or
    // with these names/suffixes, are treated as extras of another item and hidden from the library. A top-level "Clips"
    // folder in a home video library even sends the library scanner into an endless loop, so clips must never use them.
    private static readonly string[] _reservedFolderNames =
    [
        "trailers", "backdrops", "theme-music", "behind the scenes", "deleted scenes", "interviews", "scenes",
        "samples", "sample", "shorts", "featurettes", "extras", "extra", "other", "clips"
    ];

    private static readonly string[] _reservedFileNames = ["trailer", "sample", "theme"];

    private static readonly string[] _reservedSuffixes =
    [
        "-trailer", ".trailer", "_trailer", "- trailer", "-sample", ".sample", "_sample", "- sample", "-scene", "-clip",
        "-interview", "-behindthescenes", "-deleted", "-deletedscene", "-featurette", "-short", "-extra", "-other"
    ];

    /// <summary>
    /// Checks whether Jellyfin would treat a file or folder with this name as an extra rather than a library item.
    /// </summary>
    /// <param name="name">File name without extension, or folder name.</param>
    /// <returns>True when the name is reserved.</returns>
    public static bool IsReservedName(string name)
    {
        var n = name.Trim();
        return _reservedFolderNames.Contains(n, StringComparer.OrdinalIgnoreCase)
            || _reservedFileNames.Contains(n, StringComparer.OrdinalIgnoreCase)
            || _reservedSuffixes.Any(s => n.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Turns a user supplied title into a safe file name (without extension).
    /// </summary>
    /// <param name="title">The title.</param>
    /// <param name="fallback">Name used when nothing usable is left.</param>
    /// <returns>A safe name.</returns>
    public static string SanitizeFileName(string? title, string fallback = "Clip")
    {
        var sb = new StringBuilder();
        foreach (var c in (title ?? string.Empty).Normalize(NormalizationForm.FormC))
        {
            if (char.IsControl(c))
            {
                continue;
            }

            if (Array.IndexOf(_invalidChars, c) < 0)
            {
                sb.Append(c);
            }
            else if (c is '/' or '\\' or ':' or '|')
            {
                // Separators become spaces ("a/b" -> "a b"); everything else (?, *, ", <, >) is dropped.
                sb.Append(' ');
            }
        }

        // Collapse whitespace, strip leading/trailing dots and spaces (problematic on Windows/SMB shares).
        var name = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().Trim('.').Trim();

        if (name.Length > MaxNameLength)
        {
            name = name[..MaxNameLength].TrimEnd('.', ' ');
        }

        if (name.Length == 0 || IsReservedWindowsName(name))
        {
            return fallback;
        }

        return name;
    }

    /// <summary>
    /// Sanitizes a relative folder such as "Clips" or "Clips/Funny". Returns an empty string for the library root.
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <returns>A safe relative path.</returns>
    public static string SanitizeRelativeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return string.Empty;
        }

        var segments = folder
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0 && s != "." && s != "..")
            .Select(s => SanitizeFileName(s, string.Empty))
            .Where(s => s.Length > 0)
            .Select(s => IsReservedName(s) ? "Saved " + s : s);

        return Path.Combine(segments.ToArray());
    }

    /// <summary>
    /// Works out a free destination for a new clip inside a library location.
    /// Movie libraries get one folder per clip (Clips/Title/Title.mp4), which is how Jellyfin expects movies to be laid out;
    /// everything else gets flat files (Clips/Title.mp4).
    /// </summary>
    /// <param name="libraryLocation">The library folder.</param>
    /// <param name="clipsFolder">Configured relative folder.</param>
    /// <param name="title">Clip title.</param>
    /// <param name="extension">File extension including the dot.</param>
    /// <param name="folderPerClip">Whether each clip gets its own folder.</param>
    /// <returns>The destination.</returns>
    public static ClipDestination Resolve(string libraryLocation, string? clipsFolder, string title, string extension, bool folderPerClip)
    {
        var root = Path.GetFullPath(libraryLocation);
        var relative = SanitizeRelativeFolder(clipsFolder);
        var baseDir = relative.Length == 0 ? root : Path.GetFullPath(Path.Combine(root, relative));

        if (!IsInside(root, baseDir))
        {
            throw new InvalidOperationException("The clips folder must be inside the library folder.");
        }

        var name = SanitizeFileName(title);
        if (IsReservedName(name))
        {
            // e.g. "Trailer" or "Best bit-clip"; the exact title still goes into the metadata and .nfo.
            name += " (clip)";
        }

        for (var n = 1; n < 10000; n++)
        {
            var candidate = n == 1 ? name : string.Format(CultureInfo.InvariantCulture, "{0} ({1})", name, n);
            var dir = folderPerClip ? Path.Combine(baseDir, candidate) : baseDir;
            var file = Path.Combine(dir, candidate + extension);
            var nfo = Path.Combine(dir, candidate + ".nfo");

            var taken = folderPerClip
                ? System.IO.Directory.Exists(dir) || File.Exists(dir)
                : File.Exists(file) || File.Exists(nfo) || AnyVideoWithSameName(dir, candidate);

            if (!taken)
            {
                return new ClipDestination(dir, file, nfo);
            }
        }

        throw new IOException("Could not find a free file name for the clip.");
    }

    /// <summary>
    /// Checks whether <paramref name="path"/> is <paramref name="root"/> or below it.
    /// </summary>
    /// <param name="root">The root.</param>
    /// <param name="path">The path to check.</param>
    /// <returns>True when inside.</returns>
    public static bool IsInside(string root, string path)
    {
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return p.Equals(r, comparison) || p.StartsWith(r + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>
    /// Formats seconds as h:mm:ss or m:ss.
    /// </summary>
    /// <param name="seconds">The value.</param>
    /// <returns>The formatted value.</returns>
    public static string FormatTimestamp(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return t.TotalHours >= 1
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", t.Minutes, t.Seconds);
    }

    private static bool AnyVideoWithSameName(string dir, string name)
    {
        // "Title.mkv" next to a new "Title.mp4" would be merged into one item with two versions.
        if (!System.IO.Directory.Exists(dir))
        {
            return false;
        }

        try
        {
            return System.IO.Directory.EnumerateFiles(dir, name + ".*").Any();
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool IsReservedWindowsName(string name)
    {
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(stem[3]));
    }
}
