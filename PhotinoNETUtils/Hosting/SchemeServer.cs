using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using JetBrains.Annotations;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Embedded;
using Photino.NET;
using PhotinoNetUtils.Extensions;
using PhotinoNetUtils.Messaging;
using PhotinoNetUtils.Utils;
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
    /// <summary>
    ///     A data response larger than this is written to a temporary file and streamed from there,
    ///     so a large download never sits in this process's heap.
    /// </summary>
    private const long SpoolThreshold = 4 * 1024 * 1024;

    private readonly IFileProvider _files;
    private readonly ManifestEmbeddedFileProvider? _embedded;
    private readonly FileExtensionContentTypeProvider _contentTypes = new();
    private readonly ConcurrentDictionary<string, (long Length, long Ticks, string ETag)> _etags = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _embeddedCache = new(StringComparer.OrdinalIgnoreCase);
    private PhotinoWindow? _window;
    private HttpClient? _data;
    private StaticServer? _dataServer;
    private bool _inProcess;

    private SchemeServer(IFileProvider files, ManifestEmbeddedFileProvider? embedded)
    {
        _files = files;
        _embedded = embedded;
    }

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

        var embedded = new ManifestEmbeddedFileProvider(
            assembly ?? Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly(),
            embeddedResourcePath);
        providers.Add(embedded);

        return new SchemeServer(new CompositeFileProvider(providers), embedded);
    }

    /// <summary>
    ///     Reads the small embedded interface into memory on a worker thread while the window is
    ///     still being built, so the first request answers from the cache instead of opening
    ///     assembly resources on the UI thread. A failure here only leaves the lazy per-request load.
    /// </summary>
    public void WarmUp() =>
        _ = Task.Run(() => Try.Run(() => WarmEmbedded()).OnFailure(ex => Log.Debug(ex, "Could not warm up the interface")));

    private void WarmEmbedded(string directory = "", int depth = 0)
    {
        if (_embedded is null || depth > 8)
            return;

        foreach (var entry in _embedded.GetDirectoryContents(directory))
        {
            var relative = directory.Length == 0 ? entry.Name : $"{directory}/{entry.Name}";

            if (entry.IsDirectory)
                WarmEmbedded(relative, depth + 1);
            else if (entry.Exists)
                EmbeddedBytes(relative, entry);
        }
    }

    private byte[] EmbeddedBytes(string relative, IFileInfo file)
    {
        if (_embeddedCache.TryGetValue(relative, out var known))
            return known;

        using var stream = file.CreateReadStream();
        using var memory = new MemoryStream(file.Length is > 0 and <= int.MaxValue ? (int)file.Length : 0);
        stream.CopyTo(memory);
        var bytes = memory.ToArray();

        return _embeddedCache.GetOrAdd(relative, bytes);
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
        _dataServer = server;
        _inProcess = server.InProcess;

        if (_inProcess)
            return this;

        if (server.SocketPath is not null)
        {
            var handler = new SocketsHttpHandler
            {
                // Read the path for every connection: if the socket was lost and replaced, the
                // replacement has a different path.
                ConnectCallback = (_, token) =>
                {
                    var socket = server.SocketPath;
                    return socket is { Length: > 0 }
                        ? ConnectUnixSocket(socket, token)
                        : ValueTask.FromException<Stream>(new IOException("The data server has no socket."));
                }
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
                return Call(sender, requestId, method, body);

            if ((_inProcess || _data is not null) &&
                (path.Equals("/data", StringComparison.Ordinal) ||
                 path.StartsWith("/data/", StringComparison.Ordinal)))
                return Forward(requestId, method, uri, requestHeaders, body);

            return File(path, method, requestHeaders);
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
    private PhotinoResourceResponse? Call(object sender, ulong requestId, string method, ReadOnlyMemory<byte> body)
    {
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            return Error(405, "Method Not Allowed");

        var request = body.IsEmpty ? "{}" : Encoding.UTF8.GetString(body.Span);
        var window = sender as PhotinoWindow ?? _window;

        _ = Task.Run(async () =>
        {
            try
            {
                var reply = await NativeBridge.HandleAndReplyAsync(window, request);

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
        var pathAndQuery = uri.PathAndQuery;
        var target = pathAndQuery.StartsWith("/data/", StringComparison.Ordinal)
            ? pathAndQuery["/data/".Length..]
            : pathAndQuery.Length > "/data".Length ? pathAndQuery["/data".Length..] : "";

        // The request memory belongs to the caller; keep a private copy for the deferred send.
        var payload = body.ToArray();

        _ = Task.Run(async () =>
        {
            try
            {
                if (_inProcess)
                {
                    var answer = await _dataServer!.HandleDataAsync(method, uri, requestHeaders ?? "", payload);

                    if (answer.StatusCode >= 400)
                        Log.Warning("Scheme data request {Target} answered {Status}", target, answer.StatusCode);

                    Reply(requestId, answer);
                    return;
                }

                using var response = await SendDataAsync(method, target, payload, requestHeaders);

                if (!response.IsSuccessStatusCode)
                    Log.Warning("Scheme data request {Target} answered {Status}", target, (int)response.StatusCode);

                var headers = new StringBuilder();

                foreach (var header in response.Headers)
                    headers.Append(header.Key).Append(": ").AppendJoin(", ", header.Value).Append("\r\n");

                foreach (var header in response.Content.Headers)
                    headers.Append(header.Key).Append(": ").AppendJoin(", ", header.Value).Append("\r\n");

                var status = (int)response.StatusCode;
                var (memory, spool) = await ReadBodyAsync(response.Content);

                Reply(requestId, new PhotinoResourceResponse
                {
                    StatusCode = status,
                    Headers = headers.ToString(),
                    Body = memory,
                    FilePath = spool
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Scheme data request for {Path} failed", target);
                Reply(requestId, _inProcess ? Error(500, "Internal Server Error") : Error(502, "Bad Gateway"));
            }
        });

        return null;
    }

    /// <summary>
    ///     Sends one data request, replacing a lost socket and retrying the request instead of
    ///     letting the page stay on a broken transport until the app restarts.
    /// </summary>
    private async Task<HttpResponseMessage> SendDataAsync(string method, string target, byte[] payload,
                                                          string requestHeaders)
    {
        const int attempts = 3;

        for (var attempt = 0; ; attempt++)
        {
            using var request = BuildDataRequest(method, target, payload, requestHeaders);

            try
            {
                return await _data!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            }
            catch (Exception ex) when (attempt + 1 < attempts && _dataServer is not null)
            {
                if (!await _dataServer.EnsureTransportAsync())
                    throw;

                Log.Warning("Data request {Target} failed; retrying ({Error})", target, ex.Message);
            }
        }
    }

    private static HttpRequestMessage BuildDataRequest(string method, string target, byte[] payload,
                                                       string requestHeaders)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), target);

        if (payload.Length > 0)
            request.Content = new ReadOnlyMemoryContent(payload);

        var normalized = (requestHeaders ?? "").Replace("\\r\\n", "\r\n", StringComparison.Ordinal);

        foreach (var line in normalized.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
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

        return request;
    }

    /// <summary>One file from the embedded copy or the folder that overrides it.</summary>
    private PhotinoResourceResponse? File(string path, string method, string requestHeaders)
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
            {
                Log.Warning("scheme file {Relative} not found", relative);
                return Error(404, "Not Found");
            }
        }

        var contentType = _contentTypes.TryGetContentType(relative, out var known) ? known : "application/octet-stream";

        // The bundler fingerprints everything under assets/, so those never change under one name.
        var cache = relative.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
            ? "public, max-age=31536000, immutable"
            : "no-cache";

        var physical = file.PhysicalPath;
        var lastModified = file.LastModified;
        var etag = physical is { Length: > 0 }
            ? $"\"{file.Length:x}-{lastModified.UtcTicks:x}\""
            : EmbeddedETag(relative, file);

        var validators = new StringBuilder()
            .Append("Cache-Control: ").Append(cache)
            .Append("\r\nETag: ").Append(etag);

        if (lastModified > DateTimeOffset.UnixEpoch)
            validators.Append("\r\nLast-Modified: ")
                .Append(lastModified.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture));

        if (IsNotModified(method, requestHeaders, etag, lastModified))
            return new PhotinoResourceResponse
            {
                StatusCode = 304,
                Headers = validators.ToString()
            };

        var headers = new StringBuilder()
            .Append("Content-Type: ").Append(contentType)
            .Append("\r\n").Append(validators)
            .Append("\r\nContent-Length: ").Append(file.Length)
            .ToString();

        if (method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            return new PhotinoResourceResponse
            {
                Headers = headers
            };

        // A file on disk is streamed by the native layer; one that only exists inside the assembly
        // has to be read here.
        if (physical is { Length: > 0 })
            return new PhotinoResourceResponse
            {
                Headers = headers,
                FilePath = physical
            };

        // An embedded file this large is copied out once, so the native layer streams it too.
        if (file.Length > SpoolThreshold)
        {
            var spool = CreateSpool();

            using (var input = file.CreateReadStream())
            using (var output = new FileStream(spool, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                input.CopyTo(output);

            return new PhotinoResourceResponse
            {
                Headers = headers,
                FilePath = spool
            };
        }

        var embedded = EmbeddedBytes(relative, file);

        return new PhotinoResourceResponse
        {
            Headers = headers,
            Body = new MemoryStream(embedded, writable: false)
        };
    }

    /// <summary>
    ///     Embedded files have no stable timestamp of their own, so their ETag is a cached content
    ///     hash: a rebuild changes it even when the file's length stays the same.
    /// </summary>
    private string EmbeddedETag(string relative, IFileInfo file)
    {
        var ticks = file.LastModified.UtcTicks;

        if (_etags.TryGetValue(relative, out var cached) && cached.Length == file.Length && cached.Ticks == ticks)
            return cached.ETag;

        string hash;

        if (file.Length > SpoolThreshold)
        {
            using var stream = file.CreateReadStream();
            hash = Convert.ToHexString(SHA256.HashData(stream))[..16].ToLowerInvariant();
        }
        else
        {
            hash = Convert.ToHexString(SHA256.HashData(EmbeddedBytes(relative, file)))[..16].ToLowerInvariant();
        }

        var etag = $"\"{hash}-{file.Length:x}\"";
        _etags[relative] = (file.Length, ticks, etag);
        return etag;
    }

    private static bool IsNotModified(string method, string requestHeaders, string etag, DateTimeOffset lastModified)
    {
        if (!method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
            !method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            return false;

        var ifNoneMatch = Header(requestHeaders, "If-None-Match");

        if (!string.IsNullOrWhiteSpace(ifNoneMatch))
        {
            if (ifNoneMatch.Trim() == "*")
                return true;

            foreach (var token in ifNoneMatch.Split(','))
                if (WeakEquals(token.Trim(), etag))
                    return true;

            return false;
        }

        if (lastModified <= DateTimeOffset.UnixEpoch)
            return false;

        var ifModifiedSince = Header(requestHeaders, "If-Modified-Since");

        return DateTimeOffset.TryParse(ifModifiedSince, CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var since) &&
               lastModified.ToUnixTimeSeconds() <= since.ToUnixTimeSeconds();
    }

    private static bool WeakEquals(string left, string right)
    {
        if (left.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
            left = left[2..];

        if (right.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
            right = right[2..];

        return string.Equals(left, right, StringComparison.Ordinal);
    }

    private static string Header(string? requestHeaders, string name)
    {
        var normalized = (requestHeaders ?? "").Replace("\\r\\n", "\r\n", StringComparison.Ordinal);

        foreach (var line in normalized.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');

            if (colon > 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return line[(colon + 1)..].Trim();
        }

        return "";
    }

    /// <summary>
    ///     Reads a response body, keeping it in memory while it is small and moving it to a spool file
    ///     once it grows past the threshold. The length is checked first when the server sent one, so
    ///     a known-large body is never read into memory at all.
    /// </summary>
    private static async Task<(MemoryStream? Body, string? Spool)> ReadBodyAsync(HttpContent content)
    {
        if (content.Headers.ContentLength is { } length && length > SpoolThreshold)
        {
            var spool = CreateSpool();

            await using var file = new FileStream(spool, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            await content.CopyToAsync(file);

            return (null, spool);
        }

        await using var stream = await content.ReadAsStreamAsync();
        var memory = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);

        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer);

                if (read == 0)
                    break;

                if (memory.Length + read > SpoolThreshold)
                {
                    // Past the threshold: everything read so far, and the rest of the stream, goes to a
                    // file the native layer streams.
                    var spool = CreateSpool();

                    await using var file = new FileStream(spool, FileMode.CreateNew, FileAccess.Write, FileShare.Read);

                    memory.Position = 0;
                    await memory.CopyToAsync(file);
                    await file.WriteAsync(buffer.AsMemory(0, read));

                    while ((read = await stream.ReadAsync(buffer)) > 0)
                        await file.WriteAsync(buffer.AsMemory(0, read));

                    memory.Dispose();
                    return (null, spool);
                }

                await memory.WriteAsync(buffer.AsMemory(0, read));
            }

            memory.Position = 0;
            return (memory, null);
        }
        catch
        {
            memory.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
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

    /// <summary>
    ///     A new file for a spooled answer. Files from earlier runs are swept when the directory is
    ///     first used: the browser streams a spool only while its request is alive.
    /// </summary>
    internal static string CreateSpool()
    {
        var directory = Path.Combine(Path.GetTempPath(), "yafm-scheme");
        Directory.CreateDirectory(directory);

        var stale = DateTime.UtcNow - TimeSpan.FromHours(1);

        foreach (var file in Directory.EnumerateFiles(directory, "*.bin"))
        {
            try
            {
                if (System.IO.File.GetLastWriteTimeUtc(file) < stale)
                    System.IO.File.Delete(file);
            }
            catch (IOException)
            {
                // Another process is still streaming it.
            }
        }

        return Path.Combine(directory, $"{Guid.NewGuid():N}.bin");
    }

    /// <summary>Answers with a block of text and no cache.</summary>
    public static PhotinoResourceResponse Text(string text, string contentType) =>
        new()
        {
            Headers = $"Content-Type: {contentType}\r\nCache-Control: no-store",
            Body = new MemoryStream(Encoding.UTF8.GetBytes(text))
        };

    /// <summary>A plain error answer the page can show as a failed call.</summary>
    public static PhotinoResourceResponse Error(int status, string reason) =>
        new()
        {
            StatusCode = status,
            Headers = "Content-Type: application/json; charset=utf-8\r\nCache-Control: no-store",
            Body = new MemoryStream(Encoding.UTF8.GetBytes($"{{\"ok\":false,\"error\":\"{reason}\"}}"))
        };
}
