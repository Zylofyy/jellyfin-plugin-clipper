using System.Globalization;
using Jellyfin.Plugin.Clipper.Clipping;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public class FfmpegArgumentsTests
{
    private static readonly EncodeSettings _settings = new(20, "veryfast", 1080, 192, TonemapHdr: true);

    [Fact]
    public void Clip_Encode_SeeksOnInputAndEncodesH264()
    {
        var args = FfmpegArguments.Clip("/in.mkv", 61.3, 10.5, ClipMode.Encode, ClipContainer.Mp4, 2, HdrKind.None, _settings, "T", "C", "/out.mp4");

        Assert.True(IndexOf(args, "-ss") < IndexOf(args, "-i"), "-ss must come before -i for fast seeking");
        Assert.Equal("61.3", After(args, "-ss"));
        Assert.Equal("10.5", After(args, "-t"));
        Assert.Equal("libx264", After(args, "-c:v"));
        Assert.Equal("aac", After(args, "-c:a"));
        Assert.Contains("0:2", args);
        Assert.Contains("0:V:0", args);
        Assert.Equal("mp4", After(args, "-f"));
        Assert.Equal("+faststart", After(args, "-movflags"));
        Assert.DoesNotContain("zscale", After(args, "-vf"));
        Assert.Equal("/out.mp4", args[^1]);
    }

    [Fact]
    public void Clip_Encode_TonemapsHdrOnlyWhenEnabled()
    {
        var on = FfmpegArguments.Clip("/in.mkv", 0, 5, ClipMode.Encode, ClipContainer.Mp4, null, HdrKind.Pq, _settings, "T", "C", "/o.mp4");
        var off = FfmpegArguments.Clip("/in.mkv", 0, 5, ClipMode.Encode, ClipContainer.Mp4, null, HdrKind.Pq, _settings with { TonemapHdr = false }, "T", "C", "/o.mp4");

        Assert.Contains("tonemap", After(on, "-vf"));
        Assert.DoesNotContain("tonemap", After(off, "-vf"));
        Assert.EndsWith("format=yuv420p", After(off, "-vf"));
    }

    [Theory]
    [InlineData(HdrKind.Pq, "color_trc=smpte2084")]
    [InlineData(HdrKind.Hlg, "color_trc=arib-std-b67")]
    public void TonemapFilter_StampsTheSourceTransfer(HdrKind hdr, string expected)
    {
        var filter = FfmpegArguments.TonemapFilter(hdr);

        Assert.StartsWith("setparams=color_primaries=bt2020:", filter);
        Assert.Contains(expected, filter);
    }

    [Fact]
    public void Clip_Encode_NoScalingWhenMaxHeightIsZero()
    {
        var args = FfmpegArguments.Clip("/in.mkv", 0, 5, ClipMode.Encode, ClipContainer.Mp4, null, HdrKind.None, _settings with { MaxHeight = 0 }, "T", "C", "/o.mp4");

        Assert.Equal("format=yuv420p", After(args, "-vf"));
    }

    [Theory]
    [InlineData("SLOW", "slow")]
    [InlineData("bogus; rm -rf /", "veryfast")]
    [InlineData("", "veryfast")]
    public void Clip_Encode_NormalizesPreset(string preset, string expected)
    {
        var args = FfmpegArguments.Clip("/in.mkv", 0, 5, ClipMode.Encode, ClipContainer.Mp4, null, HdrKind.None, _settings with { Preset = preset }, "T", "C", "/o.mp4");

        Assert.Equal(expected, After(args, "-preset"));
    }

    [Theory]
    [InlineData(null, "0:a:0?")]
    [InlineData(-1, "0:a?")]
    [InlineData(3, "0:3")]
    public void Clip_MapsAudioSelection(int? audio, string expectedMap)
    {
        var args = FfmpegArguments.Clip("/in.mkv", 0, 5, ClipMode.Copy, ClipContainer.Mkv, audio, HdrKind.None, _settings, "T", "C", "/o.mkv");

        Assert.Contains(expectedMap, args);
    }

    [Fact]
    public void Clip_CopyToMkv_KeepsSubtitlesAndFonts()
    {
        var args = FfmpegArguments.Clip("/in.mkv", 0, 5, ClipMode.Copy, ClipContainer.Mkv, -1, HdrKind.None, _settings, "T", "C", "/o.mkv");

        Assert.Equal("copy", After(args, "-c"));
        Assert.Contains("0:s?", args);
        Assert.Contains("0:t?", args);
        Assert.Equal("matroska", After(args, "-f"));
        Assert.DoesNotContain("-vf", args);
    }

    [Fact]
    public void Clip_CopyToMp4_DropsSubtitles()
    {
        var args = FfmpegArguments.Clip("/in.mp4", 0, 5, ClipMode.Copy, ClipContainer.Mp4, null, HdrKind.None, _settings, "T", "C", "/o.mp4");

        Assert.DoesNotContain("0:s?", args);
        Assert.Equal("mp4", After(args, "-f"));
    }

    [Theory]
    [InlineData("/a/b.MP4", ClipContainer.Mp4)]
    [InlineData("/a/b.m4v", ClipContainer.Mp4)]
    [InlineData("/a/b.mov", ClipContainer.Mp4)]
    [InlineData("/a/b.mkv", ClipContainer.Mkv)]
    [InlineData("/a/b.ts", ClipContainer.Mkv)]
    [InlineData("/a/b.avi", ClipContainer.Mkv)]
    [InlineData("/a/b.webm", ClipContainer.Mkv)]
    public void ContainerForCopy_PicksCompatibleContainer(string path, ClipContainer expected)
    {
        Assert.Equal(expected, FfmpegArguments.ContainerForCopy(path));
    }

    [Fact]
    public void Clip_PutsMetadataInSeparateArguments()
    {
        var args = FfmpegArguments.Clip("/in.mkv", 0, 5, ClipMode.Encode, ClipContainer.Mp4, null, HdrKind.None, _settings, "A \"quoted\" title; $(x)", "C", "/o.mp4");

        Assert.Contains("title=A \"quoted\" title; $(x)", args);
    }

    [Fact]
    public void Preview_IsASeekableFileWithFrequentKeyframes()
    {
        var args = FfmpegArguments.Preview("/in.mkv", 10, 20, -1, HdrKind.None, "/cache/p.mp4");

        Assert.Contains("0:a:0?", args);
        Assert.DoesNotContain("0:a?", args);
        Assert.Equal("+faststart", After(args, "-movflags"));
        Assert.Contains("n_forced*0.5", After(args, "-force_key_frames"));
        Assert.Equal("/cache/p.mp4", args[^1]);
    }

    [Fact]
    public void Frame_GrabsOneJpeg()
    {
        var args = FfmpegArguments.Frame("/in.mkv", 12.345, 480, HdrKind.None);

        Assert.Equal("12.345", After(args, "-ss"));
        Assert.Equal("1", After(args, "-frames:v"));
        Assert.Equal("mjpeg", After(args, "-c:v"));
        Assert.StartsWith("scale=480:-2", After(args, "-vf"));
    }

    [Fact]
    public void Seconds_IsCultureInvariant()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("1.5", FfmpegArguments.Seconds(1.5));
            Assert.Equal("0", FfmpegArguments.Seconds(-3));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static int IndexOf(IReadOnlyList<string> args, string value) => args.ToList().IndexOf(value);

    private static string After(IReadOnlyList<string> args, string flag)
    {
        var i = IndexOf(args, flag);
        Assert.True(i >= 0 && i < args.Count - 1, flag + " missing");
        return args[i + 1];
    }
}
