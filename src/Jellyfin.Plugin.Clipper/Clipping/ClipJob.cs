using System;
using System.Threading;

namespace Jellyfin.Plugin.Clipper.Clipping;

/// <summary>
/// State of a clip job.
/// </summary>
public enum ClipJobState
{
    /// <summary>Waiting for a free encoder slot.</summary>
    Queued,

    /// <summary>ffmpeg is running.</summary>
    Running,

    /// <summary>The clip was saved.</summary>
    Completed,

    /// <summary>Something went wrong.</summary>
    Failed,

    /// <summary>The user cancelled the job.</summary>
    Cancelled
}

/// <summary>
/// Everything needed to produce a clip, resolved and validated by the API layer.
/// </summary>
public sealed class ClipSpec
{
    /// <summary>Gets the requesting user.</summary>
    public required Guid UserId { get; init; }

    /// <summary>Gets the source item.</summary>
    public required Guid ItemId { get; init; }

    /// <summary>Gets the display name of the source item.</summary>
    public required string SourceName { get; init; }

    /// <summary>Gets the source file.</summary>
    public required string InputPath { get; init; }

    /// <summary>Gets the clip start in seconds.</summary>
    public required double StartSeconds { get; init; }

    /// <summary>Gets the clip end in seconds.</summary>
    public required double EndSeconds { get; init; }

    /// <summary>Gets the clip title.</summary>
    public required string Title { get; init; }

    /// <summary>Gets the clip mode.</summary>
    public required ClipMode Mode { get; init; }

    /// <summary>Gets the audio selection (see <see cref="FfmpegArguments.Clip"/>).</summary>
    public int? AudioStreamIndex { get; init; }

    /// <summary>Gets a value indicating whether the source is HDR.</summary>
    public bool IsHdr { get; init; }

    /// <summary>Gets the library folder the clip goes into.</summary>
    public required string LibraryLocation { get; init; }

    /// <summary>Gets the library name.</summary>
    public required string LibraryName { get; init; }


    /// <summary>Gets a value indicating whether each clip gets its own folder (movie libraries).</summary>
    public bool FolderPerClip { get; init; }

    /// <summary>Gets the clip length in seconds.</summary>
    public double DurationSeconds => EndSeconds - StartSeconds;
}

/// <summary>
/// A queued, running or finished clip.
/// </summary>
public sealed class ClipJob
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ClipJob"/> class.
    /// </summary>
    /// <param name="spec">What to clip.</param>
    public ClipJob(ClipSpec spec)
    {
        Spec = spec;
    }

    /// <summary>Gets the job id.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Gets the job specification.</summary>
    public ClipSpec Spec { get; }

    /// <summary>Gets or sets the state.</summary>
    public ClipJobState State { get; set; } = ClipJobState.Queued;

    /// <summary>Gets or sets the progress, 0 to 1.</summary>
    public double Progress { get; set; }

    /// <summary>Gets or sets the error message of a failed job.</summary>
    public string? Error { get; set; }

    /// <summary>Gets or sets the saved file.</summary>
    public string? OutputPath { get; set; }

    /// <summary>Gets the creation time.</summary>
    public DateTime CreatedUtc { get; } = DateTime.UtcNow;

    /// <summary>Gets or sets the time the job finished.</summary>
    public DateTime? FinishedUtc { get; set; }

    /// <summary>Gets the cancellation source of the job.</summary>
    internal CancellationTokenSource Cancellation { get; } = new();

    /// <summary>Gets a value indicating whether the job is finished.</summary>
    public bool IsFinished => State is ClipJobState.Completed or ClipJobState.Failed or ClipJobState.Cancelled;
}
