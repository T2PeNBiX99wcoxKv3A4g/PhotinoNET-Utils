using System.Diagnostics;
using System.Net;
using JetBrains.Annotations;
using PhotinoNetUtils.Extensions;
using PhotinoNetUtils.Messaging;
using PhotinoNetUtils.Platform;
using PhotinoNetUtils.Utils;
using Serilog;

namespace PhotinoNetUtils.Updates;

/// <summary>The repository and asset shape one application uses for its releases.</summary>
/// <remarks>
///     <para>
///         <see cref="ReleasePageUrl" /> and <see cref="LogDirectory" /> can be omitted. The page
///         defaults to the repository's latest release
///         (<c>https://github.com/{owner}/{repository}/releases/latest</c>), and the log folder to
///         <see cref="AppPaths.LogDirectory" /> for <see cref="AppName" />.
///     </para>
///     <para>
///         The constructor keeps the original positional order, so passing a page or folder that is
///         not the default still works as before.
///     </para>
/// </remarks>
[PublicAPI]
public sealed record UpdateOptions
{
    public UpdateOptions(
        string Owner,
        string Repository,
        string AppName,
        string CurrentVersion,
        string AssetPattern,
        string? ReleasePageUrl = null,
        string? LogDirectory = null,
        Action? Shutdown = null,
        Action<string, object?>? Notify = null,
        string Branch = "master",
        string ChangelogPath = "CHANGELOG.md",
        string TagPattern = "v{version}")
    {
        this.Owner = Owner;
        this.Repository = Repository;
        this.AppName = AppName;
        this.CurrentVersion = CurrentVersion;
        this.AssetPattern = AssetPattern;
        this.ReleasePageUrl = string.IsNullOrWhiteSpace(ReleasePageUrl)
            ? $"https://github.com/{Owner}/{Repository}/releases/latest"
            : ReleasePageUrl;
        this.LogDirectory = string.IsNullOrWhiteSpace(LogDirectory)
            ? AppPaths.LogDirectory(AppName)
            : LogDirectory;
        this.Shutdown = Shutdown;
        this.Notify = Notify;
        this.Branch = Branch;
        this.ChangelogPath = ChangelogPath;
        this.TagPattern = TagPattern;
    }

    public string Owner { get; init; }
    public string Repository { get; init; }
    public string AppName { get; init; }
    public string CurrentVersion { get; init; }
    public string AssetPattern { get; init; }

    /// <summary>The releases page the UI opens; derived from the repository when not supplied.</summary>
    public string ReleasePageUrl { get; init; }

    /// <summary>Where the log folder lives; <see cref="AppPaths.LogDirectory" /> when not supplied.</summary>
    public string LogDirectory { get; init; }

    public Action? Shutdown { get; init; }
    public Action<string, object?>? Notify { get; init; }
    public string Branch { get; init; }
    public string ChangelogPath { get; init; }

    /// <summary>
    ///     The release tag a version maps to, <c>{version}</c> standing for the version itself. The
    ///     download is fetched from this tag and not from <c>releases/latest</c>: a build that has
    ///     been running for a while still knows the version it saw, and the latest release may have
    ///     moved past it, which leaves the asset missing.
    /// </summary>
    public string TagPattern { get; init; }
}

/// <summary>Body for <c>update.status</c> and <c>update.check</c>.</summary>
[PublicAPI]
public sealed record UpdateCheckPayload(string Current, string Latest, bool Available);

/// <summary>Body for an update action that only needs to say whether it started.</summary>
[PublicAPI]
public sealed record UpdateAckPayload(bool Ok, string? Error = null);

/// <summary>
///     One <c>update.progress</c> event. <see cref="Phase" /> is <c>changelog</c>,
///     <c>downloading</c>, <c>ready</c>, <c>cancelled</c> or <c>error</c>.
/// </summary>
[PublicAPI]
public sealed record UpdateProgressPayload(
    string Phase,
    long Downloaded,
    long Total,
    int Percent,
    string? Error = null);

/// <summary>Body for <c>update.changelog</c>, fetched from the repository's markdown file.</summary>
[PublicAPI]
public sealed record UpdateChangelogPayload(string Text);

/// <summary>
///     Shared check, download and install flow for a GitHub release. It deliberately uses the raw
///     version file and the release download redirect instead of the GitHub API, so checking and
///     downloading are not limited by the API's anonymous rate limit.
/// </summary>
[PublicAPI]
public sealed class UpdateService : IDisposable
{
    private const string WindowsOnlyError = "Updates are only supported on Windows.";

