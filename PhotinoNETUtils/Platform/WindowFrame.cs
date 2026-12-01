using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using JetBrains.Annotations;
using PhotinoNetUtils.Interop;

namespace PhotinoNetUtils.Platform;

/// <summary>
///     Removes the native title bar while keeping an ordinary resizable window frame. A popup
///     "chromeless" window is invisible to the shell and to tiling window managers (GlazeWM never
///     manages one), so the frame stays and only the non-client area is dropped: the interface then
///     draws its own title bar inside the client area.
/// </summary>
[PublicAPI]
[SupportedOSPlatform("windows")]
[Obsolete("Use PhotinoWindow.SetChromeless(true, keepFrame: true): the native window procedure " +
          "drops the non-client area while the shell keeps seeing an ordinary window. This managed " +
          "subclass is no longer needed.")]
public static partial class WindowFrame
{
    private const int GwlWndProc = -4;
    private const uint WmNcCalcSize = 0x0083;
    private const uint WmNcDestroy = 0x0082;
    private const uint SwpFrameChanged = 0x0020;

    /// <summary>
    ///     The delegate and the original procedure are kept per window. A single static pair let a second
    ///     window overwrite the first one's chain, and calling a procedure that belongs to another window
    ///     (or a delegate that was collected) is an access violation.
    /// </summary>
    private static readonly Dictionary<IntPtr, Frame> Frames = [];

    public static void RemoveTitleBar(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || Frames.ContainsKey(hWnd))
            return;

        NativeMethods.WndProcDelegate proc = WindowProc;
        var previous = NativeMethods.SetWindowLongPtr(hWnd, GwlWndProc,
            Marshal.GetFunctionPointerForDelegate(proc));

        // Zero means the window refused the change. Calling that "previous" later would crash, so the
        // frame is left alone instead.
        if (previous == IntPtr.Zero)
            return;

        Frames[hWnd] = new(proc, previous);

        // The new non-client calculation only takes effect once the frame is recalculated.
        NativeMethods.SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
            NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder
            | NativeMethods.SwpNoActivate | SwpFrameChanged);
    }

    private static IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (!Frames.TryGetValue(hWnd, out var frame))
            return DefWindowProc(hWnd, msg, wParam, lParam);

        // Put the original procedure back before the window goes away. Windows reuses handles, and a
        // reused one must never inherit a chain that no longer exists.
        if (msg == WmNcDestroy)
        {
            NativeMethods.SetWindowLongPtr(hWnd, GwlWndProc, frame.Previous);
            Frames.Remove(hWnd);
            return CallWindowProc(frame.Previous, hWnd, msg, wParam, lParam);
        }

        if (msg != WmNcCalcSize || wParam == IntPtr.Zero)
            return CallWindowProc(frame.Previous, hWnd, msg, wParam, lParam);

        // The whole window becomes client area. A maximized window is inflated by the resize frame,
        // so clamp that back to the work area instead of running the interface off the screen.
        if (IsZoomed(hWnd) && TryGetWorkArea(hWnd, out var workArea))
        {
            Marshal.WriteInt32(lParam, 0, workArea.Left);
            Marshal.WriteInt32(lParam, 4, workArea.Top);
            Marshal.WriteInt32(lParam, 8, workArea.Right);
            Marshal.WriteInt32(lParam, 12, workArea.Bottom);
        }

        return IntPtr.Zero;
    }

    private static bool TryGetWorkArea(IntPtr hWnd, out NativeMethods.Rect workArea)
    {
        workArea = default;
        var monitor = MonitorFromWindow(hWnd, NativeMethods.MonitorDefaultToNearest);
        var info = new NativeMethods.MonitorInfo
        {
            cbSize = Marshal.SizeOf<NativeMethods.MonitorInfo>()
        };

        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
            return false;

        workArea = info.rcWork;
        return true;
    }

    [LibraryImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static partial IntPtr CallWindowProc(IntPtr previous, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsZoomed(IntPtr hWnd);

    /// <summary>One window's subclass: the delegate has to stay reachable while the window lives.</summary>
    private sealed record Frame(NativeMethods.WndProcDelegate Proc, IntPtr Previous);
}