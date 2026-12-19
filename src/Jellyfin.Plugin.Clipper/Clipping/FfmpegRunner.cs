using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Clipping;

/// <summary>
/// Result of an ffmpeg run.
/// </summary>
/// <param name="ExitCode">Process exit code.</param>
/// <param name="ErrorOutput">Tail of stderr.</param>
public sealed record FfmpegResult(int ExitCode, string ErrorOutput)
{
    /// <summary>
    /// Gets a value indicating whether ffmpeg succeeded.
    /// </summary>
    public bool Success => ExitCode == 0;
}

/// <summary>
/// Runs Jellyfin's ffmpeg.
/// </summary>
public sealed class FfmpegRunner
{
    private const int MaxStderrChars = 4000;

    // Frames and previews are requested interactively; cap them so a burst of requests cannot swamp the server.
    private readonly SemaphoreSlim _interactiveSlots = new(4, 4);

    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<FfmpegRunner> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FfmpegRunner"/> class.
    /// </summary>
    /// <param name="mediaEncoder">The media encoder, used to find ffmpeg.</param>
    /// <param name="logger">The logger.</param>
    public FfmpegRunner(IMediaEncoder mediaEncoder, ILogger<FfmpegRunner> logger)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    /// <summary>
    /// Gets the ffmpeg path configured in Jellyfin.
    /// </summary>
    public string EncoderPath
    {
        get
        {
            var path = _mediaEncoder.EncoderPath;
            if (string.IsNullOrEmpty(path))
            {
                throw new InvalidOperationException("Jellyfin has no ffmpeg configured (Dashboard > Playback > Transcoding).");
            }

            return path;
        }
    }

    /// <summary>
    /// Runs ffmpeg to completion, reporting progress from <c>-progress pipe:1</c>.
    /// </summary>
    /// <param name="args">Arguments.</param>
    /// <param name="onProgress">Receives the encoded output time in seconds.</param>
    /// <param name="cancellationToken">Kills ffmpeg when cancelled.</param>
    /// <returns>The result.</returns>
    public async Task<FfmpegResult> RunAsync(IReadOnlyList<string> args, Action<double>? onProgress, CancellationToken cancellationToken)
    {
        using var process = Start(args, redirectStdout: true);
        var stderrTask = ReadTailAsync(process.StandardError);

        using (cancellationToken.Register(() => Kill(process)))
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false)) is not null)
            {
                // out_time_us and (despite its name) out_time_ms are both microseconds.
                if (onProgress is not null
                    && (line.StartsWith("out_time_us=", StringComparison.Ordinal) || line.StartsWith("out_time_ms=", StringComparison.Ordinal))
                    && long.TryParse(line.AsSpan(line.IndexOf('=') + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us)
                    && us >= 0)
                {
                    onProgress(us / 1_000_000d);
                }
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var stderr = await stderrTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new FfmpegResult(process.ExitCode, stderr);
    }

    /// <summary>
    /// Runs ffmpeg and returns everything it wrote to stdout.
    /// </summary>
    /// <param name="args">Arguments.</param>
    /// <param name="timeout">Maximum run time.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The stdout bytes.</returns>
    public async Task<byte[]> CaptureAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        await _interactiveSlots.WaitAsync(cts.Token).ConfigureAwait(false);
        try
        {
            return await CaptureCoreAsync(args, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            _interactiveSlots.Release();
        }
    }

    private async Task<byte[]> CaptureCoreAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        using var process = Start(args, redirectStdout: true);
        var stderrTask = ReadTailAsync(process.StandardError);
        using var buffer = new MemoryStream();

        using (token.Register(() => Kill(process)))
        {
            await process.StandardOutput.BaseStream.CopyToAsync(buffer, CancellationToken.None).ConfigureAwait(false);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var stderr = await stderrTask.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        if (process.ExitCode != 0)
        {
            throw new FfmpegException(process.ExitCode, stderr);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Runs ffmpeg and streams its stdout into <paramref name="destination"/>.
    /// </summary>
    /// <param name="args">Arguments.</param>
    /// <param name="destination">Where stdout goes.</param>
    /// <param name="cancellationToken">Kills ffmpeg when cancelled (e.g. the client went away).</param>
    /// <returns>The exit code and the number of bytes written.</returns>
    public async Task<(int ExitCode, long BytesWritten)> StreamAsync(IReadOnlyList<string> args, Stream destination, CancellationToken cancellationToken)
    {
        await _interactiveSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StreamCoreAsync(args, destination, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _interactiveSlots.Release();
        }
    }

    private async Task<(int ExitCode, long BytesWritten)> StreamCoreAsync(IReadOnlyList<string> args, Stream destination, CancellationToken cancellationToken)
    {
        using var process = Start(args, redirectStdout: true);
        var stderrTask = ReadTailAsync(process.StandardError);
        long written = 0;

        using (cancellationToken.Register(() => Kill(process)))
        {
            try
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    written += read;
                }
            }
            catch (OperationCanceledException)
            {
                Kill(process);
            }
            catch (IOException)
            {
                // Client disconnected.
                Kill(process);
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0 && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Clipper preview ffmpeg exited with {Code}: {Error}", process.ExitCode, stderr);
        }

        return (process.ExitCode, written);
    }

    private static async Task<string> ReadTailAsync(StreamReader reader)
    {
        var sb = new StringBuilder();
        var chunk = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(chunk, CancellationToken.None).ConfigureAwait(false)) > 0)
        {
            sb.Append(chunk, 0, read);
            if (sb.Length > MaxStderrChars * 2)
            {
                sb.Remove(0, sb.Length - MaxStderrChars);
            }
        }

        var text = sb.ToString().Trim();
        return text.Length > MaxStderrChars ? text[^MaxStderrChars..] : text;
    }

    private Process Start(IReadOnlyList<string> args, bool redirectStdout)
    {
        var psi = new ProcessStartInfo(EncoderPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirectStdout,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        _logger.LogDebug("Clipper running {Path} {Args}", psi.FileName, string.Join(' ', args));

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start ffmpeg.");
        }

        return process;
    }

    private void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Clipper could not kill ffmpeg");
        }
    }
}

/// <summary>
/// Thrown when ffmpeg fails.
/// </summary>
public sealed class FfmpegException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="FfmpegException"/> class.
    /// </summary>
    /// <param name="exitCode">Exit code.</param>
    /// <param name="stderr">Error output.</param>
    public FfmpegException(int exitCode, string stderr)
        : base(string.Format(CultureInfo.InvariantCulture, "ffmpeg exited with code {0}: {1}", exitCode, stderr))
    {
        ExitCode = exitCode;
        ErrorOutput = stderr;
    }

    /// <summary>
    /// Gets the exit code.
    /// </summary>
    public int ExitCode { get; }

    /// <summary>
    /// Gets the error output.
    /// </summary>
    public string ErrorOutput { get; }
}
