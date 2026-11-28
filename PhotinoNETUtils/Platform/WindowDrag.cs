using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using JetBrains.Annotations;

namespace PhotinoNetUtils.Platform;

/// <summary>Starts a native window move from the web-drawn title bar.</summary>
/// <remarks>
///     <see cref="Photino.NET.PhotinoWindow.StartDragging" /> does this through the native library on
///     Windows and on Linux, so new code should call that rather than take the window handle here.
/// </remarks>
[PublicAPI]
[SupportedOSPlatform("windows")]
public static partial class WindowDrag
{
    private const uint WmNcLButtonDown = 0x00A1;
    private static readonly IntPtr HtCaption = 2;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReleaseCapture();

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    private static partial IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [Obsolete("Call PhotinoWindow.StartDragging() instead; this Win32-only path is kept for callers " +
              "that only have the window handle.")]
    public static void Begin(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero)
            return;

        ReleaseCapture();
        SendMessage(hWnd, WmNcLButtonDown, HtCaption, IntPtr.Zero);
    }
}