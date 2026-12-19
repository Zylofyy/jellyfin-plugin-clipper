using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Clipper.Api;

/// <summary>
/// Whether the current user can create clips.
/// </summary>
public sealed class ClipperStatusDto
{
    /// <summary>Gets a value indicating whether the user may create clips.</summary>
    public bool CanClip { get; init; }

    /// <summary>Gets the plugin version.</summary>
    public string Version { get; init; } = string.Empty;
}

/// <summary>
/// Everything the clip dialog needs for the item currently playing.
/// </summary>
public sealed class ClipContextDto
{
    /// <summary>Gets the item id.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Gets the display name of the item.</summary>
    public string ItemName { get; init; } = string.Empty;

    /// <summary>Gets the media source (version) being played.</summary>
    public string? MediaSourceId { get; init; }

    /// <summary>Gets the duration in seconds.</summary>
    public double DurationSeconds { get; init; }

    /// <summary>Gets the playback position reported by the client's session, in seconds.</summary>
    public double? PositionSeconds { get; init; }

    /// <summary>Gets the audio stream being played.</summary>
    public int? AudioStreamIndex { get; init; }

    /// <summary>Gets the audio tracks of the item.</summary>
    public IReadOnlyList<AudioTrackDto> AudioTracks { get; init; } = Array.Empty<AudioTrackDto>();

    /// <summary>Gets the libraries the clip can be saved to.</summary>
    public IReadOnlyList<ClipTargetDto> Targets { get; init; } = Array.Empty<ClipTargetDto>();

    /// <summary>Gets a suggested clip title.</summary>
    public string SuggestedTitle { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether the source is HDR.</summary>
    public bool IsHdr { get; init; }

    /// <summary>Gets the defaults configured by the administrator.</summary>
    public ClipDefaultsDto Defaults { get; init; } = new();

    /// <summary>Gets the item's chapters, shown on the clip timeline.</summary>
    public IReadOnlyList<ChapterDto> Chapters { get; init; } = Array.Empty<ChapterDto>();

    /// <summary>Gets the trickplay tiles, when Jellyfin has generated them.</summary>
    public TrickplayDto? Trickplay { get; init; }
}

/// <summary>
/// An audio track.
/// </summary>
public sealed class AudioTrackDto
{
    /// <summary>Gets the stream index.</summary>
    public int Index { get; init; }

    /// <summary>Gets the display title.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether this is the default track.</summary>
    public bool IsDefault { get; init; }
}

/// <summary>
/// A place a clip can be saved to.
/// </summary>
public sealed class ClipTargetDto
{
    /// <summary>Gets the target id ("libraryId:locationIndex").</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Gets the library name.</summary>
    public string LibraryName { get; init; } = string.Empty;

    /// <summary>Gets the library type.</summary>
    public string? CollectionType { get; init; }

    /// <summary>Gets the folder the clip will be written to (administrators only).</summary>
    public string? Path { get; init; }

    /// <summary>Gets the label shown in the dropdown.</summary>
    public string Label { get; init; } = string.Empty;
}

/// <summary>
/// Defaults configured by the administrator.
/// </summary>
public sealed class ClipDefaultsDto
{
    /// <summary>Gets the seconds before the current position the clip starts at.</summary>
    public int LeadSeconds { get; init; }

    /// <summary>Gets the default clip length.</summary>
    public int LengthSeconds { get; init; }

    /// <summary>Gets the maximum clip length (0 = unlimited).</summary>
    public int MaxLengthSeconds { get; init; }

    /// <summary>Gets the default mode ("encode" or "copy").</summary>
    public string Mode { get; init; } = "encode";
}

/// <summary>
/// Request to create a clip.
/// </summary>
public sealed class CreateClipRequestDto
{
    /// <summary>Gets or sets the source item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the media source (version).</summary>
    public string? MediaSourceId { get; set; }

    /// <summary>Gets or sets the clip start in seconds.</summary>
    public double StartSeconds { get; set; }

    /// <summary>Gets or sets the clip end in seconds.</summary>
    public double EndSeconds { get; set; }

    /// <summary>Gets or sets the clip title.</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the target id from <see cref="ClipTargetDto.Id"/>.</summary>
    public string? TargetId { get; set; }

