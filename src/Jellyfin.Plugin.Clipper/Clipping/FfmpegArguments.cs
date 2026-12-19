using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Jellyfin.Plugin.Clipper.Clipping;

/// <summary>
/// How a clip is produced.
/// </summary>
public enum ClipMode
{
    /// <summary>
    /// Re-encode to H.264/AAC MP4: frame accurate and plays everywhere.
    /// </summary>
    Encode,

    /// <summary>
    /// Copy the original streams: near instant and lossless, but the start snaps to the previous keyframe.
    /// </summary>
    Copy
}

/// <summary>
/// Output container of a clip.
/// </summary>
public enum ClipContainer
{
    /// <summary>MPEG-4.</summary>
    Mp4,

    /// <summary>Matroska.</summary>
    Mkv
}

/// <summary>
/// The dynamic range of a source, as far as tone-mapping is concerned.
/// </summary>
public enum HdrKind
{
    /// <summary>SDR: nothing to tone-map.</summary>
    None,

    /// <summary>PQ (SMPTE 2084): HDR10, HDR10+, Dolby Vision with an HDR10 base layer.</summary>
    Pq,

    /// <summary>HLG (ARIB STD-B67).</summary>
    Hlg
}

/// <summary>
/// Encoder settings used when re-encoding.
/// </summary>
/// <param name="Crf">x264 CRF.</param>
/// <param name="Preset">x264 preset.</param>
/// <param name="MaxHeight">Maximum output height, 0 for source height.</param>
/// <param name="AudioBitrateKbps">AAC bitrate.</param>
/// <param name="TonemapHdr">Whether HDR input is tone-mapped to SDR.</param>
public sealed record EncodeSettings(int Crf, string Preset, int MaxHeight, int AudioBitrateKbps, bool TonemapHdr);

/// <summary>
/// Builds ffmpeg argument lists. Arguments are passed through <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>,
/// so nothing here needs shell quoting.
/// </summary>
public static class FfmpegArguments
{
    /// <summary>
    /// Audio selector meaning "every audio track".
    /// </summary>
    public const int AllAudioTracks = -1;


    private static readonly string[] _presets =
        ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"];

    /// <summary>
    /// Picks the container used for a stream-copied clip of the given source file.
    /// </summary>
    /// <param name="inputPath">The source path.</param>
    /// <returns>The container.</returns>
    public static ClipContainer ContainerForCopy(string inputPath)
    {
        var ext = Path.GetExtension(inputPath).ToLowerInvariant();
        return ext is ".mp4" or ".m4v" or ".mov" ? ClipContainer.Mp4 : ClipContainer.Mkv;
    }

    /// <summary>
    /// Gets the file extension of a container, including the dot.
    /// </summary>
    /// <param name="container">The container.</param>
    /// <returns>The extension.</returns>
    public static string Extension(ClipContainer container) => container == ClipContainer.Mp4 ? ".mp4" : ".mkv";

    /// <summary>
    /// Builds the arguments that cut a clip.
    /// </summary>
    /// <param name="inputPath">Source file.</param>
    /// <param name="startSeconds">Clip start.</param>
    /// <param name="durationSeconds">Clip length.</param>
    /// <param name="mode">Encode or copy.</param>
    /// <param name="container">Output container.</param>
    /// <param name="audioStreamIndex">Absolute stream index of the audio track, <see cref="AllAudioTracks"/>, or null for the first track.</param>
    /// <param name="hdr">The source's HDR transfer, tone-mapped to SDR when <see cref="EncodeSettings.TonemapHdr"/> is set.</param>
    /// <param name="settings">Encoder settings.</param>
    /// <param name="title">Title written into the file metadata.</param>
    /// <param name="comment">Comment written into the file metadata.</param>
    /// <param name="outputPath">Destination file.</param>
    /// <returns>The argument list.</returns>
    public static IReadOnlyList<string> Clip(
        string inputPath,
        double startSeconds,
        double durationSeconds,
        ClipMode mode,
        ClipContainer container,
        int? audioStreamIndex,
        HdrKind hdr,
        EncodeSettings settings,
        string title,
        string comment,
        string outputPath)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error" };

        // Input seeking: fast, and frame accurate when re-encoding.
        args.AddRange(["-ss", Seconds(startSeconds), "-i", inputPath, "-t", Seconds(durationSeconds)]);

        // "V" (capital) skips attached pictures such as cover art.
        args.AddRange(["-map", "0:V:0"]);
        AddAudioMap(args, audioStreamIndex);

        if (mode == ClipMode.Copy)
        {
            if (container == ClipContainer.Mkv)
            {
                // Keep subtitles and fonts (ASS) when staying in Matroska.
                args.AddRange(["-map", "0:s?", "-map", "0:t?"]);
            }

            args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero", "-map_chapters", "-1"]);
        }
        else
        {
            args.AddRange(["-vf", VideoFilter(settings.MaxHeight, settings.TonemapHdr ? hdr : HdrKind.None)]);
            args.AddRange(
            [
                "-c:v", "libx264",
                "-preset", NormalizePreset(settings.Preset),
                "-crf", Math.Clamp(settings.Crf, 0, 51).ToString(CultureInfo.InvariantCulture),
                "-profile:v", "high",
                "-c:a", "aac",
                "-b:a", Math.Clamp(settings.AudioBitrateKbps, 32, 640).ToString(CultureInfo.InvariantCulture) + "k",
                "-ac", "2",
                "-sn", "-dn",
                "-map_metadata", "-1",
                "-map_chapters", "-1"
            ]);
        }

