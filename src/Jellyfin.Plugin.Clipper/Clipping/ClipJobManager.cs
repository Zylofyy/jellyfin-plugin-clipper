using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Plugin.Clipper.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Clipping;

/// <summary>
/// Queues and runs clip jobs.
/// </summary>
public sealed class ClipJobManager : IDisposable
{
    private static readonly TimeSpan _retention = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<Guid, ClipJob> _jobs = new();
    private readonly Queue<ClipJob> _queue = new();
    private readonly object _lock = new();
    private readonly FfmpegRunner _ffmpeg;
    private readonly IApplicationPaths _paths;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ClipJobManager> _logger;
    private int _running;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClipJobManager"/> class.
    /// </summary>
    /// <param name="ffmpeg">The ffmpeg runner.</param>
    /// <param name="paths">Application paths.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="logger">Logger.</param>
    public ClipJobManager(
        FfmpegRunner ffmpeg,
        IApplicationPaths paths,
        ILibraryManager libraryManager,
        ILogger<ClipJobManager> logger)
    {
        _ffmpeg = ffmpeg;
        _paths = paths;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Queues a new clip.
    /// </summary>
    /// <param name="spec">What to clip.</param>
    /// <returns>The job.</returns>
    public ClipJob Enqueue(ClipSpec spec)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Prune();

        var job = new ClipJob(spec);
        _jobs[job.Id] = job;
        lock (_lock)
        {
            _queue.Enqueue(job);
        }

        _logger.LogInformation(
            "Clipper queued clip \"{Title}\" of {Source} ({Start}-{End}, {Mode}) for library {Library}",
            spec.Title,
            spec.SourceName,
            ClipPaths.FormatTimestamp(spec.StartSeconds),
            ClipPaths.FormatTimestamp(spec.EndSeconds),
            spec.Mode,
            spec.LibraryName);

        Pump();
        return job;
    }

    /// <summary>
    /// Gets a job.
    /// </summary>
    /// <param name="id">Job id.</param>
    /// <returns>The job, or null.</returns>
    public ClipJob? Get(Guid id) => _jobs.TryGetValue(id, out var job) ? job : null;

    /// <summary>
    /// Gets the recent jobs of a user, newest first.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <returns>The jobs.</returns>
    public IReadOnlyList<ClipJob> GetForUser(Guid userId)
        => _jobs.Values.Where(j => j.Spec.UserId == userId).OrderByDescending(j => j.CreatedUtc).ToList();

    /// <summary>
    /// Gets the position of a queued job in the queue (1 based), or 0 when it is not queued.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <returns>The queue position.</returns>
    public int QueuePosition(ClipJob job)
    {
        lock (_lock)
        {
            var i = 1;
            foreach (var queued in _queue)
            {
                if (queued.State != ClipJobState.Queued)
                {
                    continue;
                }

                if (queued.Id == job.Id)
                {
                    return i;
                }

                i++;
            }
        }

        return 0;
    }

    /// <summary>
    /// Cancels a job.
    /// </summary>
    /// <param name="job">The job.</param>
    public void Cancel(ClipJob job)
    {
        lock (_lock)
        {
            if (job.State == ClipJobState.Queued)
            {
                job.State = ClipJobState.Cancelled;
                job.FinishedUtc = DateTime.UtcNow;
                return;
            }
        }

        if (job.State == ClipJobState.Running)
        {
            job.Cancellation.Cancel();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var job in _jobs.Values)
        {
            if (!job.IsFinished)
            {
                job.Cancellation.Cancel();
            }
        }
    }

    private void Pump()
    {
        lock (_lock)
        {
            var max = Math.Clamp(Config.MaxConcurrentJobs, 1, 8);
            while (!_disposed && _running < max && _queue.Count > 0)
            {
                var job = _queue.Dequeue();
                if (job.State != ClipJobState.Queued)
                {
                    continue;
                }

                job.State = ClipJobState.Running;
                _running++;
                _ = Task.Run(() => RunAsync(job)).ContinueWith(
                    _ =>
                    {
                        lock (_lock)
                        {
                            _running--;
                        }

                        Pump();
                    },
                    TaskScheduler.Default);
            }
        }
    }

