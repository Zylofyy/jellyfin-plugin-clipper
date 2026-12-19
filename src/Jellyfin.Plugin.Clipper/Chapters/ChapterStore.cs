using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Chapters;

/// <summary>
/// Outcome of a chapter change.
/// </summary>
public enum ChapterChangeResult
{
    /// <summary>The change was saved.</summary>
    Saved,

    /// <summary>The chapter does not exist.</summary>
    NotFound,

    /// <summary>The chapter is invalid or overlaps another one.</summary>
    Invalid
}

/// <summary>
/// Keeps each video's chapters in a JSON file under Jellyfin's data folder (data/clipper/chapters/{itemId}.json),
/// so they survive plugin updates.
/// </summary>
public sealed class ChapterStore
{
    private static readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    private readonly string _folder;
    private readonly ILogger<ChapterStore> _logger;
    private readonly object _lock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ChapterStore"/> class.
    /// </summary>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public ChapterStore(IApplicationPaths paths, ILogger<ChapterStore> logger)
        : this(Path.Combine(paths.DataPath, "clipper", "chapters"), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ChapterStore"/> class storing files in <paramref name="folder"/>.
    /// </summary>
    /// <param name="folder">Folder for the chapter files.</param>
    /// <param name="logger">Logger.</param>
    public ChapterStore(string folder, ILogger<ChapterStore> logger)
    {
        _folder = folder;
        _logger = logger;
    }

    /// <summary>
    /// Gets a video's chapters, sorted by start time.
    /// </summary>
    /// <param name="itemId">The video.</param>
    /// <returns>The chapters.</returns>
    public IReadOnlyList<ClipperChapter> Get(Guid itemId)
    {
        lock (_lock)
        {
            return Load(itemId);
        }
    }

    /// <summary>
    /// Adds a chapter.
    /// </summary>
    /// <param name="itemId">The video.</param>
    /// <param name="chapter">The chapter; gets a new id.</param>
    /// <param name="durationSeconds">The video's duration.</param>
    /// <param name="error">Why it was rejected.</param>
    /// <returns>The result.</returns>
    public ChapterChangeResult Add(Guid itemId, ClipperChapter chapter, double durationSeconds, out string error)
    {
        lock (_lock)
        {
            var chapters = Load(itemId);
            chapter.Id = Guid.NewGuid();
            if (!ChapterRules.TryValidate(chapter, chapters, durationSeconds, out error))
            {
                return ChapterChangeResult.Invalid;
            }

            chapters.Add(chapter);
            Save(itemId, chapters);
            return ChapterChangeResult.Saved;
        }
    }

    /// <summary>
    /// Changes a chapter's name and region.
    /// </summary>
    /// <param name="itemId">The video.</param>
    /// <param name="chapter">The chapter with its new values.</param>
    /// <param name="durationSeconds">The video's duration.</param>
    /// <param name="error">Why it was rejected.</param>
    /// <returns>The result.</returns>
    public ChapterChangeResult Update(Guid itemId, ClipperChapter chapter, double durationSeconds, out string error)
    {
        lock (_lock)
        {
            var chapters = Load(itemId);
            var index = chapters.FindIndex(c => c.Id == chapter.Id);
            if (index < 0)
            {
                error = "Chapter not found.";
                return ChapterChangeResult.NotFound;
            }

            if (!ChapterRules.TryValidate(chapter, chapters, durationSeconds, out error))
            {
                return ChapterChangeResult.Invalid;
            }

            chapters[index] = chapter;
            Save(itemId, chapters);
            return ChapterChangeResult.Saved;
        }
    }

    /// <summary>
    /// Deletes a chapter.
    /// </summary>
    /// <param name="itemId">The video.</param>
    /// <param name="chapterId">The chapter.</param>
    /// <returns>True when it existed.</returns>
    public bool Delete(Guid itemId, Guid chapterId)
    {
        lock (_lock)
        {
            var chapters = Load(itemId);
            if (chapters.RemoveAll(c => c.Id == chapterId) == 0)
            {
                return false;
            }

            Save(itemId, chapters);
            return true;
        }
    }

    private string PathFor(Guid itemId) => Path.Combine(_folder, itemId.ToString("N") + ".json");

    private List<ClipperChapter> Load(Guid itemId)
    {
        var path = PathFor(itemId);
        if (!File.Exists(path))
        {
            return new List<ClipperChapter>();
        }

        try
        {
            var file = JsonSerializer.Deserialize<ChapterFile>(File.ReadAllText(path), _json);
            return ChapterRules.Sorted(file?.Chapters ?? new List<ClipperChapter>());
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogError(ex, "Clipper could not read chapters from {Path}", path);
            throw new IOException("The chapters of this item could not be read.", ex);
        }
    }

    private void Save(Guid itemId, List<ClipperChapter> chapters)
    {
        Directory.CreateDirectory(_folder);
        var path = PathFor(itemId);
        if (chapters.Count == 0)
        {
            File.Delete(path);
            return;
        }

        var file = new ChapterFile { ItemId = itemId, UpdatedUtc = DateTime.UtcNow, Chapters = ChapterRules.Sorted(chapters) };

        // Write next to the target and swap it in, so a crash never leaves a half-written file.
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(file, _json));
        File.Move(temp, path, overwrite: true);
    }

    private sealed class ChapterFile
    {
        public Guid ItemId { get; set; }

        public DateTime UpdatedUtc { get; set; }

        public List<ClipperChapter> Chapters { get; set; } = new();
    }
}
