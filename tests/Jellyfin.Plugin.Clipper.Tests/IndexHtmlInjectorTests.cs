using System.Text.RegularExpressions;
using Jellyfin.Plugin.Clipper.Web;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public class IndexHtmlInjectorTests
{
    private const string Page = "<html><head><script src=\"main.js\"></script></head><body dir=\"ltr\"><div id=\"reactRoot\"></div></body></html>";

    [Fact]
    public void InjectInto_AddsRelativeScriptBeforeBodyEnd()
    {
        var html = IndexHtmlInjector.InjectInto(Page, "1.0.0.0");

        Assert.Contains("src=\"../Clipper/clipper.js?v=1.0.0.0\"></script></body>", html);
        Assert.Contains("<script src=\"main.js\"></script>", html);
    }

    [Fact]
    public void InjectInto_IsIdempotentAndUpdatesTheVersion()
    {
        var once = IndexHtmlInjector.InjectInto(Page, "1.0.0.0");
        var twice = IndexHtmlInjector.InjectInto(once, "1.0.0.0");
        var upgraded = IndexHtmlInjector.InjectInto(twice, "1.1.0.0");

        Assert.Equal(once, twice);
        Assert.Single(Regex.Matches(upgraded, "data-clipper-plugin"));
        Assert.Contains("v=1.1.0.0", upgraded);
    }

    [Fact]
    public void RemoveFrom_RestoresTheOriginalPage()
    {
        Assert.Equal(Page, IndexHtmlInjector.RemoveFrom(IndexHtmlInjector.InjectInto(Page, "1.0.0.0")));
    }

    [Fact]
    public void InjectInto_AppendsWhenThereIsNoBody()
    {
        Assert.EndsWith("</script>", IndexHtmlInjector.InjectInto("<p>hi</p>", "1"));
    }
}