    private async Task RunAsync(ClipJob job)
    {
        var spec = job.Spec;
        var config = Config;
        var container = spec.Mode == ClipMode.Encode ? ClipContainer.Mp4 : FfmpegArguments.ContainerForCopy(spec.InputPath);
        var extension = FfmpegArguments.Extension(container);
        // Jellyfin's cache folder rather than its temp folder: /tmp is often RAM-backed (tmpfs, the default since
        // Debian 13) and a stream-copied clip can be gigabytes. The cache folder is on disk and writable by Jellyfin.
        var tempDir = Path.Combine(_paths.CachePath, "clipper-temp");
        var tempFile = Path.Combine(tempDir, job.Id.ToString("N") + extension);

        try
        {
            Directory.CreateDirectory(tempDir);

            var settings = new EncodeSettings(config.VideoCrf, config.VideoPreset, config.MaxVideoHeight, config.AudioBitrateKbps, config.TonemapHdr);
            var comment = BuildComment(spec);
            var duration = Math.Max(spec.DurationSeconds, 0.001);

            Task<FfmpegResult> Encode(EncodeSettings s) => _ffmpeg.RunAsync(
                FfmpegArguments.Clip(spec.InputPath, spec.StartSeconds, spec.DurationSeconds, spec.Mode, container, spec.AudioStreamIndex, spec.Hdr, s, spec.Title, comment, tempFile),
                seconds => job.Progress = Math.Clamp(seconds / duration, 0, 0.99),
                job.Cancellation.Token);

            var result = await Encode(settings).ConfigureAwait(false);

            if (!result.Success && spec.Mode == ClipMode.Encode && spec.Hdr != HdrKind.None && settings.TonemapHdr)
            {
                // Tone-mapping needs an ffmpeg built with zscale (jellyfin-ffmpeg has it). A washed-out clip beats no clip.
                _logger.LogWarning("Clipper: tone-mapping failed for {Path}, retrying without it: {Error}", spec.InputPath, LastLine(result.ErrorOutput));
                job.Progress = 0;
                result = await Encode(settings with { TonemapHdr = false }).ConfigureAwait(false);
            }

            if (!result.Success)
            {
                throw new FfmpegException(result.ExitCode, result.ErrorOutput);
            }

            if (!File.Exists(tempFile) || new FileInfo(tempFile).Length == 0)
            {
                throw new IOException("ffmpeg did not produce any output.");
            }

            var destination = ClipPaths.Resolve(spec.LibraryLocation, config.ClipsFolderName, spec.Title, extension, spec.FolderPerClip);

            // Write the .nfo first so the very first scan of the clip already sees its title.
            Directory.CreateDirectory(destination.Directory);
            if (config.WriteNfo)
            {
                TryWriteNfo(destination.NfoPath, spec, comment);
            }

            File.Move(tempFile, destination.FilePath);

            if (config.FullScanAfterClip)
            {
                _libraryManager.QueueLibraryScan();
            }
            else
            {
                RefreshContainingFolder(spec, destination.FilePath);
            }

            job.OutputPath = destination.FilePath;
            job.Progress = 1;
            job.State = ClipJobState.Completed;
            _logger.LogInformation("Clipper saved clip \"{Title}\" to {Path}", spec.Title, destination.FilePath);
        }
        catch (OperationCanceledException)
        {
            job.State = ClipJobState.Cancelled;
            _logger.LogInformation("Clipper clip \"{Title}\" was cancelled", spec.Title);
        }
        catch (FfmpegException ex)
        {
            job.State = ClipJobState.Failed;
            job.Error = "ffmpeg failed: " + LastLine(ex.ErrorOutput);
            _logger.LogError("Clipper ffmpeg failed for \"{Title}\" (exit {Code}): {Error}", spec.Title, ex.ExitCode, ex.ErrorOutput);
        }
        catch (Exception ex)
        {
            job.State = ClipJobState.Failed;
            job.Error = ex.Message;
            _logger.LogError(ex, "Clipper failed to create clip \"{Title}\"", spec.Title);
        }
        finally
        {
            job.FinishedUtc = DateTime.UtcNow;
            TryDelete(tempFile);
        }
    }

    private static string BuildComment(ClipSpec spec)
        => string.Format(
            CultureInfo.InvariantCulture,
            "Clipped from {0} ({1} - {2})",
            spec.SourceName,
            ClipPaths.FormatTimestamp(spec.StartSeconds),
            ClipPaths.FormatTimestamp(spec.EndSeconds));

    private static string LastLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "unknown error" : lines[^1];
    }

    /// <summary>
    /// Refreshes the closest folder Jellyfin already knows above the new clip, right away. This is what the
    /// real-time monitor does, minus its delays, and it works even when real-time monitoring is disabled.
    /// </summary>
    private void RefreshContainingFolder(ClipSpec spec, string filePath)
    {
        try
        {
            BaseItem? item = null;
            var path = Path.GetDirectoryName(filePath);
            while (item is null && !string.IsNullOrEmpty(path) && ClipPaths.IsInside(spec.LibraryLocation, path))
            {
                item = _libraryManager.FindByPath(path, true);
                path = Path.GetDirectoryName(path);
            }

            if (item is null or AggregateFolder or CollectionFolder or UserRootFolder)
            {
                // Jellyfin skips library folders that were empty during the last scan, so a library that was
                // created just for clips has nothing to refresh yet: only a library scan picks the folder up.
                _logger.LogInformation("Clipper: {Library} has no scanned folder above the clip yet, queueing a library scan", spec.LibraryName);
                _libraryManager.QueueLibraryScan();
                return;
            }

            _logger.LogDebug("Clipper refreshing {Path} to pick up {File}", item.Path, filePath);
            item.ChangedExternally();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Clipper could not refresh the library; the clip will appear after the next library scan");
        }
    }

    private void TryWriteNfo(string path, ClipSpec spec, string comment)
    {
        try
        {
            var settings = new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) };
            using var writer = XmlWriter.Create(path, settings);
            writer.WriteStartDocument(true);
            writer.WriteStartElement("movie");
            writer.WriteElementString("title", spec.Title);
            writer.WriteElementString("plot", comment + ".");
            writer.WriteElementString("dateadded", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            writer.WriteElementString("tag", "Clip");
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Clipper could not write {Path}", path);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Clipper could not delete {Path}", path);
        }
    }

    private void Prune()
    {
        var cutoff = DateTime.UtcNow - _retention;
        foreach (var job in _jobs.Values)
        {
            if (job.IsFinished && job.FinishedUtc < cutoff && _jobs.TryRemove(job.Id, out _))
            {
                job.Cancellation.Dispose();
            }
        }
    }
}
