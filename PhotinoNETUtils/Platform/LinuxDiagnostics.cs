using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PhotinoNetUtils.Extensions;
using PhotinoNetUtils.Utils;
using Serilog;

namespace PhotinoNetUtils.Platform;

/// <summary>
///     Logs the Linux facts that decide which integrations can work: the session type (several window
///     behaviours are Wayland limitations, not bugs) and whether a tray host is installed.
/// </summary>
[SupportedOSPlatform("linux")]
public static class LinuxDiagnostics
{
    /// <summary>Soname of the AppIndicator library that is present, or null when there is none.</summary>
    public static string? AppIndicatorLibrary { get; } = ProbeAppIndicator();

    /// <summary>
    ///     Whether the session draws through Wayland, where GTK has no status icon at all.
    /// </summary>
    /// <remarks>
    ///     <c>GtkStatusIcon</c> creates the widget it draws into only for an X11 display, so on Wayland
    ///     nothing is ever shown and a window hidden into the tray could not be brought back. GDK can be
    ///     forced onto X11 through XWayland with <c>GDK_BACKEND=x11</c>, which brings the icon back.
    /// </remarks>
    public static bool IsWayland { get; } =
        Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 } &&
        Environment.GetEnvironmentVariable("GDK_BACKEND") != "x11";

    public static void Write()
    {
        Log.Information(
            "Linux session: type={SessionType} desktop={Desktop} wayland={Wayland} display={Display}",
            Variable("XDG_SESSION_TYPE"), Variable("XDG_CURRENT_DESKTOP"),
            Variable("WAYLAND_DISPLAY"), Variable("DISPLAY"));

        Log.Information("Linux paths: config={Config} local={Local}",
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

        // The icon itself is GTK's status icon, shown by the native layer; the appindicator library
        // only says whether this desktop has something to show it in.
        Log.Information("Tray support: {Support}", AppIndicatorLibrary is { } library
            ? $"GTK status icon, with {library} present for the desktop"
            : "GTK status icon; this desktop reports no tray host");

        // Native libraries report through GLib's logging; mirror it into the log file as well.
        LinuxGtk.RouteAllLogDomains();
    }

    private static string Variable(string name) =>
        Environment.GetEnvironmentVariable(name) ?? "<unset>";

    private static string? ProbeAppIndicator()
    {
        // The Ayatana fork is the maintained one; distributions may still ship the original.
        foreach (var name in new[]
                 {
                     "libayatana-appindicator3.so.1", "libappindicator3.so.1"
                 })
        {
            var found = Try.Run(() => NativeLibrary.TryLoad(name, out _) ? name : null)
                .GetOrElse(ex =>
                {
                    Log.Debug(ex, "Failed to probe {Library}", name);
                    return null;
                });

            if (found is not null)
                return found;
        }

        return null;
    }
}