    /// <summary>
    ///     How often a download looks again for an installer that is still being uploaded. The
    ///     workflow publishes the new version before it builds the files, so a download can arrive
    ///     in the minutes when the release exists but its assets do not.
    /// </summary>
    private const int AssetAttempts = 3;

    /// <summary>
    ///     The shortest gap between two <c>update.progress</c> events. Small on purpose: an installer
    ///     is a second or two of transfer, and a coarser gap collapses that into a couple of jumps
    ///     that read as no progress at all.
    /// </summary>
    private const int ProgressInterval = 50;

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ChangelogTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AssetRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly ILogger Logger = Log.ForContext<UpdateService>();

    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly HttpClient _client;
    private readonly Lock _gate = new();
    private readonly UpdateOptions _options;
    private UpdateCheckPayload? _cached;
    private DateTime _cachedAt;
    private CancellationTokenSource? _download;
    private bool _downloading;
    private string? _readyPath;

    public UpdateService(UpdateOptions options)
    {
        _options = options;
        _client = new()
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        _client.DefaultRequestHeaders.UserAgent.Add(
            new(options.AppName, options.CurrentVersion));

        Cleanup();
        NativeBridge.MessageReceived += HandleMessageAsync;
    }

    /// <summary>Where a download is staged: one folder per app under the temp directory.</summary>
    private string DownloadDirectory => Path.Combine(Path.GetTempPath(), $"{_options.AppName}-update");

    public void Dispose()
    {
        NativeBridge.MessageReceived -= HandleMessageAsync;
        _download?.Cancel();
        _client.Dispose();
    }

    private Task<NativeResponse?> HandleMessageAsync(NativeContext context) => context.Request.Type switch
    {
        "update.status" => StatusAsync(context),
        "update.check" => CheckAsync(context),
        "update.download" => DownloadAsync(context),
        "update.cancel" => Task.FromResult<NativeResponse?>(Cancel(context)),
        "update.install" => Task.FromResult<NativeResponse?>(Install(context)),
        "update.openLogs" => Task.FromResult<NativeResponse?>(
            Open(context, _options.LogDirectory, "update.openLogs.result")),
        "update.openRelease" => Task.FromResult<NativeResponse?>(
            Open(context, _options.ReleasePageUrl, "update.openRelease.result")),
        _ => Task.FromResult<NativeResponse?>(null)
    };

    /// <summary>The automatic check: answers from the cache and stays silent when it cannot read.</summary>
    private async Task<NativeResponse?> StatusAsync(NativeContext context) =>
        context.Reply("update.status.result", await ResolveAsync(false));

    /// <summary>The check the user asked for: always reads the version file and reports a failure.</summary>
    private async Task<NativeResponse?> CheckAsync(NativeContext context) =>
        await ResolveAsync(true) is { } check
            ? context.Reply("update.check.result", check)
            : context.Fail("update.check.result",
                Localization.Localization.Get("error.updateCheckFailed"));

