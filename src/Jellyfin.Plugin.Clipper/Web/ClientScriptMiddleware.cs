using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Clipper.Web;

/// <summary>
/// Puts <see cref="ClientScriptMiddleware"/> in front of Jellyfin's own request pipeline.
/// </summary>
public sealed class ClientScriptStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<ClientScriptMiddleware>();
            next(app);
        };
}

/// <summary>
/// Adds the Clipper script tag to jellyfin-web's index.html as it is served. Nothing on disk is changed, so this works
/// when Jellyfin cannot write to its web folder (e.g. the Debian/Ubuntu packages, where it belongs to root).
/// </summary>
public sealed class ClientScriptMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ClientScriptMiddleware> _logger;
    private bool _loggedFirstInjection;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientScriptMiddleware"/> class.
    /// </summary>
    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="logger">Logger.</param>
    public ClientScriptMiddleware(RequestDelegate next, ILogger<ClientScriptMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>
    /// Checks whether a request is for jellyfin-web's index.html ("/web/" or "/web/index.html", behind any base URL).
    /// </summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="path">Request path, including any base URL.</param>
    /// <returns>True for index.html requests.</returns>
    public static bool IsIndexRequest(string method, string? path)
        => HttpMethods.IsGet(method)
            && path is not null
            && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Handles a request.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <returns>A task.</returns>
    public async Task InvokeAsync(HttpContext context)
    {
        if (!(Plugin.Instance?.Configuration.InjectIntoIndexHtml ?? true)
            || !IsIndexRequest(context.Request.Method, context.Request.Path.Value))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Ask the static file handler for the plain, full page: not compressed, not a 304, not a range.
        var headers = context.Request.Headers;
        headers.Remove(HeaderNames.AcceptEncoding);
        headers.Remove(HeaderNames.IfNoneMatch);
        headers.Remove(HeaderNames.IfModifiedSince);
        headers.Remove(HeaderNames.IfMatch);
        headers.Remove(HeaderNames.IfUnmodifiedSince);
        headers.Remove(HeaderNames.IfRange);
        headers.Remove(HeaderNames.Range);

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = originalBody;
        }

        var response = context.Response;
        var isHtml = response.StatusCode == StatusCodes.Status200OK
            && (response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ?? false)
            && !response.Headers.ContainsKey(HeaderNames.ContentEncoding);

        if (!isHtml)
        {
            buffer.Position = 0;
            await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var html = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        var bytes = Encoding.UTF8.GetBytes(IndexHtmlInjector.InjectInto(html, Plugin.Instance?.ScriptVersion ?? "1"));

        // The page no longer matches the file, so drop the file's validators and keep browsers re-checking it.
        response.Headers.Remove(HeaderNames.ETag);
        response.Headers.Remove(HeaderNames.LastModified);
        response.Headers.CacheControl = "no-cache";
        response.ContentLength = bytes.Length;
        await originalBody.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);

        if (!_loggedFirstInjection)
        {
            _loggedFirstInjection = true;
            _logger.LogInformation("Clipper: added the clip button script to the web client");
        }
    }
}
