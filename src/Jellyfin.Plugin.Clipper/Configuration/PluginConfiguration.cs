using System;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Clipper.Configuration;

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether users that are not administrators may create clips.
    /// </summary>
    public bool AllowNonAdminUsers { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether users that are not administrators may add, edit and delete chapters.
    /// Everyone who can watch an item sees its chapters.
    /// </summary>
    public bool AllowNonAdminChapterEditing { get; set; }

    /// <summary>
    /// Gets or sets the ids of the libraries clips may be saved to. Empty means every movie, home video,
    /// music video and mixed library.
    /// </summary>
    public string[] AllowedLibraryIds { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets the folder (relative to the library root) clips are written to. Empty writes to the library root.
    /// Names Jellyfin reserves for extras ("Clips", "Extras", "Trailers", ...) are prefixed with "Saved ".
    /// </summary>
    public string ClipsFolderName { get; set; } = "Saved Clips";

    /// <summary>
    /// Gets or sets how many seconds before the current playback position the clip starts by default.
    /// </summary>
    public int DefaultLeadSeconds { get; set; } = 5;

    /// <summary>
    /// Gets or sets the default clip length in seconds.
    /// </summary>
    public int DefaultClipLengthSeconds { get; set; } = 30;

    /// <summary>
    /// Gets or sets the maximum clip length in seconds. 0 (the default) means no limit.
    /// </summary>
    public int MaxClipLengthSeconds { get; set; }

    /// <summary>
    /// Gets or sets the default mode: "encode" (frame accurate, H.264/AAC MP4) or "copy" (instant, keyframe aligned).
    /// </summary>
    public string DefaultMode { get; set; } = "encode";

    /// <summary>
    /// Gets or sets the x264 constant rate factor used when re-encoding.
    /// </summary>
    public int VideoCrf { get; set; } = 20;

    /// <summary>
    /// Gets or sets the x264 preset used when re-encoding.
    /// </summary>
    public string VideoPreset { get; set; } = "veryfast";

    /// <summary>
    /// Gets or sets the maximum output height when re-encoding. 0 keeps the source resolution.
    /// </summary>
    public int MaxVideoHeight { get; set; } = 1080;

    /// <summary>
    /// Gets or sets the AAC bitrate used when re-encoding, in kbps.
    /// </summary>
    public int AudioBitrateKbps { get; set; } = 192;

    /// <summary>
    /// Gets or sets a value indicating whether HDR sources are tone-mapped to SDR when re-encoding.
    /// </summary>
    public bool TonemapHdr { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether an .nfo file carrying the clip title is written next to the clip.
    /// </summary>
    public bool WriteNfo { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a full library scan is queued after each clip, instead of
    /// refreshing only the folder the clip was written to.
    /// </summary>
    public bool FullScanAfterClip { get; set; }

    /// <summary>
    /// Gets or sets how many clips may be encoded at the same time.
    /// </summary>
    public int MaxConcurrentJobs { get; set; } = 1;

    /// <summary>
    /// Gets or sets a value indicating whether the clip button script is added to jellyfin-web's index.html as it is
    /// served. Turn off only when loading ../Clipper/clipper.js some other way.
    /// </summary>
    public bool InjectIntoIndexHtml { get; set; } = true;

    /// <summary>
    /// Gets or sets the configuration format version, used to migrate old settings.
    /// </summary>
    public int ConfigVersion { get; set; }
}
