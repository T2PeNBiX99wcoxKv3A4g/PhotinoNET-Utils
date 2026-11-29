using JetBrains.Annotations;
using Photino.NET;
using PhotinoNetUtils.Extensions;
using PhotinoNetUtils.Messaging;
using PhotinoNetUtils.Utils;
using Serilog;

namespace PhotinoNetUtils.Hosting;

/// <summary>
///     Pushes unsolicited events to the interface and answers the standard window commands the
///     front-end bridge sends.
/// </summary>
/// <remarks>
///     <para>
///         Photino aborts if it is asked to send a message while the web view is still loading, so an
///         event raised before the page reports <c>app.ready</c> waits here. Only the newest event of
///         each type is kept: a stale instance list is useless once a newer one exists.
///     </para>
///     <para>
///         <see cref="Attach" /> must be called once the native window exists and before the page is
///         loaded. The window commands are the ones the shared bridge sends from
///         <c>useWindowControls</c>, <c>useWindowDrag</c> and <c>ResizeHandles</c>; the app only needs
///         to keep its own close-to-tray policy.
///     </para>
/// </remarks>
[PublicAPI]
public static class WebViewEvents
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, string> Pending = new(StringComparer.Ordinal);

    private static PhotinoWindow? _window;
    private static bool _ready;

    static WebViewEvents() => NativeBridge.MessageReceived += HandleMessageAsync;

    /// <summary>Raised every time the page reports <c>app.ready</c>.</summary>
    public static event Action? Ready;

    /// <summary>Starts delivering through <paramref name="window" />; early events stay queued.</summary>
    public static void Attach(PhotinoWindow window)
    {
        lock (Gate)
        {
            _window = window;
            _ready = false;
        }
    }

    /// <summary>Stops delivering and drops anything still waiting.</summary>
    public static void Detach()
    {
        lock (Gate)
        {
            _window = null;
            _ready = false;
            Pending.Clear();
        }
    }

    /// <summary>
    ///     Stops delivering until the page reports ready again. The queued events are kept, so a
    ///     suspended page can catch up when it comes back.
    /// </summary>
    public static void Hold()
    {
        lock (Gate)
            _ready = false;
    }

    /// <summary>
    ///     Pushes an event, or holds the newest one of its type until the page reports ready. Safe from
    ///     any thread, including before the window exists.
    /// </summary>
    public static void Notify(string type, object? data = null)
    {
        var message = Try.Run(() => NativeBridge.SerializeEvent(type, data)).GetOrNull();
        if (message is null)
            return;

        lock (Gate)
            if (!_ready || _window is null)
            {
                Pending[type] = message;
                return;
            }

        Send(message, type);
    }

    private static Task<NativeResponse?> HandleMessageAsync(NativeContext context)
    {
        // A second window shares this singleton, so its commands belong to it, not to the window
        // the event stream is attached to.
        var window = context.Window ?? _window;

        return context.Request.Type switch
        {
            "app.ready" => Task.FromResult(MarkReady(context.Window)),
            "window.minimize" => Run(() =>
            {
                if (window is { } target)
                    target.Invoke(() => target.SetMinimized(true));
            }),
            "window.toggleMaximize" => Run(() =>
            {
                if (window is { } target)
                    target.Invoke(() => ToggleMaximize(target));
            }),
            "window.close" => Run(() =>
            {
                if (window is { } target)
                    target.Invoke(() => target.Close());
            }),
            "window.drag" => Run(() =>
            {
                if (window is { } target)
                    target.Invoke(() => BeginDrag(target));
            }),
            "window.resize" => Run(() =>
            {
                if (window is { } target)
                    target.Invoke(() => BeginResize(target, context));
            }),
            _ => Task.FromResult<NativeResponse?>(null)
        };
    }

    private static NativeResponse? MarkReady(PhotinoWindow? sender)
    {
        // A picker window reports ready too; only the attached window's report means the events
        // that were queued for it can be delivered.
        if (sender is not null && _window is not null && !ReferenceEquals(sender, _window))
            return null;

        KeyValuePair<string, string>[] pending;

        lock (Gate)
        {
            _ready = true;
            pending = [.. Pending];
            Pending.Clear();
        }

        foreach (var (type, message) in pending)
            Send(message, type);

        Ready?.Invoke();
        return null;
    }

    private static void ToggleMaximize(PhotinoWindow window)
    {
        var maximized = !window.Maximized;
        window.SetMaximized(maximized);

        // The state event belongs to the window that asked, and only the attached one has a queue
        // that keeps it until its page is ready.
        if (ReferenceEquals(window, _window))
            Notify("window.state", new WindowStatePayload(maximized));
    }

    private static void BeginDrag(PhotinoWindow window) => window.StartDragging();

    private static void BeginResize(PhotinoWindow window, NativeContext context)
    {
        if (context.Payload<WindowResizeRequest>()?.Direction is { Length: > 0 } direction)
            window.StartResizing(direction);
    }

    private static Task<NativeResponse?> Run(Action action)
    {
        Try.Run(action).OnFailure(ex => Log.Warning(ex, "Window command failed"));
        return Task.FromResult<NativeResponse?>(null);
    }

    private static void Send(string message, string type)
    {
        if (_window is not { } window)
            return;

        Try.Run(() => window.Invoke(() => window.SendWebMessage(message)))
            .OnFailure(ex => Log.Warning(ex, "Failed to push {Type} to the interface", type));
    }
}