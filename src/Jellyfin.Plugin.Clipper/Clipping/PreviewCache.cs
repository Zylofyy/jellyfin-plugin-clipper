using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Clipping;

/// <summary>
/// Encodes small preview videos of a time range into Jellyfin's cache folder and reuses them, so the browser gets a
/// real file it can seek in (scrubbing), not a one-way stream.
/// </summary>
public sealed class PreviewCache
{
    private static readonly TimeSpan _maxAge = TimeSpan.FromHours(2);
    private const long MaxCacheBytes = 2L * 1024 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyLocks = new();
    private readonly SemaphoreSlim _encodeSlots = new(2, 2);
    private readonly FfmpegRunner _ffmpeg;
    private readonly ILogger<PreviewCache> _logger;
    private readonly string _folder;

    /// <summary>
    /// Initializes a new instance of the <see cref="PreviewCache"/> class.
    /// </summary>
    /// <param name="ffmpeg">ffmpeg runner.</param>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public PreviewCache(FfmpegRunner ffmpeg, IApplicationPaths paths, ILogger<PreviewCache> logger)
    {
        _ffmpeg = ffmpeg;
        _logger = logger;
        _folder = Path.Combine(paths.CachePath, "clipper-preview");
    }

    /// <summary>
    /// Gets the preview file for a range, encoding it first when needed.
    /// </summary>
    /// <param name="inputPath">Source file.</param>
    /// <param name="startSeconds">Range start.</param>
    /// <param name="durationSeconds">Range length.</param>
    /// <param name="audioStreamIndex">Audio selection.</param>
    /// <param name="tonemap">HDR transfer to tone-map from.</param>
    /// <param name="cancellationToken">Stops waiting (the encode itself finishes for the next request).</param>
    /// <returns>The preview file, or null when ffmpeg failed.</returns>
    public async Task<string?> GetAsync(string inputPath, double startSeconds, double durationSeconds, int? audioStreamIndex, HdrKind tonemap, CancellationToken cancellationToken)
    {
        var key = Key(inputPath, startSeconds, durationSeconds, audioStreamIndex, tonemap);
        var path = Path.Combine(_folder, key + ".mp4");
        if (File.Exists(path))
        {
            Touch(path);
            return path;
        }

        var keyLock = _keyLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(path))
            {
                Touch(path);
                return path;
            }

            Directory.CreateDirectory(_folder);
            Cleanup();

            await _encodeSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var temp = Path.Combine(_folder, key + "." + Guid.NewGuid().ToString("N") + ".part");
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));

                var result = await _ffmpeg.RunAsync(
                    FfmpegArguments.Preview(inputPath, startSeconds, durationSeconds, audioStreamIndex, tonemap, temp), null, timeout.Token).ConfigureAwait(false);

                if (!result.Success && tonemap != HdrKind.None)
                {
                    result = await _ffmpeg.RunAsync(
                        FfmpegArguments.Preview(inputPath, startSeconds, durationSeconds, audioStreamIndex, HdrKind.None, temp), null, timeout.Token).ConfigureAwait(false);
                }

                if (!result.Success || !File.Exists(temp))
                {
                    _logger.LogWarning("Clipper could not create a preview of {Path}: {Error}", inputPath, result.ErrorOutput);
                    TryDelete(temp);
                    return null;
                }

                File.Move(temp, path, overwrite: true);
                return path;
            }
            finally
            {
                _encodeSlots.Release();
            }
        }
        finally
        {
            keyLock.Release();
        }
    }

    private static string Key(string inputPath, double start, double duration, int? audio, HdrKind tonemap)
    {
        var stamp = File.Exists(inputPath) ? File.GetLastWriteTimeUtc(inputPath).Ticks : 0;
        var raw = string.Format(
            CultureInfo.InvariantCulture,
            "{0}|{1}|{2:F3}|{3:F3}|{4}|{5}",
            inputPath,
            stamp,
            start,
            duration,
            audio?.ToString(CultureInfo.InvariantCulture) ?? "default",
            tonemap);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32].ToLowerInvariant();
    }

    private static void Touch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void Cleanup()
    {
        try
        {
            var files = new DirectoryInfo(_folder).GetFiles("*.mp4").OrderBy(f => f.LastWriteTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                if (DateTime.UtcNow - file.LastWriteTimeUtc > _maxAge || total > MaxCacheBytes)
                {
                    total -= file.Length;
                    TryDelete(file.FullName);
                }
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Clipper could not clean up previews");
        }
    }
}
