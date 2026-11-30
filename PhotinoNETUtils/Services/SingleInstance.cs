using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using JetBrains.Annotations;
using PhotinoNetUtils.Extensions;
using PhotinoNetUtils.Utils;
using Serilog;

namespace PhotinoNetUtils.Services;

/// <summary>
///     Ensures a single running instance. Later launches forward their command-line arguments to the
///     first instance over a named pipe and then exit.
/// </summary>
/// <remarks>
///     <para>
///         The first-instance check is an exclusively locked file, not a named mutex: file locks are
///         enforced across processes by both platforms (share modes on Windows, <c>flock</c> on Unix),
///         whereas a named <see cref="Mutex" /> is not a reliable cross-process primitive on Unix.
///     </para>
///     <para>
///         The pipe name carries the identity of the settings directory, so the lock and the pipe cover
///         the same scope. A second profile — a test copy, a separate configuration — is a different
///         instance on both counts. A name shared across profiles would be actively harmful on Unix:
///         there a named pipe is a file in the temp directory, and creating a server unlinks whatever
///         is at that path, so the second profile would remove the endpoint the running one listens on.
///     </para>
/// </remarks>
public sealed class SingleInstance : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly FileStream? _lockFile;
    private readonly string _pipeName;

    public SingleInstance(string appName)
    {
        var directory = AppPaths.SettingsDirectory(appName);
        _pipeName = $"{appName}.Ipc.{Identity(directory)}";

        var path = Path.Combine(directory, "instance.lock");

        try
        {
            _lockFile = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            IsFirstInstance = true;
        }
        catch (IOException)
        {
            // Another instance already holds the lock.
            IsFirstInstance = false;
        }

        Log.Information("Single instance: {IsFirst} (lock {Path}, pipe {Pipe})", IsFirstInstance, path, _pipeName);
    }

    public bool IsFirstInstance { get; }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _lockFile?.Dispose();
    }

    /// <summary>
    ///     Hands the arguments to the already-running instance. Returns false on failure.
    /// </summary>
    [PublicAPI]
    public async Task<bool> ForwardAsync(IReadOnlyList<string> args) =>
        (await Try.Run(async () =>
        {
            await using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            await client.ConnectAsync(3000);

            await using var writer = new StreamWriter(client);
            await writer.WriteAsync(string.Join('\n', args));
            await writer.FlushAsync();

            Log.Information("Forwarded {Count} argument(s) to the running instance", args.Count);
            return true;
        })).GetOrElse(ex =>
        {
            Log.Warning(ex, "Failed to forward arguments to the running instance");
            return false;
        });

    /// <summary>
    ///     Starts the pipe server; <paramref name="onArguments" /> runs on a background thread.
    /// </summary>
    public void StartServer(Action<IReadOnlyList<string>> onArguments) =>
        _ = Task.Run(() => ServerLoopAsync(onArguments));

    /// <summary>
    ///     A short, stable suffix for the settings directory, so two profiles never share an endpoint.
    ///     The path is lower-cased on Windows because two spellings of one path must not produce two
    ///     instances there.
    /// </summary>
    private static string Identity(string directory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

        if (OperatingSystem.IsWindows())
            path = path.ToLowerInvariant();

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)), 0, 4).ToLowerInvariant();
    }

    private async Task ServerLoopAsync(Action<IReadOnlyList<string>> onArguments)
    {
        while (!_cts.IsCancellationRequested)
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(_cts.Token);

                using var reader = new StreamReader(server);
                var payload = await reader.ReadToEndAsync(_cts.Token);

                var args = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                // Every forwarded launch reaches the callback, including one with no arguments: a
                // second launch with no folder (Win+E, the Start menu) still asks for the window.
                onArguments(args);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "IPC server error");

                try
                {
                    await Task.Delay(250, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
    }
}