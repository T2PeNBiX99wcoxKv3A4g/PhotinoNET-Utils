using System.Reflection;
using JetBrains.Annotations;
using PhotinoNetUtils.Interop;
using PhotinoNetUtils.Messaging;

namespace PhotinoNetUtils.Services;

/// <summary>Body for <c>app.info</c>: the build, the platform, and where the app writes its logs.</summary>
[PublicAPI]
public sealed record AppInfoPayload(string Version, string Platform, string LogDirectory, bool Rounded, bool Debug);

/// <summary>Body for <c>app.tray</c> and its <c>app.tray.changed</c> event.</summary>
[PublicAPI]
public sealed record TrayAvailablePayload(bool Available);

/// <summary>What the shared <c>app.info</c> and <c>app.tray</c> handlers report.</summary>
[PublicAPI]
public sealed record AppInfoOptions(
    Assembly Assembly,
    string LogDirectory,
    bool Debug,
    Func<bool>? Rounded = null,
    Func<bool>? TrayAvailable = null);

/// <summary>Answers <c>app.info</c> with the running build's version, platform and log folder.</summary>
/// <remarks>
///     <c>Debug</c> comes from the app, because the shared library is built once and released; its
///     own compile symbols say nothing about the app that is running. <c>Rounded</c> is evaluated per
///     request, so it can follow a window that draws its own frame on Linux.
/// </remarks>
[PublicAPI]
public sealed partial class AppInfoService : IDisposable
{
    private readonly AppInfoOptions _options;
    private readonly IDisposable _subscription;

    public AppInfoService(AppInfoOptions options)
    {
        _options = options;
        _subscription = NativeBridge.Subscribe(this);
    }

    public void Dispose() => _subscription.Dispose();

    [NativeMessage("app.info")]
    private NativeResponse Info(NativeContext context)
    {
        var rounded = _options.Rounded?.Invoke() ?? false;

        return context.Reply("app.info.result",
            new AppInfoPayload(
                BuildInfo.VersionOf(_options.Assembly),
                BuildInfo.Platform,
                _options.LogDirectory,
                rounded,
                _options.Debug));
    }

    /// <summary>
    ///     Reports whether the tray is available right now. The app supplies its own answer once the
    ///     tray has started; without one the platform capability is the answer.
    /// </summary>
    [NativeMessage("app.tray")]
    private NativeResponse Tray(NativeContext context) =>
        context.Reply("app.tray.result",
            new TrayAvailablePayload(_options.TrayAvailable?.Invoke() ?? TrayIconFactory.IsSupported));
}