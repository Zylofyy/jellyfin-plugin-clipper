using Jellyfin.Plugin.Clipper.Clipping;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public sealed class ClipPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clipper-tests-" + Guid.NewGuid().ToString("N"));

    public ClipPathsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("Funny moment", "Funny moment")]
    [InlineData("What?! <Really>: a/b\\c|d*", "What! Really a b c d")]
    [InlineData("  lots   of    space  ", "lots of space")]
    [InlineData("trailing dots...", "trailing dots")]
    [InlineData("tab\tand\nnewline", "tabandnewline")]
    [InlineData("", "Clip")]
    [InlineData("???", "Clip")]
    [InlineData("CON", "Clip")]
    [InlineData("lpt1", "Clip")]
    [InlineData("Ünïcödé ✂ clip", "Ünïcödé ✂ clip")]
    public void SanitizeFileName_ProducesPortableNames(string input, string expected)
    {
        Assert.Equal(expected, ClipPaths.SanitizeFileName(input));
    }

    [Fact]
    public void SanitizeFileName_LimitsLength()
    {
        Assert.Equal(120, ClipPaths.SanitizeFileName(new string('a', 500)).Length);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("Saved Clips", "Saved Clips")]
    [InlineData("../../etc", "etc")]
    [InlineData("a/./b", "a/b")]
    [InlineData("Clips", "Saved Clips")]
    [InlineData("clips/Favorites", "Saved clips/Favorites")]
    [InlineData("My Stuff\\Extras", "My Stuff/Saved Extras")]
    public void SanitizeRelativeFolder_StaysRelativeAndAvoidsReservedNames(string input, string expected)
    {
        Assert.Equal(expected.Replace('/', Path.DirectorySeparatorChar), ClipPaths.SanitizeRelativeFolder(input));
    }

    [Theory]
    [InlineData("Clips", true)]
    [InlineData("TRAILERS", true)]
    [InlineData("behind the scenes", true)]
    [InlineData("trailer", true)]
    [InlineData("Best bit-clip", true)]
    [InlineData("Intro.sample", true)]
    [InlineData("Saved Clips", false)]
    [InlineData("Funny clip", false)]
    [InlineData("Movie (2021)", false)]
    public void IsReservedName_MatchesJellyfinExtrasRules(string name, bool reserved)
    {
        Assert.Equal(reserved, ClipPaths.IsReservedName(name));
    }

    [Fact]
    public void Resolve_FlatLayout_PutsClipsInFolder()
    {
        var d = ClipPaths.Resolve(_root, "Saved Clips", "My clip", ".mp4", folderPerClip: false);

        Assert.Equal(Path.Combine(_root, "Saved Clips"), d.Directory);
        Assert.Equal(Path.Combine(_root, "Saved Clips", "My clip.mp4"), d.FilePath);
        Assert.Equal(Path.Combine(_root, "Saved Clips", "My clip.nfo"), d.NfoPath);
    }

    [Fact]
    public void Resolve_FolderPerClip_UsesMovieLayout()
    {
        var d = ClipPaths.Resolve(_root, "Saved Clips", "My clip", ".mkv", folderPerClip: true);

        Assert.Equal(Path.Combine(_root, "Saved Clips", "My clip", "My clip.mkv"), d.FilePath);
    }

    [Fact]
    public void Resolve_NumbersDuplicates()
    {
        var folder = Path.Combine(_root, "Saved Clips");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Dup.mp4"), string.Empty);
        File.WriteAllText(Path.Combine(folder, "Dup (2).mkv"), string.Empty);

        var d = ClipPaths.Resolve(_root, "Saved Clips", "Dup", ".mp4", folderPerClip: false);

        // "Dup (2).mkv" would become a second version of "Dup (2).mp4", so (3) is used.
        Assert.Equal(Path.Combine(folder, "Dup (3).mp4"), d.FilePath);
    }

    [Fact]
    public void Resolve_NumbersDuplicateFolders()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Saved Clips", "Dup"));

        var d = ClipPaths.Resolve(_root, "Saved Clips", "Dup", ".mp4", folderPerClip: true);

        Assert.Equal(Path.Combine(_root, "Saved Clips", "Dup (2)", "Dup (2).mp4"), d.FilePath);
    }

    [Fact]
    public void Resolve_AvoidsReservedTitles()
    {
        var d = ClipPaths.Resolve(_root, "Saved Clips", "Trailer", ".mp4", folderPerClip: false);

        Assert.Equal("Trailer (clip).mp4", Path.GetFileName(d.FilePath));
    }

    [Fact]
    public void Resolve_EmptyFolderMeansLibraryRoot()
    {
        var d = ClipPaths.Resolve(_root, "  ", "Root clip", ".mp4", folderPerClip: false);

        Assert.Equal(Path.Combine(_root, "Root clip.mp4"), d.FilePath);
    }

    [Fact]
    public void Resolve_NeverLeavesTheLibrary()
    {
        var d = ClipPaths.Resolve(_root, "../../..", "../../escape", ".mp4", folderPerClip: false);

        Assert.True(ClipPaths.IsInside(_root, d.FilePath));
    }

    [Fact]
    public void IsInside_RequiresAPathBoundary()
    {
        var root = Path.Combine(_root, "lib");
        Assert.True(ClipPaths.IsInside(root, root));
        Assert.True(ClipPaths.IsInside(root, Path.Combine(root, "a", "b")));
        Assert.False(ClipPaths.IsInside(root, root + "2"));
        Assert.False(ClipPaths.IsInside(root, _root));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(65.9, "1:05")]
    [InlineData(3725, "1:02:05")]
    public void FormatTimestamp_Formats(double seconds, string expected)
    {
        Assert.Equal(expected, ClipPaths.FormatTimestamp(seconds));
    }
}