        args.AddRange(["-metadata", "title=" + title, "-metadata", "comment=" + comment]);

        if (container == ClipContainer.Mp4)
        {
            args.AddRange(["-movflags", "+faststart", "-f", "mp4"]);
        }
        else
        {
            args.AddRange(["-f", "matroska"]);
        }

        args.AddRange(["-progress", "pipe:1", "-nostats", outputPath]);
        return args;
    }

    /// <summary>
    /// Builds the arguments that grab a single JPEG frame to stdout.
    /// </summary>
    /// <param name="inputPath">Source file.</param>
    /// <param name="seconds">Position of the frame.</param>
    /// <param name="width">Output width.</param>
    /// <param name="tonemap">The HDR transfer to tone-map from, or <see cref="HdrKind.None"/>.</param>
    /// <returns>The argument list.</returns>
    public static IReadOnlyList<string> Frame(string inputPath, double seconds, int width, HdrKind tonemap)
    {
        var filter = "scale=" + Math.Clamp(width, 64, 1920).ToString(CultureInfo.InvariantCulture) + ":-2";
        if (tonemap != HdrKind.None)
        {
            filter += "," + TonemapFilter(tonemap);
        }

        filter += ",format=yuv420p";

        return
        [
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-ss", Seconds(seconds), "-i", inputPath,
            "-map", "0:V:0", "-frames:v", "1", "-an", "-sn", "-dn",
            "-vf", filter,
            "-c:v", "mjpeg", "-q:v", "4", "-f", "image2pipe", "pipe:1"
        ];
    }

    /// <summary>
    /// Builds the arguments for a small, fast preview MP4 file. Keyframes every half second and the index at the
    /// front of the file let browsers scrub through it smoothly.
    /// </summary>
    /// <param name="inputPath">Source file.</param>
    /// <param name="startSeconds">Preview start.</param>
    /// <param name="durationSeconds">Preview length.</param>
    /// <param name="audioStreamIndex">Audio selection, see <see cref="Clip"/>.</param>
    /// <param name="tonemap">The HDR transfer to tone-map from, or <see cref="HdrKind.None"/>.</param>
    /// <param name="outputPath">Destination file.</param>
    /// <returns>The argument list.</returns>
    public static IReadOnlyList<string> Preview(string inputPath, double startSeconds, double durationSeconds, int? audioStreamIndex, HdrKind tonemap, string outputPath)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-ss", Seconds(startSeconds), "-i", inputPath, "-t", Seconds(durationSeconds),
            "-map", "0:V:0"
        };

        // A preview only ever needs one track.
        AddAudioMap(args, audioStreamIndex == AllAudioTracks ? null : audioStreamIndex);

        args.AddRange(
        [
            "-vf", VideoFilter(360, tonemap),
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "28",
            "-force_key_frames", "expr:gte(t,n_forced*0.5)",
            "-c:a", "aac", "-b:a", "96k", "-ac", "2",
            "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-movflags", "+faststart",
            "-f", "mp4", "-y", outputPath
        ]);
        return args;
    }

    /// <summary>
    /// Formats seconds for ffmpeg.
    /// </summary>
    /// <param name="seconds">The value.</param>
    /// <returns>The formatted value.</returns>
    public static string Seconds(double seconds) => Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture);

    private static void AddAudioMap(List<string> args, int? audioStreamIndex)
    {
        if (audioStreamIndex == AllAudioTracks)
        {
            args.AddRange(["-map", "0:a?"]);
        }
        else if (audioStreamIndex is >= 0)
        {
            args.AddRange(["-map", "0:" + audioStreamIndex.Value.ToString(CultureInfo.InvariantCulture)]);
        }
        else
        {
            args.AddRange(["-map", "0:a:0?"]);
        }
    }

    /// <summary>
    /// Software HDR to SDR tone-mapping. The colour properties are stamped on the frames first: zscale refuses to
    /// convert ("no path between colorspaces") when a source, or the ffmpeg build, does not carry them through.
    /// </summary>
    /// <param name="hdr">The source transfer.</param>
    /// <returns>The filter chain.</returns>
    internal static string TonemapFilter(HdrKind hdr)
        => "setparams=color_primaries=bt2020:color_trc=" + (hdr == HdrKind.Hlg ? "arib-std-b67" : "smpte2084") + ":colorspace=bt2020nc:range=tv,"
            + "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv";

    private static string VideoFilter(int maxHeight, HdrKind tonemap)
    {
        var filters = new List<string>();
        if (maxHeight > 0)
        {
            var h = maxHeight.ToString(CultureInfo.InvariantCulture);

            // Never upscale; keep both dimensions even for yuv420p.
            filters.Add("scale=-2:'trunc(min(ih," + h + ")/2)*2'");
        }

        if (tonemap != HdrKind.None)
        {
            filters.Add(TonemapFilter(tonemap));
        }

        filters.Add("format=yuv420p");
        return string.Join(',', filters);
    }

    private static string NormalizePreset(string? preset)
    {
        var p = (preset ?? string.Empty).Trim().ToLowerInvariant();
        return Array.IndexOf(_presets, p) >= 0 ? p : "veryfast";
    }
}
