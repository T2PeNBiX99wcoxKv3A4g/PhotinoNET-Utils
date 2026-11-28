using System.Net.Sockets;
using System.Reflection;
using System.Text;
using JetBrains.Annotations;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Embedded;
using Photino.NET;
using PhotinoNetUtils.Messaging;
using Serilog;

namespace PhotinoNetUtils.Hosting;

/// <summary>
///     Serves the app's own scheme from managed code: the built interface as files, and every call
///     the page makes as one request to <c>/rpc/&lt;type&gt;</c> whose body is the same envelope the
///     bridge uses. One origin for the page and everything it asks for, with no port or token in the
///     address — and no second transport to keep in step.
/// </summary>
/// <remarks>
///     The handler runs on the window's own thread, so keep the work short or async; a slow answer
///     holds the interface. Push events stay on the web-message channel: a scheme can only answer,
///     it cannot call the page.
/// </remarks>
[PublicAPI]
public sealed class SchemeServer
{
    private readonly IFileProvider _files;
    private readonly FileExtensionContentTypeProvider _contentTypes = new();
    private PhotinoWindow? _window;
    private HttpClient? _data;

    private SchemeServer(IFileProvider files) => _files = files;

    /// <summary>
    ///     Builds a server for one scheme. A folder under <paramref name="contentRoot" /> wins over
    ///     the copy embedded in the assembly, so a build can be overridden without rebuilding it.
    /// </summary>
    public static SchemeServer Create(string? contentRoot = null, Assembly? assembly = null,
                                      string embeddedResourcePath = "Resources/wwwroot")
    {
        var providers = new List<IFileProvider>();

        if (!string.IsNullOrWhiteSpace(contentRoot))
        {
            var directory = Path.Combine(contentRoot, "wwwroot");
            Directory.CreateDirectory(directory);
            providers.Add(new PhysicalFileProvider(directory));
        }

        providers.Add(new ManifestEmbeddedFileProvider(
            assembly ?? Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly(),
            embeddedResourcePath));

        return new SchemeServer(new CompositeFileProvider(providers));
    }

    /// <summary>The window the calls answer for. Set it before the page is loaded.</summary>
    public SchemeServer Attach(PhotinoWindow window)
    {
        _window = window;
        return this;
    }

    /// <summary>
    ///     Forwards <c>/data/…</c> to the app's data routes. They keep their own pipeline, so the page
    ///     still sees one origin while the routes stay where they are. On a Unix socket the client
    ///     connects to the socket file: the HTTP is the same, only the carrier differs.
    /// </summary>
    public SchemeServer ForwardData(StaticServer server)
    {
        if (server.SocketPath is { Length: > 0 } socket)
        {
            var handler = new SocketsHttpHandler
            {
                ConnectCallback = (_, token) => ConnectUnixSocket(socket, token)
            };

            _data = new HttpClient(handler)
            {
                BaseAddress = new Uri($"http://localhost/data/{server.Token}/"),
                Timeout = TimeSpan.FromMinutes(2)
            };
        }
        else
        {
            _data = new HttpClient
            {
                BaseAddress = new Uri($"{server.BaseUrl}/data/{server.Token}/"),
                Timeout = TimeSpan.FromMinutes(2)
            };
        }

        return this;
    }

