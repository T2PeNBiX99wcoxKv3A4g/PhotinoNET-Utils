using Photino.NET;
using PhotinoNetUtils.Platform;

namespace PhotinoNetUtils.Interop;

/// <summary>Builds the tray icon the native layer shows.</summary>
public static class TrayIconFactory
{
    /// <summary>
    ///     True when the toolkit can create a tray icon. The native icon needs a display connection,
    ///     which exists once the window does, so this no longer waits for anything.
    /// </summary>
    public static bool IsToolkitReady => true;

    /// <summary>
    ///     Whether the platform can show a notification-area tray icon at all: Windows always has a
    ///     tray, Linux needs an AppIndicator library loaded, and other platforms have none. A tray
    ///     that is supported can still fail to start, which only <see cref="ITrayIcon.Start" /> knows.
    /// </summary>
    public static bool IsSupported =>
        IsSupportedFor(OperatingSystem.IsWindows(), OperatingSystem.IsLinux(),
            OperatingSystem.IsLinux() ? LinuxDiagnostics.AppIndicatorLibrary : null);

    /// <summary>Platform capability check with explicit platform flags, for callers and tests.</summary>
    public static bool IsSupportedFor(bool windows, bool linux, string? appIndicatorLibrary) =>
        windows || linux && appIndicatorLibrary is not null;

    /// <summary>
    ///     Creates the tray icon. <see cref="ITrayIcon.Start" /> has to run on the thread that owns the
    ///     window: the icon reports through that window's message queue.
    /// </summary>
    /// <param name="appId">Stable application id; kept for callers that identify themselves.</param>
    /// <param name="tooltip">Hover text and indicator title.</param>
    /// <param name="iconPath">A real <c>.ico</c> (Windows) or <c>.png</c> (Linux) path.</param>
    /// <param name="onOpen">Primary click: show the main window.</param>
    /// <param name="menu">Context menu entries, in display order.</param>
    /// <param name="fallbackIconName">Unused: the native layer falls back to the generic icon itself.</param>
    public static ITrayIcon Create(
        string appId,
        string tooltip,
        string? iconPath,
        Action onOpen,
        IReadOnlyList<TrayMenuItem> menu,
        string? fallbackIconName = null) =>
        new PhotinoTrayIcon(tooltip, iconPath, onOpen, menu);

    /// <summary>Creates the standard Open / Settings / Exit tray menu, optionally with a reload action.</summary>
    public static ITrayIcon CreateStandard(
        string appId,
        string tooltip,
        string? iconPath,
        string openLabel,
        string settingsLabel,
        string exitLabel,
        Action onOpen,
        Action onSettings,
        Action onExit,
        Action? onReload = null,
        string reloadLabel = "Reload interface",
        string? fallbackIconName = null)
    {
        var menu = new List<TrayMenuItem>
        {
            new(openLabel, onOpen)
        };
        if (onReload is not null) menu.Add(new(reloadLabel, onReload));
        menu.Add(new(settingsLabel, onSettings));
        menu.Add(new(exitLabel, onExit, true));

        return Create(appId, tooltip, iconPath, onOpen, menu, fallbackIconName);
    }

    /// <summary>Starts a tray icon on the window's thread.</summary>
    public static void StartWhenReady(ITrayIcon tray, Action<Action> runOnMainWindow, Action<bool> onStarted) =>
        runOnMainWindow(() => onStarted(tray.Start()));
}
