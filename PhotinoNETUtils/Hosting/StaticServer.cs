using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using JetBrains.Annotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Photino.NET;
using PhotinoNetUtils.Utils;
using Serilog;

namespace PhotinoNetUtils.Hosting;

/// <summary>
///     Hosts the app's data routes and embedded interface for a Photino web view. A release app
///     should use <see cref="StartInProcess" />: the scheme handler calls the route pipeline in the
///     same process, so there is no socket, port or Kestrel listener. A debug build uses
///     <see cref="Start" /> with a loopback port, because the Vite dev server forwards the data
///     routes to it. The Unix socket mode of <see cref="Start" /> remains for existing apps and keeps
///     the socket in the app's own folder with replacement if its path disappears.
/// </summary>
[PublicAPI]
public sealed class StaticServer : IDisposable
{
    private readonly Lock _gate = new();
    private readonly LaunchOptions _options;
    private readonly SemaphoreSlim _recovery = new(1, 1);
    private readonly InProcessServer? _inProcess;
    private WebApplication _application;
    private Uri _address;
    private string? _socketPath;
    private bool _disposed;

    private StaticServer(LaunchOptions options, string token, WebApplication application, Uri address,
                         string? socketPath, InProcessServer? inProcess)
    {
        _options = options;
        Token = token;
        _application = application;
        _address = address;
        _socketPath = socketPath;
        _inProcess = inProcess;
    }

    /// <summary>The address Kestrel bound, e.g. <c>http://127.0.0.1:54321</c>.</summary>
    public Uri Address
    {
        get
        {
            lock (_gate)
                return _address;
        }
    }

    /// <summary>Whether the routes answer without a network listener, through the scheme handler.</summary>
    public bool InProcess => _inProcess is not null;

    /// <summary>The address without a trailing slash, ready for composing page URLs.</summary>
    public string BaseUrl => Address.GetLeftPart(UriPartial.Authority);

    /// <summary>
    ///     The Unix domain socket Kestrel currently listens on, or null when it fell back to a
    ///     loopback port. The path changes if a lost socket had to be replaced.
    /// </summary>
    public string? SocketPath
    {
        get
        {
            lock (_gate)
                return _socketPath;
        }
    }

    /// <summary>
    ///     This run's secret. Routes registered by <c>map</c> live under <c>/data/&lt;token&gt;/</c>.
    ///     The socket is already private to the user; the token keeps the routes unreachable even if
    ///     something does get onto it.
    /// </summary>
    public string Token { get; }

    /// <summary>
    ///     The prefix the page uses for everything <c>map</c> registered. It is the app's own scheme,
    ///     an absolute loopback URL, or a path when <c>relativeDataUrl</c> was asked for.
    /// </summary>
    public string DataUrl
    {
        get
        {
            if (InProcess || SocketPath is not null)
                return $"{_options.Scheme}://app/data";

            return _options.RelativeDataUrl ? $"/data/{Token}" : $"{BaseUrl}/data/{Token}";
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
        }

        _recovery.Wait();

        try
        {
            WebApplication application;
            string? socket;

            lock (_gate)
            {
                if (_disposed)
                    return;

                _disposed = true;
                application = _application;
                socket = _socketPath;
                _socketPath = null;
            }

            Try.Run(() => application.DisposeAsync().AsTask().GetAwaiter().GetResult());

            if (socket is { Length: > 0 })
                Try.Run(() => File.Delete(socket));
        }
        finally
        {
            _recovery.Release();
        }
    }

