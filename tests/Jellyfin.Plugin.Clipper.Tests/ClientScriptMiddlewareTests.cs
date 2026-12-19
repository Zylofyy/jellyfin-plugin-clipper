using System.Text;
using Jellyfin.Plugin.Clipper.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public class ClientScriptMiddlewareTests
{
    private const string Page = "<html><head></head><body><div id=\"reactRoot\"></div></body></html>";

    [Theory]
    [InlineData("GET", "/web/", true)]
    [InlineData("GET", "/web/index.html", true)]
    [InlineData("GET", "/jellyfin/web/index.html", true)]
    [InlineData("HEAD", "/web/index.html", false)]
    [InlineData("GET", "/web/main.jellyfin.bundle.js", false)]
    [InlineData("GET", "/web", false)]
    [InlineData("GET", "/Clipper/clipper.js", false)]
    public void IsIndexRequest_MatchesOnlyThePage(string method, string path, bool expected)
    {
        Assert.Equal(expected, ClientScriptMiddleware.IsIndexRequest(method, path));
    }

    [Fact]
    public async Task IndexHtml_GetsTheScriptTagAndFreshHeaders()
    {
        string? seenAcceptEncoding = null;
        string? seenIfNoneMatch = null;
        var middleware = new ClientScriptMiddleware(
            async ctx =>
            {
                seenAcceptEncoding = ctx.Request.Headers.AcceptEncoding;
                seenIfNoneMatch = ctx.Request.Headers.IfNoneMatch;
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html";
                ctx.Response.Headers.ETag = "\"abc\"";
                ctx.Response.Headers.LastModified = "Sat, 19 Dec 2026 08:00:00 GMT";
                ctx.Response.ContentLength = Page.Length;
                await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(Page));
            },
            NullLogger<ClientScriptMiddleware>.Instance);

        var (context, body) = NewContext("/web/index.html");
        context.Request.Headers.AcceptEncoding = "gzip, br";
        context.Request.Headers.IfNoneMatch = "\"abc\"";

        await middleware.InvokeAsync(context);

        var html = Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("../Clipper/clipper.js", html);
        Assert.EndsWith("</script></body></html>", html);
        Assert.Equal(body.Length, context.Response.ContentLength);
        Assert.False(context.Response.Headers.ContainsKey("ETag"));
        Assert.False(context.Response.Headers.ContainsKey("Last-Modified"));
        Assert.Equal("no-cache", context.Response.Headers.CacheControl.ToString());
        Assert.True(string.IsNullOrEmpty(seenAcceptEncoding), "compression must be avoided so the HTML can be edited");
        Assert.True(string.IsNullOrEmpty(seenIfNoneMatch), "a 304 would hide the edited page");
    }

    [Fact]
    public async Task OtherResponses_PassThroughUntouched()
    {
        var bytes = Encoding.UTF8.GetBytes("console.log('hi')");
        var middleware = new ClientScriptMiddleware(
            async ctx =>
            {
                ctx.Response.ContentType = "application/javascript";
                await ctx.Response.Body.WriteAsync(bytes);
            },
            NullLogger<ClientScriptMiddleware>.Instance);

        var (context, body) = NewContext("/web/main.js");
        await middleware.InvokeAsync(context);

        Assert.Equal(bytes, body.ToArray());
    }

    [Fact]
    public async Task NonHtmlIndexResponses_AreCopiedAsIs()
    {
        var middleware = new ClientScriptMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.ContentType = "text/plain";
                await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("missing"));
            },
            NullLogger<ClientScriptMiddleware>.Instance);

        var (context, body) = NewContext("/web/");
        await middleware.InvokeAsync(context);

        Assert.Equal("missing", Encoding.UTF8.GetString(body.ToArray()));
        Assert.Equal(404, context.Response.StatusCode);
    }

    private static (DefaultHttpContext Context, MemoryStream Body) NewContext(string path)
    {
        var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Response.Body = body;
        return (context, body);
    }
}
