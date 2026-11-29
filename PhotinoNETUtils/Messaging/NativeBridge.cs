using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using JetBrains.Annotations;
using Photino.NET;
using PhotinoNetUtils.Extensions;
using PhotinoNetUtils.Utils;
using Serilog;

namespace PhotinoNetUtils.Messaging;

/// <summary>
///     The transport for JSON messages exchanged with the React front-end: it parses an incoming
///     envelope, raises <see cref="MessageReceived" /> and posts the first reply back. The handlers
///     live with the services that own each message type.
/// </summary>
/// <remarks>
///     Every message is handled on a thread-pool thread, so a slow handler can never freeze the
///     window. The reply is posted with <see cref="PhotinoWindow.Invoke" />, the only part that has
///     to run on the UI thread.
/// </remarks>
[PublicAPI]
public static class NativeBridge
{
    /// <summary>
    ///     Raised for every incoming message. Handlers are awaited in subscription order and the first
    ///     non-null response wins.
    /// </summary>
    public static event NativeMessageHandler? MessageReceived;

    /// <summary>
    ///     Supplies the app's source-generated <see cref="JsonSerializerContext" />. Call once, before
    ///     the interface can send anything: the bridge never reflects over payload types.
    /// </summary>
    public static void Initialize(JsonSerializerContext context) => NativeJson.Use(context);

    public static Task HandleMessageAsync(PhotinoWindow? window, string rawMessage) =>
        Task.Run(async () =>
        {
            var response = await ProcessAsync(window, rawMessage);

            if (response is not null)
                Send(window, response);
        });

    /// <summary>
    ///     Handles one request and returns the envelope to answer with instead of sending it through
    ///     the window. The scheme transport answers the request that asked, so its reply is the body.
    /// </summary>
    public static async Task<string?> HandleAndReplyAsync(PhotinoWindow? window, string rawMessage)
    {
        // Handlers run on the calling thread until their first await. That matters: the window
        // commands (minimize, drag, close) go through PhotinoWindow.Invoke, which would wait for a UI
        // thread that is itself blocked waiting for this reply.
        var response = await ProcessAsync(window, rawMessage);

        return response is null ? null : NativeJson.Serialize(response);
    }

    /// <summary>Serializes an unsolicited push for <c>window.SendWebMessage(...)</c>.</summary>
    public static string SerializeEvent(string type, object? data = null) =>
        JsonSerializer.Serialize(
            new()
            {
                Type = type,
                Data = NativeJson.ToElement(data)
            },
            NativeJson.TypeInfo<NativeEvent>());

    /// <summary>
    ///     Starts sending this service the messages its <c>[NativeMessage]</c> methods own and
    ///     returns a token that removes it again. Services that live for the whole app can ignore
    ///     the token; the ones with a lifetime keep it and dispose it.
    /// </summary>
    public static IDisposable Subscribe(INativeMessageHandler handler)
    {
        NativeMessageHandler callback = handler.HandleAsync;
        MessageReceived += callback;
        return new Subscription(() => MessageReceived -= callback);
    }

    /// <summary>Parses one message, raises the handlers, and builds the answer it deserves.</summary>
    private static async Task<NativeResponse?> ProcessAsync(PhotinoWindow? window, string rawMessage)
    {
        NativeRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(rawMessage, NativeJson.TypeInfo<NativeRequest>());
        }
        catch (JsonException ex)
        {
            Log.Warning(ex, "Invalid JSON received");
            return NativeResponse.Failure(null, "error", "error.invalidJson");
        }

        if (request?.Type is null or "")
            return null;

        // Bodies can carry credentials (a sign-in password, a session cookie), so only the type and the
        // size are logged; that is enough to follow a conversation.
        Log.Debug("<< {Type} ({Length} bytes)", request.Type, rawMessage.Length);

        var context = new NativeContext(window, request);
        NativeResponse? response = null;

        (await Try.Run(async () => response = await RaiseAsync(context))).OnFailure(ex =>
        {
            Log.Error(ex, "Handler for {Type} failed", request.Type);

            if (context.WantsReply)
                response = context.Fail($"{request.Type}.result", ex.Message);
        });

        if (response is not null)
            return response;

        return context.WantsReply ? context.Fail($"{request.Type}.result", "error.unsupported") : null;
    }

    private static async Task<NativeResponse?> RaiseAsync(NativeContext context)
    {
        if (MessageReceived is not { } handlers)
            return null;

        foreach (var handler in handlers.GetInvocationList().Cast<NativeMessageHandler>())
            if (await handler(context) is { } response)
                return response;

        return null;
    }

    private static void Send(PhotinoWindow? window, NativeResponse response)
    {
        var json = NativeJson.Serialize(response);
        Log.Debug(">> {Type} ({Length} bytes)", response.Type, json.Length);

        if (window is null)
            return;

        Try.Run(() => window.Invoke(() => window.SendWebMessage(json)))
            .OnFailure(ex => Log.Warning(ex, "Could not send the reply"));
    }

    /// <summary>Removes the handler again, and does nothing when it is already gone.</summary>
    private sealed class Subscription(Action remove) : IDisposable
    {
        private Action? _remove = remove;

        public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
    }
}

/// <summary>
///     The app's serializer context, plus the conversions the envelope types need. Kept internal: a
///     host only ever passes its context to <see cref="NativeBridge.Initialize" />.
/// </summary>
internal static class NativeJson
{
    private static JsonSerializerContext? _context;
    private static JsonSerializerOptions? _options;

    /// <summary>
    ///     Keeps the app's naming policy, converters and ignore rules, but stops the default encoder
    ///     from escaping every non-ASCII character. The payload only ever reaches the web view as a
    ///     JSON string that is parsed with <c>JSON.parse</c>, so relaxed escaping is safe, and it
    ///     keeps the native log readable instead of a wall of <c>\uXXXX</c>.
    /// </summary>
    public static void Use(JsonSerializerContext context)
    {
        _context = context;
        _options = new JsonSerializerOptions(context.Options)
        {
            TypeInfoResolver = context,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
    }

    /// <summary>Converts a registered payload into the <see cref="JsonElement" /> the envelope embeds.</summary>
    public static JsonElement? ToElement(object? value) =>
        value is null ? null : JsonSerializer.SerializeToElement(value, TypeInfo(value.GetType()));

    /// <summary>Resolves the type info for a registered type, or throws when it was never registered.</summary>
    public static JsonTypeInfo TypeInfo(Type type) =>
        _options?.GetTypeInfo(type) ?? throw NotRegistered(type);

    /// <summary>Typed overload of <see cref="TypeInfo(Type)" />, for deserializing a payload.</summary>
    public static JsonTypeInfo<T> TypeInfo<T>() =>
        _options?.GetTypeInfo(typeof(T)) as JsonTypeInfo<T> ?? throw NotRegistered(typeof(T));

    public static string Serialize(NativeResponse response) =>
        JsonSerializer.Serialize(response, TypeInfo<NativeResponse>());

    private static InvalidOperationException NotRegistered(Type type) =>
        _context is null
            ? new(
                $"Call {nameof(NativeBridge)}.{nameof(NativeBridge.Initialize)} with the app's " +
                "JsonSerializerContext before exchanging messages.")
            : new InvalidOperationException(
                $"JSON type '{type}' is not registered in {_context.GetType().Name}.");
}