    /// <summary>
    ///     Starts the server and waits until Kestrel is listening. The content root is a folder owned
    ///     by the app, so the server cannot drop a <c>wwwroot</c> next to the executable. Embedded
    ///     files are read from <paramref name="assembly" /> under <paramref name="embeddedResourcePath" />.
    /// </summary>
    /// <param name="contentRoot">Folder Kestrel may write to.</param>
    /// <param name="assembly">Assembly whose embedded files are served when no file is on disk.</param>
    /// <param name="embeddedResourcePath">Prefix of those embedded files.</param>
    /// <param name="map">
    ///     Registers the app's routes; the second parameter is this run's <see cref="Token" />. The
    ///     routes answer under <c>/data/&lt;token&gt;/…</c> by convention and rarely need CORS.
    /// </param>
    /// <param name="allowedOrigins">
    ///     Extra origins allowed to call the routes, such as the Vite dev server in a debug build.
    ///     Static files and subresources are unaffected.
    /// </param>
    /// <param name="useUnixSocket">
    ///     Listen on a Unix domain socket instead of a loopback port. Falls back to a port when the
    ///     path would be too long for the platform's socket address.
    /// </param>
    /// <param name="port">
    ///     The loopback port to use instead of a free one. A dev server has to know where to forward,
    ///     so a build that talks to one fixes it.
    /// </param>
    /// <param name="relativeDataUrl">
    ///     Hand the page <c>/data/&lt;token&gt;</c> instead of an absolute URL. Use it when the page is
    ///     served by a dev server that forwards that path here: the page and its data then share one
    ///     origin, so no CORS is involved and the prefix still works from any page origin.
    /// </param>
    /// <param name="scheme">
    ///     The app scheme the page is served from. It only names the prefix a socket-backed server
    ///     hands out, which is <c>{scheme}://app/data</c>.
    /// </param>
    public static StaticServer Start(
        string contentRoot,
        Assembly? assembly = null,
        string embeddedResourcePath = "Resources/wwwroot",
        Action<WebApplication, string>? map = null,
        IEnumerable<string>? allowedOrigins = null,
        bool useUnixSocket = true,
        int? port = null,
        bool relativeDataUrl = false,
        string scheme = "yafm")
    {
        return Create(contentRoot, assembly, embeddedResourcePath, map, allowedOrigins?.ToArray() ?? [],
            useUnixSocket, port, relativeDataUrl, scheme, false);
    }

    /// <summary>
    ///     Starts the route pipeline without binding a socket or port. The release interface reaches
    ///     it through <see cref="SchemeServer" /> on the app's own scheme, and the scheme handler
    ///     answers in this same process. Nothing listens on the network.
    /// </summary>
    /// <param name="contentRoot">Folder the app owns; the embedded interface and routes use it.</param>
    /// <param name="assembly">Assembly whose embedded interface is served.</param>
    /// <param name="embeddedResourcePath">Prefix of those embedded files.</param>
    /// <param name="map">Registers the app's routes under <c>/data/&lt;token&gt;/…</c>.</param>
    /// <param name="scheme">The app scheme the page is served from.</param>
    public static StaticServer StartInProcess(
        string contentRoot,
        Assembly? assembly = null,
        string embeddedResourcePath = "Resources/wwwroot",
        Action<WebApplication, string>? map = null,
        string scheme = "yafm") =>
        Create(contentRoot, assembly, embeddedResourcePath, map, [], false, null, false, scheme, true);

    private static StaticServer Create(string contentRoot, Assembly? assembly, string embeddedResourcePath,
                                       Action<WebApplication, string>? map, string[] allowedOrigins,
                                       bool useUnixSocket, int? port, bool relativeDataUrl, string scheme,
                                       bool inProcess)
    {
        var options = new LaunchOptions(
            Path.GetFullPath(contentRoot),
            assembly,
            embeddedResourcePath,
            map,
            allowedOrigins,
            useUnixSocket,
            port,
            relativeDataUrl,
            scheme,
            inProcess);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var launched = Launch(options, token);

        return new(options, token, launched.Application, launched.Address, launched.SocketPath,
            launched.InProcess);
    }

    /// <summary>
    ///     Answers one <c>/data</c> request through the in-process ASP.NET pipeline. The scheme
    ///     handler's page-facing path has no token, so it is rewritten to the route map's token path
    ///     just as the debug Kestrel server would see it.
    /// </summary>
    internal Task<PhotinoResourceResponse> HandleDataAsync(string method, Uri uri, string requestHeaders,
                                                           byte[] body)
    {
        var server = _inProcess ?? throw new InvalidOperationException("This server is not in-process.");

        var absolute = Uri.UnescapeDataString(uri.AbsolutePath);
        var relative = absolute.Equals("/data", StringComparison.Ordinal) ? ""
            : absolute.StartsWith("/data/", StringComparison.Ordinal)
                ? absolute["/data/".Length..]
                : absolute.TrimStart('/');
        var path = $"/data/{Token}/{relative}";

        return server.SendAsync(_application.Services, method, path, uri.Query, requestHeaders, body);
    }

