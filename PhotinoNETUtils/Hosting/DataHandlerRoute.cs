using JetBrains.Annotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Photino.NET;

namespace PhotinoNetUtils.Hosting;

/// <summary>A direct data route used by apps whose handler already returns a scheme response.</summary>
[PublicAPI]
public delegate Task<PhotinoResourceResponse> DataHandler(string path, string query, string? requestHeaders);

/// <summary>
///     Maps a <see cref="DataHandler" /> onto an ASP.NET application so the same handler answers
///     both the debug loopback server and the release in-process scheme pipeline.
/// </summary>
[PublicAPI]
public static class DataHandlerRoute
{
    public static void Map(WebApplication app, string token, DataHandler handler) =>
        app.MapGet($"/data/{token}/{{**path}}",
            (RequestDelegate)(context => ExecuteAsync(context, handler)));

    private static async Task ExecuteAsync(HttpContext context, DataHandler handler)
    {
        var headers = string.Join("\r\n",
            context.Request.Headers.Select(header => $"{header.Key}: {header.Value}"));
        var path = context.Request.RouteValues["path"] as string;

        var answer = await handler($"/data/{path}", context.Request.QueryString.Value ?? "", headers);

        context.Response.StatusCode = answer.StatusCode > 0 ? answer.StatusCode : StatusCodes.Status200OK;

        foreach (var (name, value) in Headers(answer.Headers))
        {
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;

            context.Response.Headers[name] = context.Response.Headers.TryGetValue(name, out var existing) &&
                                             existing.Count > 0
                ? $"{existing}, {value}"
                : value;
        }

        if (answer.FilePath is { Length: > 0 } file)
        {
            context.Response.ContentLength = new FileInfo(file).Length;
            await context.Response.SendFileAsync(file);
            return;
        }

        if (answer.Body is not { } body)
            return;

        await using (body)
        {
            if (body.CanSeek)
                context.Response.ContentLength = body.Length;

            await body.CopyToAsync(context.Response.Body);
        }
    }

    private static IEnumerable<(string Name, string Value)> Headers(string? text)
    {
        var normalized = (text ?? "").Replace("\\r\\n", "\r\n", StringComparison.Ordinal);

        foreach (var raw in normalized.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = raw.IndexOf(':');

            if (colon > 0)
                yield return (raw[..colon].Trim(), raw[(colon + 1)..].Trim());
        }
    }
}
