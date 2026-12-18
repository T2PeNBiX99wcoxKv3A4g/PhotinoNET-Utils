using System.Text.Json.Serialization.Metadata;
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
///         each type is kept: a stale instance list is useless once a newer one exists. Waiting
///         events keep their payload, not their JSON, so nothing is serialized until the page can
///         receive it.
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
    private const string FailedToPush = "Failed to push events to the interface";

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, PendingEvent> Pending = new(StringComparer.Ordinal);
    private static readonly Queue<Message> Outbox = new();
    private static readonly Task<NativeResponse?> NoResponse = Task.FromResult<NativeResponse?>(null);

    private static PhotinoWindow? _window;
    private static bool _ready;
    private static bool _flushScheduled;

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
            _flushScheduled = false;
            Outbox.Clear();
        }
    }

    /// <summary>Stops delivering and drops anything still waiting.</summary>
    public static void Detach()
    {
        lock (Gate)
        {
            _window = null;
            _ready = false;
            _flushScheduled = false;
            Pending.Clear();
            Outbox.Clear();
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
    ///     any thread, including before the window exists. Serialization is deferred while the page
    ///     is not ready, and ready events are queued onto the UI thread in order.
    /// </summary>
    public static void Notify(string type, object? data = null)
    {
        if (!NativeBridge.TryGetTypeInfo(data, out var typeInfo))
            return;

        lock (Gate)
        {
            if (!_ready || _window is null)
            {
                Pending[type] = new PendingEvent(type, data, typeInfo);
                return;
            }
        }

        var json = TrySerializeEvent(type, data, typeInfo);
        if (json is null)
            return;

        PhotinoWindow? target;
        bool flush;

        lock (Gate)
        {
            if (!_ready || _window is null)
            {
                Pending[type] = new PendingEvent(type, data, typeInfo);
                return;
            }

            EnqueueCore(new Message(type, json), out target, out flush);
        }

        if (flush)
            Schedule(target);
    }

    private static string? TrySerializeEvent(string type, object? data, JsonTypeInfo? typeInfo)
    {
        var result = Try.Run(() => NativeBridge.SerializeEvent(type, data, typeInfo));

        if (result.TryGet(out var json))
            return json;

        Log.Warning(result.Exception, "Could not serialize event {Type}", type);
        return null;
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
            _ => NoResponse
        };
    }

    private static NativeResponse? MarkReady(PhotinoWindow? sender)
    {
        PhotinoWindow? window = null;

        lock (Gate)
        {
            // A picker window reports ready too; only the attached window's report means the events
            // that were queued for it can be delivered.
            if (sender is not null && _window is not null && !ReferenceEquals(sender, _window))
                return null;

            // Serialize and queue the backlog before ready becomes visible, so a concurrent Notify
            // can never overtake an older pending event.
            if (Pending.Count > 0)
            {
                var pending = Pending.Values.ToArray();
                Pending.Clear();
                var messages = new List<Message>(pending.Length);

                foreach (var item in pending)
                    if (TrySerializeEvent(item.Type, item.Data, item.TypeInfo) is { } json)
                        messages.Add(new(item.Type, json));

                if (messages.Count > 0 && _window is not null)
                {
                    foreach (var message in messages)
                        Outbox.Enqueue(message);

                    if (!_flushScheduled)
                    {
                        _flushScheduled = true;
                        window = _window;
                    }
                }
            }

            _ready = true;
        }

        if (window is not null)
            Schedule(window);

        Ready?.Invoke();
        return null;
    }

    private static void EnqueueCore(Message message, out PhotinoWindow? window, out bool flush)
    {
        Outbox.Enqueue(message);
        flush = !_flushScheduled;
        if (flush)
            _flushScheduled = true;

        window = _window;
    }

    private static void Schedule(PhotinoWindow? window)
    {
        if (window is null)
        {
            lock (Gate)
            {
                _flushScheduled = false;
                Outbox.Clear();
            }
            return;
        }

        Try.Run(() => window.Invoke(() => Flush(window))).OnFailure(ex =>
        {
            int dropped;

            lock (Gate)
            {
                _flushScheduled = false;
                dropped = Outbox.Count;
                Outbox.Clear();
            }

            Log.Warning(ex, FailedToPush + "; dropped {Count} queued event(s)", dropped);
        });
    }

    private static void Flush(PhotinoWindow window)
    {
        while (true)
        {
            Message[] batch;

            lock (Gate)
            {
                if (Outbox.Count == 0)
                {
                    _flushScheduled = false;
                    return;
                }

                // The window was replaced or detached while this flush was queued; the new state
                // clears or delivers its own queue.
                if (!ReferenceEquals(_window, window))
                    return;

                batch = [.. Outbox];
                Outbox.Clear();
            }

            foreach (var message in batch)
                Try.Run(() => window.SendWebMessage(message.Json))
                    .OnFailure(ex => Log.Warning(ex, FailedToPush + " ({Type})", message.Type));
        }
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
        return NoResponse;
    }

    private readonly record struct PendingEvent(string Type, object? Data, JsonTypeInfo? TypeInfo);

    private readonly record struct Message(string Type, string Json);
}
