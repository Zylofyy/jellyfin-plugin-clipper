using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.Clipper.Chapters;

/// <summary>
/// A named region of a video's timeline.
/// </summary>
public sealed class ClipperChapter
{
    /// <summary>Gets or sets the chapter id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the chapter name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets where the chapter starts, in seconds.</summary>
    public double StartSeconds { get; set; }

    /// <summary>Gets or sets where the chapter ends, in seconds.</summary>
    public double EndSeconds { get; set; }
}

/// <summary>
/// Validation for chapters: inside the video, named, at least <see cref="MinLengthSeconds"/> long and never overlapping
/// another chapter. Chapters may touch (one ends exactly where the next starts) and may leave gaps.
/// </summary>
public static class ChapterRules
{
    /// <summary>
    /// The shortest chapter allowed.
    /// </summary>
    public const double MinLengthSeconds = 1;

    /// <summary>
    /// The longest chapter name allowed.
    /// </summary>
    public const int MaxNameLength = 200;

    // Tolerance for floating point times coming from the client.
    private const double Epsilon = 0.001;

    /// <summary>
    /// Validates and normalizes a chapter against the other chapters of the same video.
    /// </summary>
    /// <param name="candidate">The new or changed chapter. Its times are rounded to milliseconds and clamped to the video.</param>
    /// <param name="others">The video's chapters; an entry with the candidate's id is ignored.</param>
    /// <param name="durationSeconds">The video's duration, or 0 when unknown.</param>
    /// <param name="error">Why the chapter was rejected.</param>
    /// <returns>True when the chapter is valid.</returns>
    public static bool TryValidate(ClipperChapter candidate, IEnumerable<ClipperChapter> others, double durationSeconds, out string error)
    {
        error = string.Empty;
        candidate.Name = (candidate.Name ?? string.Empty).Trim();

        if (candidate.Name.Length == 0)
        {
            error = "Give the chapter a name.";
            return false;
        }

        if (candidate.Name.Length > MaxNameLength)
        {
            error = string.Format(CultureInfo.InvariantCulture, "Chapter names can be at most {0} characters.", MaxNameLength);
            return false;
        }

        if (!double.IsFinite(candidate.StartSeconds) || !double.IsFinite(candidate.EndSeconds))
        {
            error = "Invalid chapter times.";
            return false;
        }

        var start = Math.Round(Math.Max(0, candidate.StartSeconds), 3);
        var end = Math.Round(candidate.EndSeconds, 3);
        if (durationSeconds > 0)
        {
            if (start >= durationSeconds)
            {
                error = "The chapter starts after the end of the video.";
                return false;
            }

            end = Math.Min(end, Math.Round(durationSeconds, 3));
        }

        if (end - start < MinLengthSeconds - Epsilon)
        {
            error = string.Format(CultureInfo.InvariantCulture, "Chapters must be at least {0} second long.", MinLengthSeconds);
            return false;
        }

        candidate.StartSeconds = start;
        candidate.EndSeconds = end;

        var clash = others
            .Where(o => o.Id != candidate.Id)
            .FirstOrDefault(o => start < o.EndSeconds - Epsilon && o.StartSeconds < end - Epsilon);
        if (clash is not null)
        {
            error = string.Format(
                CultureInfo.InvariantCulture,
                "Overlaps \"{0}\" ({1} - {2}). Chapters cannot overlap.",
                clash.Name,
                Format(clash.StartSeconds),
                Format(clash.EndSeconds));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Sorts chapters by start time.
    /// </summary>
    /// <param name="chapters">The chapters.</param>
    /// <returns>A sorted copy.</returns>
    public static List<ClipperChapter> Sorted(IEnumerable<ClipperChapter> chapters)
        => chapters.OrderBy(c => c.StartSeconds).ThenBy(c => c.EndSeconds).ToList();

    private static string Format(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", t.Minutes, t.Seconds);
    }
}
