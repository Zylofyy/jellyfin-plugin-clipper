using System.Diagnostics;
using System.Globalization;
using Jellyfin.Plugin.Clipper.Clipping;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

/// <summary>
/// Runs the generated argument lists through a real ffmpeg. Skipped when ffmpeg is not on PATH
/// (set CLIPPER_FFMPEG to point at a specific binary, e.g. jellyfin-ffmpeg).
/// </summary>
public sealed class FfmpegIntegrationTests : IDisposable
{
    private static readonly EncodeSettings _settings = new(28, "ultrafast", 240, 96, TonemapHdr: true);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "clipper-ffmpeg-" + Guid.NewGuid().ToString("N"));

    public FfmpegIntegrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private static string? Ffmpeg
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("CLIPPER_FFMPEG");
            if (!string.IsNullOrEmpty(configured))
            {
                return configured;
            }

            return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator)
                .Select(p => Path.Combine(p, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
                .FirstOrDefault(File.Exists);
        }
    }

    [Theory]
    [InlineData(ClipMode.Encode, "mkv", ClipContainer.Mp4)]
    [InlineData(ClipMode.Copy, "mkv", ClipContainer.Mkv)]
    [InlineData(ClipMode.Copy, "mp4", ClipContainer.Mp4)]
    public async Task Clip_ProducesAPlayableFileOfTheRightLength(ClipMode mode, string sourceExt, ClipContainer container)
    {
        var source = await CreateSourceAsync(sourceExt);
        var output = Path.Combine(_dir, "clip" + FfmpegArguments.Extension(container));

        var args = FfmpegArguments.Clip(source, 4.2, 3.5, mode, container, FfmpegArguments.AllAudioTracks, HdrKind.None, _settings, "Test", "Comment", output);
        var (code, stdout, stderr) = await RunAsync(args);

        Assert.True(code == 0, stderr);
        Assert.Contains("progress=end", stdout);
        var duration = await ProbeDurationAsync(output);
        if (mode == ClipMode.Encode)
        {
            Assert.InRange(duration, 3.3, 3.7);
        }
        else
        {
            // Stream copy starts at the keyframe before 4.2 s (keyframes every second in the source).
            Assert.InRange(duration, 3.3, 4.8);
        }
    }

    [Theory]
    [InlineData(true, HdrKind.Pq)]
    [InlineData(true, HdrKind.Hlg)]
    [InlineData(false, HdrKind.Pq)] // colour tags missing: the filter chain must still work
    public async Task Clip_EncodeWithTonemapAndSingleAudioTrack(bool hdrTagged, HdrKind hdr)
    {
        var source = await CreateSourceAsync("mkv", hdrTagged);
        var output = Path.Combine(_dir, "hdr.mp4");

        var args = FfmpegArguments.Clip(source, 1, 1, ClipMode.Encode, ClipContainer.Mp4, 1, hdr, _settings, "T", "C", output);
        var (code, _, stderr) = await RunAsync(args);

        Assert.True(code == 0, stderr);
        Assert.True(new FileInfo(output).Length > 0);
    }

    [Fact]
    public async Task Frame_WritesAJpeg()
    {
        var source = await CreateSourceAsync("mkv");
        var (code, stdout, stderr) = await RunAsync(FfmpegArguments.Frame(source, 2.5, 160, HdrKind.Pq), binaryStdout: true);

        Assert.True(code == 0, stderr);
        Assert.StartsWith("\u00FF\u00D8", stdout); // JPEG SOI marker
    }

    [Fact]
    public async Task Preview_WritesASeekableMp4()
    {
        var source = await CreateSourceAsync("mkv");
        var output = Path.Combine(_dir, "preview.mp4");
        var (code, _, stderr) = await RunAsync(FfmpegArguments.Preview(source, 1, 4, null, HdrKind.Hlg, output));

        Assert.True(code == 0, stderr);
        var head = File.ReadAllBytes(output).Take(4096).Select(b => (char)b).ToArray();
        var text = new string(head);

        // faststart: the index (moov) comes before the media data (mdat), so browsers can seek before downloading it all.
        var moov = text.IndexOf("moov", StringComparison.Ordinal);
        var mdat = text.IndexOf("mdat", StringComparison.Ordinal);
        Assert.True(moov >= 0 && (mdat < 0 || mdat > moov), "moov must come before mdat");
        Assert.InRange(await ProbeDurationAsync(output), 3.8, 4.2);
    }

    private async Task<string> CreateSourceAsync(string ext, bool hdrTagged = false)
    {
        var path = Path.Combine(_dir, (hdrTagged ? "hdr." : "source.") + ext);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
            "-t", "10", "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-pix_fmt", "yuv420p",
            "-c:a", "aac"
        };

        if (hdrTagged)
        {
            // Tagged like HDR10 (PQ / BT.2020), which is what Jellyfin reports as HDR.
            args.AddRange(["-color_primaries", "bt2020", "-color_trc", "smpte2084", "-colorspace", "bt2020nc"]);
        }

        args.Add(path);

        var (code, _, stderr) = await RunAsync(args);
        Assert.True(code == 0, stderr);
        return path;
    }

    private static async Task<double> ProbeDurationAsync(string file)
    {
        // ffmpeg -i prints "Duration: 00:00:03.50" on stderr; avoids depending on ffprobe being present.
        var (_, _, stderr) = await RunAsync(["-hide_banner", "-i", file]);
        var marker = stderr.IndexOf("Duration: ", StringComparison.Ordinal);
        Assert.True(marker >= 0, stderr);
        return TimeSpan.Parse(stderr.Substring(marker + 10, 11), CultureInfo.InvariantCulture).TotalSeconds;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(IReadOnlyList<string> args, bool binaryStdout = false)
    {
        var ffmpeg = Ffmpeg;
        if (ffmpeg is null)
        {
            Assert.Skip("ffmpeg not found");
        }

        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var stderrTask = p.StandardError.ReadToEndAsync();
        string stdout;
        if (binaryStdout)
        {
            using var ms = new MemoryStream();
            await p.StandardOutput.BaseStream.CopyToAsync(ms);
            stdout = new string(ms.ToArray().Select(b => (char)b).ToArray());
        }
        else
        {
            stdout = await p.StandardOutput.ReadToEndAsync();
        }

        await p.WaitForExitAsync();
        return (p.ExitCode, stdout, await stderrTask);
    }
}
