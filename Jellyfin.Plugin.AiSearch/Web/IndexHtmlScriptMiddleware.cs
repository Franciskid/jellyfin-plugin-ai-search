using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.AiSearch.Web;

/// <summary>
/// Adds the plugin's client script tag to the web client's index.html while
/// Jellyfin serves it, so nothing on disk has to be writable. When the script
/// has nothing to do (<see cref="Configuration.PluginConfiguration.NativeSearchOnly"/>
/// hides the popup and the AI Search row is off), does the opposite:
/// strips any AiSearch script tag from the served page instead, whatever left
/// it there (this middleware, the on-disk injector, or by hand).
/// </summary>
public sealed class IndexHtmlScriptMiddleware
{
    private const string ScriptMarker = "AiSearch/ClientScript";
    internal const string BeginMarker = "<!-- AiSearch:begin -->";
    internal const string EndMarker = "<!-- AiSearch:end -->";
    private static readonly string ScriptBlock =
        $"{BeginMarker}\n<script src=\"../{ScriptMarker}?v={Plugin.ClientVersion}\" defer></script>\n{EndMarker}";

    // Matches a bare <script ...AiSearch/ClientScript...></script> tag that was
    // not wrapped in the begin/end markers above (hand-added, or an older
    // version's format), so it can be stripped too when the script is unwanted.
    private static readonly Regex BareScriptTag = new(
        "<script\\b[^>]*\\bsrc\\s*=\\s*[\"'][^\"']*AiSearch/ClientScript[^\"']*[\"'][^>]*>\\s*</script>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly RequestDelegate _next;
    private readonly ILogger<IndexHtmlScriptMiddleware> _logger;
    private int _logged;

    /// <summary>Initializes a new instance of the <see cref="IndexHtmlScriptMiddleware"/> class.</summary>
    public IndexHtmlScriptMiddleware(RequestDelegate next, ILogger<IndexHtmlScriptMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>Invokes the middleware for one request.</summary>
    /// <param name="context">The current request's HTTP context.</param>
    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) || !IsIndexHtmlRequest(request.Path.Value))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Ask the inner pipeline for the full, uncompressed file: a cached 304
        // or a compressed body would leave nothing usable to rewrite.
        request.Headers.Remove(HeaderNames.AcceptEncoding);
        request.Headers.Remove(HeaderNames.IfNoneMatch);
        request.Headers.Remove(HeaderNames.IfModifiedSince);
        request.Headers.Remove(HeaderNames.IfRange);
        request.Headers.Remove(HeaderNames.Range);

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

        var bytes = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK
            && context.Response.ContentType is not null
            && context.Response.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            // Read live: the option can be flipped without a restart, so every
            // request re-checks it rather than trusting a cached decision.
            bytes = ScriptWanted(Plugin.Instance!.Configuration)
                ? AddScriptTag(context, bytes)
                : StripScriptTag(context, bytes);

            // The tag comes and goes with the plugin options, so a browser must
            // check back instead of reusing a copy from before a change.
            context.Response.Headers[HeaderNames.CacheControl] = "no-cache";
        }

        if (bytes.Length == 0)
        {
            return;
        }

        await originalBody.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the web client needs the script: for the popup, or, with the
    /// popup hidden, for the AI Search row on Jellyfin's search page.
    /// </summary>
    /// <param name="config">The current plugin configuration.</param>
    /// <returns><c>true</c> when the script tag belongs in index.html.</returns>
    internal static bool ScriptWanted(Configuration.PluginConfiguration config) =>
        !config.NativeSearchOnly || (config.SemanticSearchEnabled && config.ShowAiSearchRow);

    internal static string EnsureScriptTag(string html)
    {
        var start = html.IndexOf(BeginMarker, StringComparison.Ordinal);
        if (start >= 0)
        {
            var end = html.IndexOf(EndMarker, start + BeginMarker.Length, StringComparison.Ordinal);
            if (end >= 0)
            {
                return string.Concat(html.AsSpan(0, start), ScriptBlock, html.AsSpan(end + EndMarker.Length));
            }
        }

        // Keep script tags that users have added themselves.
        if (html.Contains(ScriptMarker, StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        var snippet = $"\n{ScriptBlock}\n";
        var bodyIndex = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyIndex >= 0 ? html.Insert(bodyIndex, snippet) : html + snippet;
    }

    private static bool IsIndexHtmlRequest(string? path)
    {
        return !string.IsNullOrEmpty(path)
            && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));
    }

    private byte[] AddScriptTag(HttpContext context, byte[] original)
    {
        try
        {
            var html = Encoding.UTF8.GetString(original);
            var updatedHtml = EnsureScriptTag(html);
            if (string.Equals(updatedHtml, html, StringComparison.Ordinal))
            {
                return original;
            }

            var updated = Encoding.UTF8.GetBytes(updatedHtml);

            context.Response.Headers.Remove(HeaderNames.ETag);
            context.Response.Headers.Remove(HeaderNames.LastModified);
            context.Response.ContentLength = updated.Length;

            if (Interlocked.Exchange(ref _logged, 1) == 0)
            {
                _logger.LogInformation("AiSearch: adding the client script to index.html as it is served.");
            }

            return updated;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AiSearch: could not add the client script to index.html.");
            return original;
        }
    }

    private byte[] StripScriptTag(HttpContext context, byte[] original)
    {
        try
        {
            var html = Encoding.UTF8.GetString(original);
            if (!html.Contains(ScriptMarker, StringComparison.OrdinalIgnoreCase))
            {
                return original;
            }

            var updatedHtml = html;
            int start;
            while ((start = updatedHtml.IndexOf(BeginMarker, StringComparison.Ordinal)) >= 0)
            {
                var end = updatedHtml.IndexOf(EndMarker, start, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }

                updatedHtml = updatedHtml.Remove(start, (end - start) + EndMarker.Length);
            }

            updatedHtml = BareScriptTag.Replace(updatedHtml, string.Empty);

            if (string.Equals(updatedHtml, html, StringComparison.Ordinal))
            {
                return original;
            }

            var updated = Encoding.UTF8.GetBytes(updatedHtml);

            context.Response.Headers.Remove(HeaderNames.ETag);
            context.Response.Headers.Remove(HeaderNames.LastModified);
            context.Response.ContentLength = updated.Length;

            if (Interlocked.Exchange(ref _logged, 1) == 0)
            {
                _logger.LogInformation("AiSearch: the client script is not needed; removing it from index.html as it is served.");
            }

            return updated;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AiSearch: could not remove the client script from index.html.");
            return original;
        }
    }
}