    private async Task<UpdateCheckPayload?> ResolveAsync(bool force)
    {
        await _checkGate.WaitAsync();
        try
        {
            if (!force && _cached is { } cached && DateTime.UtcNow - _cachedAt < CacheLifetime)
                return cached;

            var published = await Try.Run(() => ReadPublishedVersionAsync(force));

            if (published.Exception is { } exception)
            {
                Logger.Warning(exception, "Failed to check for a newer version");
                return null;
            }

            if (published.Value is not { Length: > 0 } latest)
                return null;

            var newer = IsNewer(latest, _options.CurrentVersion);
            var available = newer && await IsAssetPublishedAsync(latest);
            var check = new UpdateCheckPayload(_options.CurrentVersion, latest, available);

            // A version whose installers are still being built is not an update yet. Keeping that
            // answer out of the cache is what lets the next check find the files as soon as they
            // are there, instead of hiding the release for the rest of the cache lifetime.
            if (available || !newer)
            {
                _cached = check;
                _cachedAt = DateTime.UtcNow;
            }

            _options.Notify?.Invoke("update.checked", check);
            return check;
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private async Task<string> ReadPublishedVersionAsync(bool fresh)
    {
        using var timeout = new CancellationTokenSource(CheckTimeout);
        var url = $"https://raw.githubusercontent.com/{_options.Owner}/{_options.Repository}/{_options.Branch}/.version";

        // The raw host serves a branch file from its cache for five minutes, which is exactly the
        // window in which a new release has to show up. A check the user asked for reads past it.
        if (fresh)
            url += $"?checked={DateTime.UtcNow.Ticks}";

        using var response = await _client.GetAsync(url, timeout.Token);
        response.EnsureSuccessStatusCode();

        var text = await response.Content.ReadAsStringAsync(timeout.Token);
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";

        return line.TrimStart('v', 'V');
    }

    /// <summary>Where the installer of one version is downloaded from, by its release tag.</summary>
    private string AssetUrl(string version)
    {
        var versionText = version.TrimStart('v', 'V');
        var fileName = _options.AssetPattern.Replace("{version}", versionText);
        // The tag, not "latest": the newest release does not carry the assets of an older one.
        var tag = _options.TagPattern.Replace("{version}", versionText);

        return
            $"https://github.com/{_options.Owner}/{_options.Repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(fileName)}";
    }

    /// <summary>
    ///     Whether the installer of a version can be fetched yet. The new version is published in
    ///     the version file before the workflow builds the installers, so for a few minutes a newer
    ///     version has nothing to download; offering it during that time is what made the update
    ///     fail with a 404.
    /// </summary>
    private async Task<bool> IsAssetPublishedAsync(string version)
    {
        using var timeout = new CancellationTokenSource(CheckTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, AssetUrl(version));
            using var response = await _client.SendAsync(request, timeout.Token);

            // Anything but a plain "not there" is a network or server answer the download itself
            // reports better than this check can.
            return response.StatusCode is not HttpStatusCode.NotFound;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Could not look for the installer of {Version}", version);
            return true;
        }
    }

    /// <summary>Starts the download in the background; progress arrives as events.</summary>
    private async Task<NativeResponse?> DownloadAsync(NativeContext context)
    {
        if (!OperatingSystem.IsWindows())
            return Ack(context, "update.download.result", false, WindowsOnlyError);

        lock (_gate)
            if (_downloading)
                return Ack(context, "update.download.result", false, "A download is already running.");

        // A cached answer that already offers an update is what the window used to draw its own
        // "download and install" button, so it is good enough to start from: a fresh version read
        // plus the asset probe would keep the dialogue without a percentage for another second or
        // two. An answer that offers nothing still goes through the full check, which is what finds
        // a release published since the cache was written.
        var check = _cached is { Available: true } cached ? cached : await ResolveAsync(true);
        if (check is not { Available: true })
            return Ack(context, "update.download.result", false, "No update is available.");

        CancellationToken token;

        lock (_gate)
        {
            if (_downloading)
                return Ack(context, "update.download.result", false, "A download is already running.");

            _downloading = true;
            _readyPath = null;
            _download = new();
            token = _download.Token;
        }

        _ = Task.Run(() => DownloadCoreAsync(check.Latest, token), token);
        return Ack(context, "update.download.result", true, null);
    }

    private async Task DownloadCoreAsync(string version, CancellationToken token)
    {
        var part = "";

        try
        {
            Notify("update.progress", new UpdateProgressPayload("changelog", 0, 0, 0));

            // The notes are fetched beside the download, not in front of it: waiting for them held
            // the bar at "no percentage" for a whole extra round trip before the first byte moved.
            _ = PushChangelogAsync(token);

            var versionText = version.TrimStart('v', 'V');
            var fileName = _options.AssetPattern.Replace("{version}", versionText);

            ClearDownloadDirectory();

            var path = Path.Combine(DownloadDirectory, fileName);
            part = path + ".part";

            using var response = await GetAssetAsync(AssetUrl(version), token);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? 0;

            // A determinate start as soon as the size is known, so the bar can show the total and
            // grow from zero instead of sweeping until the first chunk happens to arrive.
            Notify("update.progress",
                new UpdateProgressPayload("downloading", 0, total, total > 0 ? 0 : -1));

            await using var source = await response.Content.ReadAsStreamAsync(token);

            long downloaded = 0;
            var lastPercent = total > 0 ? 0 : -2;
            var lastTick = 0L;

            await using (var target = File.Create(part))
            {
                var buffer = new byte[81920];
                int read;

                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), token);
                    downloaded += read;

                    var percent = total > 0
                        ? (int)Math.Min(100, downloaded * 100 / total)
                        : -1;
                    var now = Environment.TickCount64;

                    // A short interval, not a long one: the installer is often only a second or two
                    // of transfer, and a coarse interval turns that into a couple of jumps that read
                    // as no progress at all.
                    if (percent == lastPercent || now - lastTick < ProgressInterval && percent != 100)
                        continue;

                    Notify("update.progress",
                        new UpdateProgressPayload("downloading", downloaded, total, percent));
                    lastPercent = percent;
                    lastTick = now;
                }

                await target.FlushAsync(token);
            }

            File.Move(part, path, true);

            lock (_gate)
                _readyPath = path;