    /// <summary>Gets or sets the mode ("encode" or "copy").</summary>
    public string? Mode { get; set; }

    /// <summary>Gets or sets the audio stream index, -1 for every track, null for the first track.</summary>
    public int? AudioStreamIndex { get; set; }
}

/// <summary>
/// State of a clip job.
/// </summary>
public sealed class ClipJobDto
{
    /// <summary>Gets the job id.</summary>
    public Guid Id { get; init; }

    /// <summary>Gets the state: Queued, Running, Completed, Failed or Cancelled.</summary>
    public string State { get; init; } = string.Empty;

    /// <summary>Gets the progress, 0 to 1.</summary>
    public double Progress { get; init; }

    /// <summary>Gets the clip title.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Gets the library name.</summary>
    public string LibraryName { get; init; } = string.Empty;

    /// <summary>Gets the error of a failed job.</summary>
    public string? Error { get; init; }

    /// <summary>Gets the saved file name.</summary>
    public string? FileName { get; init; }

    /// <summary>Gets the saved file path (administrators only).</summary>
    public string? OutputPath { get; init; }

    /// <summary>Gets the position in the queue, 0 when not queued.</summary>
    public int QueuePosition { get; init; }

    /// <summary>Gets the creation time.</summary>
    public DateTime CreatedUtc { get; init; }
}

/// <summary>
/// Trickplay (scrub thumbnail) tiles Jellyfin generated for a media source.
/// </summary>
public sealed class TrickplayDto
{
    /// <summary>Gets the thumbnail width (also the tile URL's width segment).</summary>
    public int Width { get; init; }

    /// <summary>Gets the thumbnail height.</summary>
    public int Height { get; init; }

    /// <summary>Gets the number of thumbnails per tile row.</summary>
    public int TileWidth { get; init; }

    /// <summary>Gets the number of thumbnail rows per tile.</summary>
    public int TileHeight { get; init; }

    /// <summary>Gets the total number of thumbnails.</summary>
    public int ThumbnailCount { get; init; }

    /// <summary>Gets the time between thumbnails in milliseconds.</summary>
    public int Interval { get; init; }
}

/// <summary>
/// A chapter: a named, non-overlapping region of the timeline.
/// </summary>
public sealed class ChapterDto
{
    /// <summary>Gets the chapter id.</summary>
    public Guid Id { get; init; }

    /// <summary>Gets the name.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Gets the start in seconds.</summary>
    public double StartSeconds { get; init; }

    /// <summary>Gets the end in seconds.</summary>
    public double EndSeconds { get; init; }
}

/// <summary>
/// A video's chapters.
/// </summary>
public sealed class ChaptersDto
{
    /// <summary>Gets the item id.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Gets the duration in seconds.</summary>
    public double DurationSeconds { get; init; }

    /// <summary>Gets a value indicating whether the user may change the chapters.</summary>
    public bool CanEdit { get; init; }

    /// <summary>Gets the chapters, sorted by start.</summary>
    public IReadOnlyList<ChapterDto> Chapters { get; init; } = Array.Empty<ChapterDto>();
}

/// <summary>
/// What the calling device is playing, for the player timeline.
/// </summary>
public sealed class NowPlayingDto
{
    /// <summary>Gets the item id.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Gets the media source being played.</summary>
    public string? MediaSourceId { get; init; }

    /// <summary>Gets the duration in seconds.</summary>
    public double DurationSeconds { get; init; }

    /// <summary>Gets a value indicating whether the user may create clips.</summary>
    public bool CanClip { get; init; }

    /// <summary>Gets a value indicating whether the user may change chapters.</summary>
    public bool CanEditChapters { get; init; }

    /// <summary>Gets the chapters.</summary>
    public IReadOnlyList<ChapterDto> Chapters { get; init; } = Array.Empty<ChapterDto>();

    /// <summary>Gets the trickplay tiles, when Jellyfin has generated them.</summary>
    public TrickplayDto? Trickplay { get; init; }
}

/// <summary>
/// Body of a chapter create or update request.
/// </summary>
public sealed class ChapterRequestDto
{
    /// <summary>Gets or sets the name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the start in seconds.</summary>
    public double StartSeconds { get; set; }

    /// <summary>Gets or sets the end in seconds.</summary>
    public double EndSeconds { get; set; }
}