    /// <summary>
    ///     Makes sure the socket transport can accept the next request, replacing the listener when
    ///     its path disappeared. Returns false when the replacement could not be started.
    /// </summary>
    internal async Task<bool> EnsureTransportAsync(CancellationToken token = default)
    {
        if (IsTransportReady())
            return true;

        await _recovery.WaitAsync(token).ConfigureAwait(false);

        try
        {
            WebApplication previous;
            string? previousSocket;

            lock (_gate)
            {
                if (_disposed)
                    return false;

                if (_socketPath is null || (File.Exists(_socketPath) && IsListening(_socketPath)))
                    return true;

                previous = _application;
                previousSocket = _socketPath;
            }

            LaunchResult replacement;

            try
            {
                replacement = Launch(_options, Token);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not replace the lost data server socket at {Socket}", previousSocket);
                return false;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    Try.Run(() => replacement.Application.DisposeAsync().AsTask().GetAwaiter().GetResult());
                    return false;
                }

                _application = replacement.Application;
                _address = replacement.Address;
                _socketPath = replacement.SocketPath;
            }

            Try.Run(() => previous.DisposeAsync().AsTask().GetAwaiter().GetResult());

            if (previousSocket is { Length: > 0 })
                Try.Run(() => File.Delete(previousSocket));

            Log.Warning("Data server socket {Old} disappeared; listening on {New}",
                previousSocket ?? "(none)", replacement.SocketPath);

            return true;
        }
        finally
        {
            _recovery.Release();
        }
    }

    private bool IsTransportReady()
    {
        string? path;

        lock (_gate)
        {
            if (_disposed)
                return false;

            path = _socketPath;
        }

        // A port-backed server keeps its listener; only a missing socket path needs a replacement.
        return path is null || (File.Exists(path) && IsListening(path));
    }

    private static LaunchResult Launch(LaunchOptions options, string token)
    {
        var webRoot = Path.Combine(options.ContentRoot, "wwwroot");
        Directory.CreateDirectory(webRoot);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = options.ContentRoot,
            WebRootPath = webRoot
        });

        // Serilog owns the console; Kestrel's own startup chatter would only duplicate it.
        builder.Logging.ClearProviders();

        var inProcess = options.InProcess ? new InProcessServer() : null;
        string? socketPath = null;

        if (inProcess is not null)
        {
            // The scheme handler executes the pipeline directly; no listener is bound at all.
            builder.WebHost.UseServer(inProcess);
        }
        else
        {
            socketPath = options.UseUnixSocket ? UnixSocketPath(options.ContentRoot) : null;

            if (socketPath is { Length: > 0 })
            {
                // A socket file left behind by a crash cannot be bound again; the name is unique per
                // run, but deleting it first makes a restart after an unclean exit work all the same.
                Try.Run(() => File.Delete(socketPath));

                builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(socketPath));
            }
            else
            {
                // A fixed port is what a dev server's proxy points at; 0 asks the OS for a free one
                // and the real one is read back after StartAsync below.
                builder.WebHost.UseUrls($"http://127.0.0.1:{options.Port?.ToString() ?? "0"}");
            }
        }

        if (options.AllowedOrigins.Length > 0)
            builder.Services.AddCors();

        // Files on disk win, so a build can be overridden without touching the embedded copy.
        builder.Environment.WebRootFileProvider = new CompositeFileProvider(
            builder.Environment.WebRootFileProvider,
            new ManifestEmbeddedFileProvider(
                options.Assembly ?? Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly(),
                options.EmbeddedResourcePath));

        var application = builder.Build();

        if (options.AllowedOrigins.Length > 0)
            application.UseCors(policy => policy
                .WithOrigins(options.AllowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod());

        application.UseDefaultFiles();
        application.UseStaticFiles(new StaticFileOptions
        {
            DefaultContentType = "text/plain"
        });

        // After the static files, so a route and a file never fight over a name: the route wins where
        // it exists and everything else still falls through to the built interface.
        options.Map?.Invoke(application, token);

        try
        {
            application.StartAsync().GetAwaiter().GetResult();
        }
        catch (IOException ex) when (options.Port is not null)
        {
            // The usual cause is a second instance of the app, or another program on that port. The
            // bare socket error names neither, and a fixed port is the one a dev server points at.
            Try.Run(() => application.DisposeAsync().AsTask().GetAwaiter().GetResult());

            throw new InvalidOperationException(
                $"Port {options.Port} is already in use; another instance may be running.", ex);
        }
        catch
        {
            Try.Run(() => application.DisposeAsync().AsTask().GetAwaiter().GetResult());
            throw;
        }

        if (inProcess is not null)
            return new(application, new Uri("http://localhost"), null, inProcess);

        if (socketPath is { Length: > 0 })
        {
            // The socket is created with the process umask; make it owner-only where the platform has
            // file modes. Windows uses the folder's ACL, which is already the user's profile.
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    RestrictSocket(socketPath);
                }
                catch (Exception exception)
                {
                    // The socket still works; only its mode stays whatever the umask produced.
                    Debug.WriteLine($"Could not restrict the socket mode: {exception.Message}");
                }
            }

            return new(application, new Uri("http://localhost"), socketPath, null);
        }

        var address = application.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?
            .Addresses.FirstOrDefault();

        if (address is null || !Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            Try.Run(() => application.DisposeAsync().AsTask().GetAwaiter().GetResult());
            throw new InvalidOperationException("Kestrel did not report the address it bound.");
        }

        return new(application, uri, null, null);
    }

    /// <summary>Owner-only mode for the socket, which Windows does not have.</summary>
    [UnsupportedOSPlatform("windows")]
    private static void RestrictSocket(string path) =>
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

    /// <summary>
    ///     A short, unique socket path in the app's own folder, or in temp only when the app path is
    ///     too long, or null when neither fits a socket address.
    /// </summary>
    private static string? UnixSocketPath(string contentRoot)
    {
        CleanAbandonedSockets(contentRoot);
        CleanAbandonedSockets(Path.GetTempPath());

        var name = $"yafm-{Environment.ProcessId:x}-{Random.Shared.Next(0x1000, 0xffff):x}.sock";
        var owned = Path.Combine(contentRoot, name);

        if (FitsSocketAddress(owned))
            return owned;

        var temporary = Path.Combine(Path.GetTempPath(), name);
        return FitsSocketAddress(temporary) ? temporary : null;
    }

    private static bool FitsSocketAddress(string path) =>
        Encoding.UTF8.GetByteCount(path) <= 100;

    /// <summary>
    ///     Removes socket files a killed process left behind. Only a path whose owning process is
    ///     gone is removed: a probe that fails transiently must never take a live server's path away.
    /// </summary>
    private static void CleanAbandonedSockets(string directory)
    {
        Try.Run(() =>
        {
            if (!Directory.Exists(directory))
                return;

            foreach (var candidate in Directory.EnumerateFiles(directory, "yafm-*.sock"))
            {
                if (IsProcessAlive(SocketOwnerPid(candidate)))
                    continue;

                Try.Run(() => File.Delete(candidate));
            }
        });
    }

    private static int SocketOwnerPid(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var parts = name.Split('-');

        return parts.Length == 3 &&
               parts[0].Equals("yafm", StringComparison.Ordinal) &&
               int.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var pid)
            ? pid
            : 0;
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
            return true;

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            // When in doubt, keep the file.
            return true;
        }
    }

    /// <summary>True when something is still accepting connections on that socket file.</summary>
    private static bool IsListening(string path)
    {
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        try
        {
            probe.Connect(new UnixDomainSocketEndPoint(path));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed record LaunchOptions(
        string ContentRoot,
        Assembly? Assembly,
        string EmbeddedResourcePath,
        Action<WebApplication, string>? Map,
        string[] AllowedOrigins,
        bool UseUnixSocket,
        int? Port,
        bool RelativeDataUrl,
        string Scheme,
        bool InProcess);

    private readonly record struct LaunchResult(WebApplication Application, Uri Address, string? SocketPath,
                                                InProcessServer? InProcess);
}