            Notify("update.progress", new UpdateProgressPayload("ready", downloaded, total, 100));
        }
        catch (OperationCanceledException)
        {
            Notify("update.progress", new UpdateProgressPayload("cancelled", 0, 0, 0));
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Update download failed");
            Notify("update.progress", new UpdateProgressPayload("error", 0, 0, 0, ex.Message));
        }
        finally
        {
            if (part.Length > 0)
                Try.Run(() => File.Delete(part));

            lock (_gate)
            {
                _downloading = false;
                _download?.Dispose();
                _download = null;
            }
        }
    }

    /// <summary>
    ///     Fetches the installer, looking again for a file that the release does not carry yet: the
    ///     workflow uploads the assets a few minutes after it publishes the version.
    /// </summary>
    private async Task<HttpResponseMessage> GetAssetAsync(string url, CancellationToken token)
    {
        for (var attempt = 0;; attempt++)
        {
            var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode)
                return response;

            if (response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                || attempt == AssetAttempts)
                return response;

            response.Dispose();
            Notify("update.progress", new UpdateProgressPayload("changelog", 0, 0, 0));
            await Task.Delay(AssetRetryDelay, token);
        }
    }

    /// <summary>
    ///     Reads the release notes and pushes them. Started beside the download, so a slow raw host
    ///     holds neither the transfer nor the percentage back; a failure only leaves the notes out.
    /// </summary>
    private Task PushChangelogAsync(CancellationToken token) =>
        Try.Run(async () =>
        {
            var changelog = await ReadChangelogAsync(token);

            if (changelog is { Length: > 0 })
                Notify("update.changelog", new UpdateChangelogPayload(changelog));
        });

    private async Task<string?> ReadChangelogAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ChangelogTimeout);

        var url =
            $"https://raw.githubusercontent.com/{_options.Owner}/{_options.Repository}/{_options.Branch}/{_options.ChangelogPath}";
        using var response = await _client.GetAsync(url, timeout.Token);

        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsStringAsync(timeout.Token)
            : null;
    }

    private NativeResponse Cancel(NativeContext context)
    {
        lock (_gate)
            _download?.Cancel();

        return Ack(context, "update.cancel.result", true, null);
    }

    private NativeResponse Install(NativeContext context)
    {
        if (!OperatingSystem.IsWindows())
            return Ack(context, "update.install.result", false, WindowsOnlyError);

        string? path;

        lock (_gate)
            path = _readyPath;

        if (path is null || !File.Exists(path))
            return Ack(context, "update.install.result", false, "There is no downloaded update.");

        try
        {
            // The MSI replaces this executable, so the installer starts while the app can still close
            // itself. Nothing shells out: the reply goes back, the app shuts down below, and an
            // installer that gets to the locked files first only asks for the app to be closed and
            // the install to be retried.
            var installer = Path.Combine(Environment.SystemDirectory, "msiexec.exe");

            var installerProcessId = Process.StartAndForget(new(installer)
            {
                ArgumentList =
                {
                    "/i",
                    path,
                    "/passive",
                    "/norestart"
                },
                UseShellExecute = false,
                CreateNoWindow = true
            });

            Logger.Information("Started the update installer from {Path} (pid {Pid})", path, installerProcessId);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Could not start the update installer");
            return Ack(context, "update.install.result", false, ex.Message);
        }

        // Let the reply reach the web view before the window goes away.
        _ = Task.Run(async () =>
        {
            await Task.Delay(100);
            _options.Shutdown?.Invoke();
        });

        return Ack(context, "update.install.result", true, null);
    }

    private static NativeResponse Open(NativeContext context, string target, string replyType)
    {
        try
        {
            SystemLauncher.Open(target);
            return Ack(context, replyType, true, null);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Could not open {Target}", target);
            return Ack(context, replyType, false, ex.Message);
        }
    }

    private void Notify(string type, object? data) => _options.Notify?.Invoke(type, data);

    private static NativeResponse Ack(NativeContext context, string type, bool ok, string? error) =>
        context.Reply(type, new UpdateAckPayload(ok, error));

    private static bool IsNewer(string latest, string current) =>
        Try.Run(() => Version.Parse(latest) > Version.Parse(current)).GetOrElse(exception =>
        {
            Logger.Debug(exception, "Could not compare versions {Latest} and {Current}", latest, current);
            return false;
        });

    /// <summary>Creates the download folder and drops whatever an earlier run left in it.</summary>
    private void ClearDownloadDirectory()
    {
        var directory = DownloadDirectory;
        Directory.CreateDirectory(directory);

        foreach (var file in Directory.EnumerateFiles(directory))
            Try.Run(() => File.Delete(file));
    }

    /// <summary>Removes a leftover installer from a previous run; it is no longer usable.</summary>
    private void Cleanup()
    {
        if (Directory.Exists(DownloadDirectory))
            ClearDownloadDirectory();
    }
}