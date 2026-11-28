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
///     Calls and data routes answer later, on a thread-pool thread, so a slow handler never holds the
///     thread the browser asked on; files are handed over as a path and streamed by the native layer.
///     Push events stay on the web-message channel: a scheme can only answer, it cannot call the page.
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
    public PhotinoResourceResponse? Handle(object sender, ulong requestId, string method, string url,
                                           string requestHeaders, ReadOnlyMemory<byte> body)
    {
        try
        {
            var uri = new Uri(url);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);

            Log.Debug("scheme {Method} {Path}", method, uri.PathAndQuery);

            if (path.Equals("/rpc", StringComparison.Ordinal) || path.StartsWith("/rpc/", StringComparison.Ordinal))
                return Call(requestId, method, body);

            if (_data is not null && path.StartsWith("/data/", StringComparison.Ordinal))
                return Forward(requestId, method, uri, requestHeaders, body);

            return File(path);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Scheme request for {Url} failed", url);
            return Error(500, "Internal Server Error");
        }
    }

    /// <summary>
    ///     Starts the bridge on a worker thread and answers when it is done, so the page's thread is
    ///     free while a handler works.
    /// </summary>
    private PhotinoResourceResponse? Call(ulong requestId, string method, ReadOnlyMemory<byte> body)
    {
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            return Error(405, "Method Not Allowed");

        var request = body.IsEmpty ? "{}" : Encoding.UTF8.GetString(body.Span);

        _ = Task.Run(async () =>
        {
            try
            {
                var reply = await NativeBridge.HandleAndReplyAsync(_window, request);

                Reply(requestId, new PhotinoResourceResponse
                {
                    Headers = "Content-Type: application/json; charset=utf-8\r\nCache-Control: no-store",
                    Body = new MemoryStream(Encoding.UTF8.GetBytes(reply ?? "null"))
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Scheme call failed");
                Reply(requestId, Error(500, "Internal Server Error"));
            }
        });

        // The answer is sent above; the browser waits for it on the request that was left open.
        return null;
    }

    /// <summary>One request for the app's data routes, forwarded and answered when the pipeline is.</summary>
    private PhotinoResourceResponse? Forward(ulong requestId, string method, Uri uri, string requestHeaders,
                                             ReadOnlyMemory<byte> body)
    {
        var target = uri.PathAndQuery["/data/".Length..];

        _ = Task.Run(async () =>
        {
            try
            {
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

                using var response = await _data!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                var bytes = await response.Content.ReadAsByteArrayAsync();
                var headers = new StringBuilder();

                foreach (var header in response.Headers)
                    headers.Append(header.Key).Append(": ").AppendJoin(", ", header.Value).Append("\r\n");

                foreach (var header in response.Content.Headers)
                    headers.Append(header.Key).Append(": ").AppendJoin(", ", header.Value).Append("\r\n");

                Reply(requestId, new PhotinoResourceResponse
                {
                    StatusCode = (int)response.StatusCode,
                    Headers = headers.ToString(),
                    Body = new MemoryStream(bytes)
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Scheme data request for {Path} failed", target);
                Reply(requestId, Error(502, "Bad Gateway"));
            }
        });

        return null;
    }

    /// <summary>One file from the embedded copy or the folder that overrides it.</summary>
    private PhotinoResourceResponse? File(string path)
    {
        var relative = path.TrimStart('/');

        // Nothing outside the root, and nothing that climbs out of it.
        if (relative.Length == 0)
            relative = "index.html";

        if (relative.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return Error(400, "Bad Request");

        var file = _files.GetFileInfo(relative);

        if (!file.Exists || file.IsDirectory)
        {
            // A route the interface owns is answered by the app, not by a 404.
            relative = "index.html";
            file = _files.GetFileInfo(relative);

            if (!file.Exists || file.IsDirectory)
                return Error(404, "Not Found");
        }

        var contentType = _contentTypes.TryGetContentType(relative, out var known) ? known : "application/octet-stream";

        // The bundler fingerprints everything under assets/, so those never change under one name.
        var cache = relative.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
            ? "public, max-age=31536000, immutable"
            : "no-cache";

        var headers = $"Content-Type: {contentType}\r\nCache-Control: {cache}";

        // A file on disk is streamed by the native layer; one that only exists inside the assembly
        // has to be read here.
        if (file.PhysicalPath is { Length: > 0 } physical)
            return new PhotinoResourceResponse
            {
                Headers = $"{headers}\r\nContent-Length: {file.Length}",
                FilePath = physical
            };

        return new PhotinoResourceResponse
        {
            Headers = $"{headers}\r\nContent-Length: {file.Length}",
            Body = file.CreateReadStream()
        };
    }

    /// <summary>Sends an answer for a request that was left open, and never throws into the pool.</summary>
    private static void Reply(ulong requestId, PhotinoResourceResponse? response)
    {
        try
        {
            if (response is not null)
                PhotinoWindow.ReplyResource(requestId, response);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not answer scheme request {Request}", requestId);
        }
    }

    private static PhotinoResourceResponse Error(int status, string reason) =>
        new()
        {
            StatusCode = status,
            Headers = "Content-Type: application/json; charset=utf-8\r\nCache-Control: no-store",
            Body = new MemoryStream(Encoding.UTF8.GetBytes($"{{\"ok\":false,\"error\":\"{reason}\"}}"))
        };
}
