using System.Buffers;
using System.Text;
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
    private static readonly Lock HandlerGate = new();
    private static NativeMessageHandler[] _handlers = [];

    /// <summary>
    ///     Raised for every incoming message. Handlers are awaited in subscription order and the first
    ///     non-null response wins.
    /// </summary>
    public static event NativeMessageHandler? MessageReceived
    {
        add
        {
            if (value is null)
                return;

            lock (HandlerGate)
            {
                var next = new NativeMessageHandler[_handlers.Length + 1];
                Array.Copy(_handlers, next, _handlers.Length);
                next[^1] = value;
                Volatile.Write(ref _handlers, next);
            }
        }
        remove
        {
            if (value is null)
                return;

            lock (HandlerGate)
            {
                var index = Array.IndexOf(_handlers, value);
                if (index < 0)
                    return;

                var next = new NativeMessageHandler[_handlers.Length - 1];
                Array.Copy(_handlers, 0, next, 0, index);
                Array.Copy(_handlers, index + 1, next, index, _handlers.Length - index - 1);
                Volatile.Write(ref _handlers, next);
            }
        }
    }

    /// <summary>
    ///     Supplies the app's source-generated <see cref="JsonSerializerContext" />. Call once, before
    ///     the interface can send anything: the bridge never reflects over payload types.
    /// </summary>
    public static void Initialize(JsonSerializerContext context) => NativeJson.Use(context);

    public static Task HandleMessageAsync(PhotinoWindow? window, string rawMessage) =>
        // The web message arrives on the UI thread, so handlers must run on the pool: they use
        // PhotinoWindow.Invoke, which would otherwise wait for a UI thread blocked in this call.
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

        return response is null ? null : SerializeResponseForTransport(response);
    }

    /// <summary>Serializes an unsolicited push for <c>window.SendWebMessage(...)</c>.</summary>
    public static string SerializeEvent(string type, object? data = null) =>
        NativeJson.SerializeEvent(type, data, data is null ? null : NativeJson.TypeInfo(data.GetType()));

    internal static string SerializeEvent(string type, object? data, JsonTypeInfo? typeInfo) =>
        NativeJson.SerializeEvent(type, data, typeInfo);

    /// <summary>Resolves an event payload's metadata without serializing anything yet.</summary>
    internal static bool TryGetTypeInfo(object? data, out JsonTypeInfo? typeInfo)
    {
        if (data is null)
        {
            typeInfo = null;
            return true;
        }

        var result = Try.Run(() => NativeJson.TypeInfo(data.GetType()));
        typeInfo = result.GetOrNull();
        return result.IsSuccess;
    }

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
            request = ParseRequest(rawMessage);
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

    /// <summary>Serializes a reply, turning a payload converter failure into a normal error envelope.</summary>
    private static string SerializeResponseForTransport(NativeResponse response)
    {
        var result = Try.Run(() => NativeJson.SerializeResponse(response));
        if (result.TryGet(out var json))
            return json!;

        var error = result.Exception!;
        Log.Error(error, "Could not serialize reply for {Type}", response.Type);
        return SerializeFailure(response, error.Message);
    }

    private static string SerializeFailure(NativeResponse response, string message)
    {
        var failure = NativeResponse.Failure(response.Id, response.Type, message);
        var result = Try.Run(() => NativeJson.SerializeResponse(failure));
        if (result.TryGet(out var json))
            return json!;

        Log.Error(result.Exception, "Could not serialize failure reply for {Type}", response.Type);
        var fallback = NativeResponse.Failure(response.Id, response.Type, "error.serialization");
        var retry = Try.Run(() => NativeJson.SerializeResponse(fallback));
        if (retry.TryGet(out json))
            return json!;

        Log.Error(retry.Exception, "Could not serialize fallback failure reply");
        return "{\"type\":\"error\",\"ok\":false,\"error\":\"error.serialization\"}";
    }

    /// <summary>
    ///     Reads only the envelope fields the bridge needs and keeps the payload as a slice of the
    ///     UTF-8 buffer, so the body is deserialized once by the handler that knows its type.
    /// </summary>
    private static NativeRequest? ParseRequest(string rawMessage)
    {
        var bytes = Encoding.UTF8.GetBytes(rawMessage);
        var reader = new Utf8JsonReader(bytes, NativeJson.ReaderOptions());
        var names = NativeJson.Names;

        if (!reader.Read())
            throw new JsonException("Empty JSON message.");

        if (reader.TokenType == JsonTokenType.Null)
            return null;

        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected a JSON object.");

        var request = new NativeRequest();
        var ended = false;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                ended = true;
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected a property name.");

            var property = reader.ValueTextEquals(names.RequestType) ? 1 :
                reader.ValueTextEquals(names.RequestId) ? 2 :
                reader.ValueTextEquals(names.RequestPayload) ? 3 : CaseInsensitiveProperty(ref reader, names);

            switch (property)
            {
                case 1:
                    request.Type = ReadString(ref reader);
                    break;
                case 2:
                    request.Id = ReadString(ref reader);
                    break;
                case 3:
                    if (!reader.Read())
                        throw new JsonException("Unexpected end of JSON.");

                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        request.ClearPayload();
                        continue;
                    }

                    var start = reader.TokenStartIndex;
                    SkipValue(ref reader);
                    request.SetRawPayload(bytes, checked((int)start), checked((int)(reader.BytesConsumed - start)));
                    break;
                default:
                    if (!reader.Read())
                        throw new JsonException("Unexpected end of JSON.");

                    SkipValue(ref reader);
                    break;
            }
        }

        if (!ended)
            throw new JsonException("Unexpected end of JSON.");

        if (reader.Read())
            throw new JsonException("Unexpected data after the JSON object.");

        return request;
    }

    private static int CaseInsensitiveProperty(ref Utf8JsonReader reader, NativeJson.EnvelopeNames names)
    {
        if (!NativeJson.PropertyNameCaseInsensitive || reader.GetString() is not { } name)
            return 0;

        return name.Equals(names.RequestType, StringComparison.OrdinalIgnoreCase) ? 1 :
            name.Equals(names.RequestId, StringComparison.OrdinalIgnoreCase) ? 2 :
            name.Equals(names.RequestPayload, StringComparison.OrdinalIgnoreCase) ? 3 : 0;
    }

    private static string? ReadString(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
            throw new JsonException("Unexpected end of JSON.");

        return reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.String => reader.GetString(),
            _ => throw new JsonException("Expected a string.")
        };
    }

    private static void SkipValue(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
            return;

        var depth = 0;
        do
        {
            depth += reader.TokenType switch
            {
                JsonTokenType.StartObject or JsonTokenType.StartArray => 1,
                JsonTokenType.EndObject or JsonTokenType.EndArray => -1,
                _ => 0
            };
        } while (depth > 0 && reader.Read());
    }

    private static async Task<NativeResponse?> RaiseAsync(NativeContext context)
    {
        var handlers = Volatile.Read(ref _handlers);

        for (var i = 0; i < handlers.Length; i++)
            if (await handlers[i](context) is { } response)
                return response;

        return null;
    }

    private static void Send(PhotinoWindow? window, NativeResponse response)
    {
        var json = SerializeResponseForTransport(response);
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
    private static EnvelopeNames _names = EnvelopeNames.Default;

    public sealed record EnvelopeNames(
        string RequestType,
        string RequestId,
        string RequestPayload,
        string ResponseId,
        string ResponseType,
        string ResponseOk,
        string ResponseData,
        string ResponseError,
        string EventType,
        string EventData)
    {
        public static readonly EnvelopeNames Default = new(
            nameof(NativeRequest.Type),
            nameof(NativeRequest.Id),
            nameof(NativeRequest.Payload),
            nameof(NativeResponse.Id),
            nameof(NativeResponse.Type),
            nameof(NativeResponse.Ok),
            nameof(NativeResponse.Data),
            nameof(NativeResponse.Error),
            nameof(NativeEvent.Type),
            nameof(NativeEvent.Data));
    }

    public static EnvelopeNames Names => _names;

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

        var policy = _options.PropertyNamingPolicy;
        string Name(string clrName) => policy?.ConvertName(clrName) ?? clrName;

        _names = new(
            Name(nameof(NativeRequest.Type)),
            Name(nameof(NativeRequest.Id)),
            Name(nameof(NativeRequest.Payload)),
            Name(nameof(NativeResponse.Id)),
            Name(nameof(NativeResponse.Type)),
            Name(nameof(NativeResponse.Ok)),
            Name(nameof(NativeResponse.Data)),
            Name(nameof(NativeResponse.Error)),
            Name(nameof(NativeEvent.Type)),
            Name(nameof(NativeEvent.Data)));
    }

    /// <summary>Converts a registered payload into the <see cref="JsonElement" /> the envelope embeds.</summary>
    public static JsonElement? ToElement(object? value) =>
        value is null ? null : ToElement(value, TypeInfo(value.GetType()));

    public static JsonElement ToElement(object? value, JsonTypeInfo typeInfo) =>
        JsonSerializer.SerializeToElement(value, typeInfo);

    /// <summary>Resolves the type info for a registered type, or throws when it was never registered.</summary>
    public static JsonTypeInfo TypeInfo(Type type) =>
        RequireOptions().GetTypeInfo(type) ?? throw NotRegistered(type);

    /// <summary>Typed overload of <see cref="TypeInfo(Type)" />, for deserializing a payload.</summary>
    public static JsonTypeInfo<T> TypeInfo<T>() =>
        RequireOptions().GetTypeInfo(typeof(T)) as JsonTypeInfo<T> ?? throw NotRegistered(typeof(T));

    public static bool PropertyNameCaseInsensitive => RequireOptions().PropertyNameCaseInsensitive;

    public static JsonReaderOptions ReaderOptions()
    {
        var options = RequireOptions();

        return new JsonReaderOptions
        {
            CommentHandling = options.ReadCommentHandling,
            AllowTrailingCommas = options.AllowTrailingCommas,
            MaxDepth = options.MaxDepth > 0 ? options.MaxDepth : 64
        };
    }

    public static JsonDocumentOptions DocumentOptions()
    {
        var options = RequireOptions();

        return new JsonDocumentOptions
        {
            CommentHandling = options.ReadCommentHandling,
            AllowTrailingCommas = options.AllowTrailingCommas,
            MaxDepth = options.MaxDepth > 0 ? options.MaxDepth : 64
        };
    }

    public static string SerializeResponse(NativeResponse response)
    {
        var options = RequireOptions();
        var names = _names;
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer, WriterOptions(options)))
        {
            var ignore = options.DefaultIgnoreCondition;
            var ignoreNull = ignore is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault;

            writer.WriteStartObject();

            if (!(ignoreNull && response.Id is null))
                WriteNullableString(writer, names.ResponseId, response.Id);

            writer.WriteString(names.ResponseType, response.Type);

            if (!(ignore == JsonIgnoreCondition.WhenWritingDefault && !response.Ok))
                writer.WriteBoolean(names.ResponseOk, response.Ok);

            if (response.HasPayload)
            {
                writer.WritePropertyName(names.ResponseData);
                JsonSerializer.Serialize(writer, response.Payload, response.PayloadType!);
            }
            else if (response.Data is { } data)
            {
                writer.WritePropertyName(names.ResponseData);
                data.WriteTo(writer);
            }
            else if (!ignoreNull)
            {
                writer.WriteNull(names.ResponseData);
            }

            if (!(ignoreNull && response.Error is null))
                WriteNullableString(writer, names.ResponseError, response.Error);

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string SerializeEvent(string type, object? data, JsonTypeInfo? typeInfo)
    {
        var options = RequireOptions();
        var names = _names;
        var ignore = options.DefaultIgnoreCondition;
        var ignoreNull = ignore is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault;
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer, WriterOptions(options)))
        {
            writer.WriteStartObject();
            writer.WriteString(names.EventType, type);

            if (data is not null)
            {
                writer.WritePropertyName(names.EventData);
                JsonSerializer.Serialize(writer, data, typeInfo!);
            }
            else if (!ignoreNull)
            {
                writer.WriteNull(names.EventData);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
            writer.WriteNull(name);
        else
            writer.WriteString(name, value);
    }

    private static JsonWriterOptions WriterOptions(JsonSerializerOptions options) =>
        new()
        {
            Encoder = options.Encoder,
            Indented = options.WriteIndented
        };

    private static JsonSerializerOptions RequireOptions() => _options ?? throw NotInitialized();

    private static InvalidOperationException NotInitialized() =>
        new(
            $"Call {nameof(NativeBridge)}.{nameof(NativeBridge.Initialize)} with the app's " +
            "JsonSerializerContext before exchanging messages.");

    private static InvalidOperationException NotRegistered(Type type) =>
        _context is null
            ? NotInitialized()
            : new InvalidOperationException(
                $"JSON type '{type}' is not registered in {_context.GetType().Name}.");
}
