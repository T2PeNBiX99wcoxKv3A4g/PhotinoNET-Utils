using System.Runtime.Versioning;
using JetBrains.Annotations;

namespace PhotinoNetUtils.Platform;

/// <summary>
///     Window chrome on GTK that Photino does not wrap: client-side framing, and the answer to whether
///     the screen can carry a transparent window at all.
/// </summary>
/// <remarks>
///     <para>
///         <c>PhotinoWindow.WindowHandle</c> returns the <c>GtkWindow*</c>, so the window is passed in
///         and nothing has to be looked up.
///     </para>
///     <para>
///         The compositor does the actual work, which is also what makes the move and resize work on
///         Wayland: GDK turns the request into an xdg_toplevel move/resize and ignores the
///         coordinates.
///     </para>
/// </remarks>
[PublicAPI]
[SupportedOSPlatform("linux")]
public static class LinuxWindow
{
    /// <summary>
    ///     Whether the compositor can round the window itself. It cannot: a window without decorations
    ///     is a plain square to it, so the interface has to paint the corners — which needs an RGBA
    ///     visual.
    /// </summary>
    [Obsolete("Transparency now belongs to the native layer: create the window with " +
              "PhotinoWindow.Transparent and it is applied before the page loads.")]
    public static bool CanPaintCorners => LinuxGtk.CanBeTransparent;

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
        LinuxGtk.WithWindow(gtkWindow, LinuxGtk.ApplyClientSideFrame);

    /// <summary>
    ///     Makes the window's own background transparent, so the rounded corners the interface paints
    ///     are not filled in behind.
    /// </summary>
    /// <remarks>
    ///     A window created with <c>PhotinoWindow.Transparent</c> already has the RGBA visual and the
    ///     cleared web view background, so this is only useful for a window that was created opaque.
    /// </remarks>
    [Obsolete("Create the window with PhotinoWindow.Transparent; the native layer applies the RGBA " +
              "visual and clears the web view background before the page loads.")]
    public static bool EnableTransparency(IntPtr gtkWindow) =>
        LinuxGtk.MakeTransparent(gtkWindow) && LinuxGtk.MakeWebViewTransparent(gtkWindow);
}
