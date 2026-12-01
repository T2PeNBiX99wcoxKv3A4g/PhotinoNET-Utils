using System.Runtime.Versioning;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using JetBrains.Annotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using PhotinoNetUtils.Utils;

namespace PhotinoNetUtils.Hosting;

/// <summary>
///     The local Kestrel instance that serves the built interface to a Photino web view. It listens
///     on a Unix domain socket by default: a path in the user's temp folder instead of a port, so no
///     TCP listener exists for another program to find, scan or firewall. A debug build asks for a
///     loopback port instead, because the Vite dev server forwards the data routes to it.
/// </summary>
[PublicAPI]
public sealed class StaticServer : IDisposable
{
    private readonly WebApplication _application;
    private readonly bool _relativeDataUrl;
    private readonly string _scheme;

    private StaticServer(WebApplication application, Uri address, string token, string? socketPath,
                         bool relativeDataUrl, string scheme)
    {
        _application = application;
        Address = address;
        Token = token;
        SocketPath = socketPath;
        _relativeDataUrl = relativeDataUrl;
        _scheme = scheme;
    }

    /// <summary>The address Kestrel bound, e.g. <c>http://127.0.0.1:54321</c>.</summary>
    public Uri Address { get; }

    /// <summary>The address without a trailing slash, ready for composing page URLs.</summary>
    public string BaseUrl => Address.GetLeftPart(UriPartial.Authority);

    /// <summary>
    ///     The Unix domain socket Kestrel listens on, or null when it fell back to a loopback port.
    /// </summary>
    public string? SocketPath { get; }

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
    public string DataUrl =>
        SocketPath is not null ? $"{_scheme}://app/data" :
        _relativeDataUrl ? $"/data/{Token}" :
        $"{BaseUrl}/data/{Token}";

    public void Dispose()
    {
        _application.DisposeAsync().AsTask().GetAwaiter().GetResult();

        if (SocketPath is { Length: > 0 } socket)
            Try.Run(() => File.Delete(socket));
    }

    /// <summary>
    ///     Starts the server and waits until Kestrel is listening. The content root is a folder owned
    ///     by the app, so the server cannot drop a <c>wwwroot</c> next to the executable. Embedded
    ///     files are read from <paramref name="assembly" /> under
    ///     <paramref name="embeddedResourcePath" />.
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
        var webRoot = Path.Combine(contentRoot, "wwwroot");
        Directory.CreateDirectory(webRoot);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = contentRoot,
            WebRootPath = webRoot
        });

        // Serilog owns the console; Kestrel's own startup chatter would only duplicate it.
        builder.Logging.ClearProviders();

        var socketPath = useUnixSocket ? UnixSocketPath() : null;

        if (socketPath is { Length: > 0 })
        {
            // A socket file left behind by a crash cannot be bound again; the name is unique per run,
            // but deleting it first makes a restart after an unclean exit work all the same.
            Try.Run(() => File.Delete(socketPath));

            builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(socketPath));
        }
        else
        {
            // A fixed port is what a dev server's proxy points at; 0 asks the OS for a free one and
            // the real one is read back after StartAsync below.
            builder.WebHost.UseUrls($"http://127.0.0.1:{port?.ToString() ?? "0"}");
        }

        var origins = allowedOrigins?.ToArray() ?? [];

        if (origins.Length > 0)
            builder.Services.AddCors();

        // Files on disk win, so a build can be overridden without touching the embedded copy.
        builder.Environment.WebRootFileProvider = new CompositeFileProvider(
            builder.Environment.WebRootFileProvider,
            new ManifestEmbeddedFileProvider(
                assembly ?? Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly(),
                embeddedResourcePath));

        var application = builder.Build();

        if (origins.Length > 0)
            application.UseCors(policy => policy
                .WithOrigins(origins)
                .AllowAnyHeader()
                .AllowAnyMethod());

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        application.UseDefaultFiles();
        application.UseStaticFiles(new StaticFileOptions
        {
            DefaultContentType = "text/plain"
        });

        // After the static files, so a route and a file never fight over a name: the route wins where
        // it exists and everything else still falls through to the built interface.
        map?.Invoke(application, token);

        try
        {
            application.StartAsync().GetAwaiter().GetResult();
        }
        catch (IOException ex) when (port is not null)
        {
            // The usual cause is a second instance of the app, or another program on that port. The
            // bare socket error names neither, and a fixed port is the one a dev server points at.
            Try.Run(() => application.DisposeAsync().AsTask().GetAwaiter().GetResult());

            throw new InvalidOperationException(
                $"Port {port} is already in use; another instance may be running.", ex);
        }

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
                    System.Diagnostics.Debug.WriteLine($"Could not restrict the socket mode: {exception.Message}");
                }
            }

            return new(application, new Uri("http://localhost"), token, socketPath, relativeDataUrl, scheme);
        }

        var address = application.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?
            .Addresses.FirstOrDefault();

        if (address is null || !Uri.TryCreate(address, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("Kestrel did not report the address it bound.");

        return new(application, uri, token, null, relativeDataUrl, scheme);
    }

    /// <summary>Owner-only mode for the socket, which Windows does not have.</summary>
    [UnsupportedOSPlatform("windows")]
    private static void RestrictSocket(string path) =>
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    /// <summary>A short, unique socket path, or null when it would not fit in a socket address.</summary>
    private static string? UnixSocketPath()
    {
        CleanAbandonedSockets();

        var path = Path.Combine(
            Path.GetTempPath(),
            $"yafm-{Environment.ProcessId:x}-{Random.Shared.Next(0x1000, 0xffff):x}.sock");

        // sun_path is 104 bytes on macOS and 108 on Linux; a longer path cannot be bound at all.
        return path.Length <= 100 ? path : null;
    }

    /// <summary>
    ///     Removes socket files a killed process left behind. A file that still answers belongs to a
    ///     running instance and is left alone; deleting it would take that instance's path away.
    /// </summary>
    private static void CleanAbandonedSockets()
    {
        Try.Run(() =>
        {
            foreach (var candidate in Directory.EnumerateFiles(Path.GetTempPath(), "yafm-*.sock"))
            {
                if (IsListening(candidate))
                    continue;

                Try.Run(() => File.Delete(candidate));
            }
        });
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
}
