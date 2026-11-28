using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using JetBrains.Annotations;
using Photino.NET;
using Serilog;

namespace PhotinoNetUtils.Platform;

/// <summary>
///     Global key combinations that call back while the app runs.
/// </summary>
/// <remarks>
///     <para>
///         The combinations are registered with the native layer, which owns them on every platform
///         now: <c>RegisterHotKey</c> on Windows, a passive X11 grab or the desktop's
///         <c>GlobalShortcuts</c> portal on Linux, and an event monitor on macOS.
///     </para>
///     <para>
///         A combination another process already owns is refused by the platform. On Windows only,
///         the fallback polls <c>GetAsyncKeyState</c>, so the shortcut still fires — at the cost of
///         firing while the other application has the focus. The other platforms have no equivalent
///         that works without the compositor's consent, so a refused combination simply stays inert.
///     </para>
/// </remarks>
[PublicAPI]
public static partial class GlobalHotkey
{
    /// <summary>Ids the native registrations use; an app's own hot keys pick their own range.</summary>
    private const int NativeIdBase = 0x5940;

    private static readonly HashSet<int> NativeIds = [];

    /// <summary>The virtual key codes the Win32 polling fallback needs; the native parser knows the rest.</summary>
    private static readonly Dictionary<string, int> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11,
        ["control"] = 0x11,
        ["shift"] = 0x10,
        ["alt"] = 0x12,
        ["win"] = 0x5B,
        ["space"] = 0x20,
        ["enter"] = 0x0D,
        ["return"] = 0x0D,
        ["tab"] = 0x09,
        ["escape"] = 0x1B,
        ["esc"] = 0x1B,
        ["insert"] = 0x2D,
        ["delete"] = 0x2E,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pageup"] = 0x21,
        ["pagedown"] = 0x22,
        ["up"] = 0x26,
        ["down"] = 0x28,
        ["left"] = 0x25,
        ["right"] = 0x27
    };

    private static CancellationTokenSource? _stop;

    /// <summary>
    ///     Registers <paramref name="combinations" />, several of them separated by "|", and calls
    ///     <paramref name="onPressed" /> whenever one of them is pressed. An empty value stops the
    ///     registration, so the same call turns the shortcut off again.
    /// </summary>
    public static void Apply(string? combinations, Action onPressed) =>
        Apply(Split(combinations), onPressed);

    /// <summary>Registers every combination; each one calls <paramref name="onPressed" /> on its own.</summary>
    public static void Apply(IEnumerable<string> combinations, Action onPressed)
    {
        Stop();

        var lines = combinations
            .SelectMany(Split)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (lines.Length == 0)
            return;

        var native = new List<int>(lines.Length);
        var registered = true;

        for (var index = 0; index < lines.Length; index++)
        {
            var id = NativeIdBase + index;

            if (!PhotinoHotkey.Register(id, lines[index], onPressed))
            {
                registered = false;
                break;
            }

            native.Add(id);
        }

        if (registered)
        {
            NativeIds.Clear();
            NativeIds.UnionWith(native);
            return;
        }

        // One refused combination drops the whole set: the app gets the shortcut it asked for or
        // none, rather than a subset that changes with whatever another application happens to hold.
        foreach (var id in native)
            PhotinoHotkey.Unregister(id);

        if (!OperatingSystem.IsWindows())
            return;

        var keys = lines.Select(WindowsKeys).OfType<int[]>().ToArray();
        if (keys.Length == 0)
            return;

        _stop = new();
        StartPolling(keys, _stop.Token, onPressed);
    }

    /// <summary>The "|" separated forms of one stored value, with the empty ones dropped.</summary>
    private static IEnumerable<string> Split(string? value) =>
        (value ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The virtual key codes of one combination, or null when a part is not a key this helper knows.</summary>
    [SupportedOSPlatform("windows")]
    private static int[]? WindowsKeys(string combination)
    {
        var keys = new List<int>();

        foreach (var part in combination.Split('+',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part.Length == 1 && char.IsLetterOrDigit(part[0]))
                keys.Add(char.ToUpperInvariant(part[0]));
            else if (part.StartsWith('f') && int.TryParse(part[1..], out var function) && function is >= 1 and <= 24)
                keys.Add(0x70 + function - 1);
            else if (Keys.TryGetValue(part, out var code))
                keys.Add(code);
            else
                return null;

        return keys.Count == 0 ? null : [.. keys];
    }

    [SupportedOSPlatform("windows")]
    private static void StartPolling(int[][] combinations, CancellationToken token, Action onPressed) =>
        _ = Task.Run(() => Poll(combinations, token, onPressed), token);

    /// <summary>The polling loop; <c>GetAsyncKeyState</c> is a Win32 call, so it is Windows only.</summary>
    [SupportedOSPlatform("windows")]
    private static void Poll(int[][] combinations, CancellationToken token, Action onPressed)
    {
        // Every combination keeps its own state, so holding one does not swallow another.
        var wasDown = new bool[combinations.Length];

        while (!token.IsCancellationRequested)
        {
            try
            {
                for (var index = 0; index < combinations.Length; index++)
                {
                    var down = combinations[index].All(key => (GetAsyncKeyState(key) & 0x8000) != 0);

                    if (down && !wasDown[index])
                    {
                        wasDown[index] = true;
                        onPressed();
                    }
                    else if (!down)
                        wasDown[index] = false;
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Could not poll the global hotkey");
            }

            Thread.Sleep(80);
        }
    }

    /// <summary>Stops every running combination.</summary>
    public static void Stop()
    {
        foreach (var id in NativeIds)
            PhotinoHotkey.Unregister(id);

        NativeIds.Clear();

        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}