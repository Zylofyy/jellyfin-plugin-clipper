using Jellyfin.Plugin.Clipper.Chapters;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public sealed class ChapterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "clipper-chapters-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _item = Guid.NewGuid();

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Theory]
    [InlineData(0, 10, true)] // ends where the existing chapter starts
    [InlineData(50, 60, true)] // starts where it ends
    [InlineData(5, 25, false)] // overlaps the start
    [InlineData(45, 70, false)] // overlaps the end
    [InlineData(25, 35, false)] // inside
    [InlineData(5, 70, false)] // around
    [InlineData(10, 50, false)] // identical
    public void TryValidate_RejectsOverlapsButAllowsTouching(double start, double end, bool ok)
    {
        var existing = new[] { Chapter("Existing", 10, 50) };

        Assert.Equal(ok, ChapterRules.TryValidate(Chapter("New", start, end), existing, 100, out var error));
        Assert.Equal(ok, error.Length == 0);
        if (!ok)
        {
            Assert.Contains("Existing", error);
        }
    }

    [Fact]
    public void TryValidate_IgnoresTheChapterBeingEdited()
    {
        var existing = Chapter("Intro", 0, 30);
        var edited = new ClipperChapter { Id = existing.Id, Name = "Intro (longer)", StartSeconds = 0, EndSeconds = 40 };

        Assert.True(ChapterRules.TryValidate(edited, new[] { existing }, 100, out _));
    }

    [Theory]
    [InlineData("", 0, 10, "name")]
    [InlineData("   ", 0, 10, "name")]
    [InlineData("Short", 5, 5.5, "at least")]
    [InlineData("Backwards", 20, 10, "at least")]
    [InlineData("Late", 150, 160, "after the end")]
    public void TryValidate_RejectsBadChapters(string name, double start, double end, string message)
    {
        Assert.False(ChapterRules.TryValidate(Chapter(name, start, end), Array.Empty<ClipperChapter>(), 100, out var error));
        Assert.Contains(message, error);
    }

    [Fact]
    public void TryValidate_ClampsToTheVideoAndTrimsTheName()
    {
        var chapter = Chapter("  Outro  ", -5, 130.123456);

        Assert.True(ChapterRules.TryValidate(chapter, Array.Empty<ClipperChapter>(), 120, out _));
        Assert.Equal("Outro", chapter.Name);
        Assert.Equal(0, chapter.StartSeconds);
        Assert.Equal(120, chapter.EndSeconds);
    }

    [Fact]
    public void TryValidate_RejectsLongNames()
    {
        Assert.False(ChapterRules.TryValidate(Chapter(new string('x', 201), 0, 10), Array.Empty<ClipperChapter>(), 100, out _));
    }

    [Fact]
    public void Store_AddsEditsAndDeletes()
    {
        var store = NewStore();

        Assert.Equal(ChapterChangeResult.Saved, store.Add(_item, Chapter("Second", 60, 90), 600, out _));
        Assert.Equal(ChapterChangeResult.Saved, store.Add(_item, Chapter("First", 0, 30), 600, out _));
        Assert.Equal(new[] { "First", "Second" }, store.Get(_item).Select(c => c.Name));

        var second = store.Get(_item)[1];
        var moved = new ClipperChapter { Id = second.Id, Name = "Second, renamed", StartSeconds = 30, EndSeconds = 45 };
        Assert.Equal(ChapterChangeResult.Saved, store.Update(_item, moved, 600, out _));
        Assert.Equal("Second, renamed", store.Get(_item)[1].Name);
        Assert.Equal(30, store.Get(_item)[1].StartSeconds);

        Assert.True(store.Delete(_item, second.Id));
        Assert.False(store.Delete(_item, second.Id));
        Assert.Single(store.Get(_item));
    }

    [Fact]
    public void Store_RejectsOverlapsAndUnknownChapters()
    {
        var store = NewStore();
        store.Add(_item, Chapter("A", 0, 30), 600, out _);

        Assert.Equal(ChapterChangeResult.Invalid, store.Add(_item, Chapter("B", 20, 40), 600, out var error));
        Assert.Contains("overlap", error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ChapterChangeResult.NotFound, store.Update(_item, Chapter("Ghost", 100, 110), 600, out _));
        Assert.Single(store.Get(_item));
    }

    [Fact]
    public void Store_PersistsAcrossInstancesAndRemovesEmptyFiles()
    {
        NewStore().Add(_item, Chapter("Kept", 5, 15), 600, out _);

        var reopened = NewStore();
        var chapter = Assert.Single(reopened.Get(_item));
        Assert.Equal("Kept", chapter.Name);

        reopened.Delete(_item, chapter.Id);
        Assert.Empty(Directory.GetFiles(_dir));
        Assert.Empty(NewStore().Get(Guid.NewGuid()));
    }

    private static ClipperChapter Chapter(string name, double start, double end)
        => new() { Id = Guid.NewGuid(), Name = name, StartSeconds = start, EndSeconds = end };

    private ChapterStore NewStore() => new(_dir, NullLogger<ChapterStore>.Instance);
}
