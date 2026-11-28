using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using JetBrains.Annotations;
using PhotinoNetUtils.Extensions;
using PhotinoNetUtils.Utils;
using Serilog;

namespace PhotinoNetUtils.Platform;

/// <summary>
///     Window chrome on GTK: transparency, client-side framing and compositor-driven state.
/// </summary>
/// <remarks>
///     <para>
///         <c>PhotinoWindow.WindowHandle</c> returns the <c>GtkWindow*</c>, so the window is passed in
///         and nothing has to be looked up. The overloads that take a title stay for callers that only
///         have one, but are obsolete: two windows can share a title, so a lookup can pick the wrong
///         one.
///     </para>
///     <para>
///         The compositor does the actual work, which is also what makes the move and resize work on
///         Wayland: GDK turns the request into an xdg_toplevel move/resize and ignores the
///         coordinates, so the values below only matter on X11.
///     </para>
/// </remarks>
[PublicAPI]
[SupportedOSPlatform("linux")]
public static partial class LinuxWindow
{
    private const string GtkLibrary = "libgtk-3.so.0";
    private const int LeftButton = 1;

    /// <summary>GtkOrientation.Horizontal.</summary>
    private const int GtkOrientationHorizontal = 0;

    // GdkWindowEdge: north-west, north, north-east, west, east, south-west, south, south-east.
    private static readonly Dictionary<string, int> Edges = new(StringComparer.OrdinalIgnoreCase)
    {
        ["topleft"] = 0,
        ["top"] = 1,
        ["topright"] = 2,
        ["left"] = 3,
        ["right"] = 4,
        ["bottomleft"] = 5,
        ["bottom"] = 6,
        ["bottomright"] = 7
    };

    /// <summary>
    ///     The zoomed state this app asked for, per window title. Some compositors do not report it
    ///     back, so the toggle needs an answer of its own to alternate reliably.
    /// </summary>
    private static readonly Dictionary<string, bool> MaximizedByTitle = new(StringComparer.Ordinal);

    /// <summary>
    ///     Whether the compositor can round the window itself. It cannot: a window without decorations
    ///     is a plain square to it, so the interface has to paint the corners — which needs an RGBA
    ///     visual.
    /// </summary>
    public static bool CanPaintCorners => LinuxGtk.CanBeTransparent;

    [Obsolete("Call PhotinoWindow.StartDragging() instead.")]
    public static bool BeginDrag(string title) =>
        LinuxGtk.WithWindow(title, window =>
        {
            var (x, y) = Pointer();
            gtk_window_begin_move_drag(window, LeftButton, x, y, EventTime());
        });

    [Obsolete("Call PhotinoWindow.StartResizing(edge) instead.")]
    public static bool BeginResize(string title, string direction) =>
        Edges.TryGetValue(direction, out var edge) &&
        LinuxGtk.WithWindow(title, window =>
        {
            var (x, y) = Pointer();
            gtk_window_begin_resize_drag(window, edge, LeftButton, x, y, EventTime());
        });

    /// <summary>
    ///     Toggles the zoomed state and reports the state the window ended up in.
    /// </summary>
    /// <remarks>
    ///     The state is remembered per title as well: some compositors never report it back — a tiling
    ///     window manager may turn the request into a tile, and the answer only arrives on the next
    ///     configure event — which would otherwise leave the window stuck maximized.
    /// </remarks>
    [Obsolete("Call PhotinoWindow.SetMaximized(!window.Maximized) instead.")]
    public static bool ToggleMaximize(string title) =>
        Try.Run(() =>
        {
            var window = LinuxGtk.FindByTitle(title);
            if (window == IntPtr.Zero)
                return false;

            var maximized = !gtk_window_is_maximized(window) && !MaximizedByTitle.GetValueOrDefault(title);
            MaximizedByTitle[title] = maximized;

            if (maximized)
                gtk_window_maximize(window);
            else
                gtk_window_unmaximize(window);

            return maximized;
        }).GetOrElse(ex =>
        {
            Log.Debug(ex, "GTK window lookup for {Title} failed", title);
            return false;
        });

    /// <summary>
    ///     Makes GTK draw the window without decorations of its own, so the interface can draw the
    ///     whole window.
    /// </summary>
    /// <remarks>
    ///     Wayland has no "no frame" request: a client either draws its own decorations or lets the
    ///     compositor draw them, and the compositor is free to ignore a request to stay undecorated —
    ///     which is what KWin does. A custom (empty) titlebar puts GTK into client-side decorations,
    ///     and turning decorations off then removes the titlebar it would have drawn.
    /// </remarks>
    public static bool UseClientSideFrame(IntPtr gtkWindow) =>
        LinuxGtk.WithWindow(gtkWindow, window =>
        {
            gtk_window_set_titlebar(window, gtk_box_new(GtkOrientationHorizontal, 0));
            LinuxGtk.SetDecorated(window, false);
        });

    [Obsolete("Pass window.WindowHandle instead of the title; the lookup can pick a different window.")]
    public static bool UseClientSideFrame(string title) =>
        LinuxGtk.WithWindow(title, window =>
        {
            gtk_window_set_titlebar(window, gtk_box_new(GtkOrientationHorizontal, 0));
            LinuxGtk.SetDecorated(window, false);
        });

    /// <summary>
    ///     Makes the window's own background transparent, so the rounded corners the interface paints
    ///     are not filled in behind. Call once the native window exists; false when the screen cannot
    ///     do it, in which case the window stays an opaque square.
    /// </summary>
    public static bool EnableTransparency(IntPtr gtkWindow) =>
        LinuxGtk.MakeTransparent(gtkWindow) && LinuxGtk.MakeWebViewTransparent(gtkWindow);

    [Obsolete("Pass window.WindowHandle instead of the title; the lookup can pick a different window.")]
    public static bool EnableTransparency(string title)
    {
        var gtkWindow = LinuxGtk.FindByTitle(title);
        return gtkWindow != IntPtr.Zero && EnableTransparency(gtkWindow);
    }

    private static (int X, int Y) Pointer() =>
        LinuxGtk.TryGetPointerPosition(out var x, out var y) ? (x, y) : (0, 0);

    private static uint EventTime() =>
        Try.Run(gtk_get_current_event_time).GetOrElse(_ => 0u);

    [LibraryImport(GtkLibrary)]
    private static partial IntPtr gtk_box_new(int orientation, int spacing);

    [LibraryImport(GtkLibrary)]
    private static partial void gtk_window_set_titlebar(IntPtr window, IntPtr titlebar);

    [LibraryImport(GtkLibrary)]
    private static partial void gtk_window_begin_move_drag(IntPtr window, int button, int rootX, int rootY,
        uint timestamp);

    [LibraryImport(GtkLibrary)]
    private static partial void gtk_window_begin_resize_drag(IntPtr window, int edge, int button, int rootX,
        int rootY, uint timestamp);

    [LibraryImport(GtkLibrary)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gtk_window_is_maximized(IntPtr window);

    [LibraryImport(GtkLibrary)]
    private static partial void gtk_window_maximize(IntPtr window);

    [LibraryImport(GtkLibrary)]
    private static partial void gtk_window_unmaximize(IntPtr window);

    [LibraryImport(GtkLibrary)]
    private static partial uint gtk_get_current_event_time();
}