    /// <summary>Opens one connection to a Unix domain socket, for the HTTP client above.</summary>
    private static async ValueTask<Stream> ConnectUnixSocket(string path, CancellationToken token)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The handler to register with <see cref="PhotinoWindow.RegisterResourceHandler" />.</summary>
    public Stream? Handle(object sender, string method, string url, string requestHeaders, ReadOnlyMemory<byte> body,
                          out int statusCode, out string responseHeaders)
    {
        try
        {
            var uri = new Uri(url);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);

            Log.Debug("scheme {Method} {Path}", method, uri.PathAndQuery);

            if (path.Equals("/rpc", StringComparison.Ordinal) || path.StartsWith("/rpc/", StringComparison.Ordinal))
                return Call(method, body, out statusCode, out responseHeaders);

            if (_data is not null && path.StartsWith("/data/", StringComparison.Ordinal))
                return Forward(method, uri, requestHeaders, body, out statusCode, out responseHeaders);

            return File(path, out statusCode, out responseHeaders);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Scheme request for {Url} failed", url);
            return Error(500, "Internal Server Error", out statusCode, out responseHeaders);
        }
    }

    /// <summary>Answers one bridge message with the envelope the page expects back.</summary>
    private Stream? Call(string method, ReadOnlyMemory<byte> body, out int statusCode, out string responseHeaders)
    {
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            return Error(405, "Method Not Allowed", out statusCode, out responseHeaders);

        var request = body.IsEmpty ? "{}" : Encoding.UTF8.GetString(body.Span);

        string? reply;

        try
        {
            reply = NativeBridge.HandleAndReplyAsync(_window, request).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Scheme call failed");
            return Error(500, "Internal Server Error", out statusCode, out responseHeaders);
        }

        statusCode = 200;
        responseHeaders = "Content-Type: application/json; charset=utf-8\r\nCache-Control: no-store";

        return new MemoryStream(Encoding.UTF8.GetBytes(reply ?? "null"));
    }

    /// <summary>One request for the app's data routes, answered by the pipeline behind them.</summary>
    private Stream? Forward(string method, Uri uri, string requestHeaders, ReadOnlyMemory<byte> body,
                            out int statusCode, out string responseHeaders)
    {
        var target = uri.PathAndQuery["/data/".Length..];

        using var request = new HttpRequestMessage(new HttpMethod(method), target);

        if (!body.IsEmpty)
            request.Content = new ByteArrayContent(body.ToArray());

        foreach (var line in (requestHeaders ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');

            if (colon <= 0)
                continue;

            var name = line[..colon].Trim();

            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = line[(colon + 1)..].Trim();

            if (!request.Headers.TryAddWithoutValidation(name, value))
                request.Content?.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = _data!.Send(request, HttpCompletionOption.ResponseContentRead);
        using var memory = new MemoryStream();
        response.Content.ReadAsStream().CopyTo(memory);

        var bytes = memory.ToArray();
        var headers = new StringBuilder();

        foreach (var header in response.Headers)
            headers.Append(header.Key).Append(": ").AppendJoin(", ", header.Value).Append("\r\n");

        foreach (var header in response.Content.Headers)
            headers.Append(header.Key).Append(": ").AppendJoin(", ", header.Value).Append("\r\n");

        statusCode = (int)response.StatusCode;
        responseHeaders = headers.ToString();

        return new MemoryStream(bytes);
    }

    /// <summary>One file from the embedded copy or the folder that overrides it.</summary>
    private Stream? File(string path, out int statusCode, out string responseHeaders)
    {
        var relative = path.TrimStart('/');

        // Nothing outside the root, and nothing that climbs out of it.
        if (relative.Length == 0)
            relative = "index.html";

        if (relative.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return Error(400, "Bad Request", out statusCode, out responseHeaders);

        var file = _files.GetFileInfo(relative);

        if (!file.Exists || file.IsDirectory)
        {
            // A route the interface owns is answered by the app, not by a 404.
            relative = "index.html";
            file = _files.GetFileInfo(relative);

            if (!file.Exists || file.IsDirectory)
                return Error(404, "Not Found", out statusCode, out responseHeaders);
        }

        using var stream = file.CreateReadStream();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);

        var bytes = memory.ToArray();
        var contentType = _contentTypes.TryGetContentType(relative, out var known) ? known : "application/octet-stream";

        // The bundler fingerprints everything under assets/, so those never change under one name.
        var cache = relative.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
            ? "public, max-age=31536000, immutable"
            : "no-cache";

        statusCode = 200;
        responseHeaders =
            $"Content-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nCache-Control: {cache}";

        return new MemoryStream(bytes);
    }

    private static Stream Error(int status, string reason, out int statusCode, out string responseHeaders)
    {
        statusCode = status;
        responseHeaders = "Content-Type: application/json; charset=utf-8\r\nCache-Control: no-store";

        return new MemoryStream(Encoding.UTF8.GetBytes($"{{\"ok\":false,\"error\":\"{reason}\"}}"));
    }
}
