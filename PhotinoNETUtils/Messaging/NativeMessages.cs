using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using JetBrains.Annotations;
using Photino.NET;

namespace PhotinoNetUtils.Messaging;

/// <summary>
///     A message sent from the React front-end through <c>window.external.sendMessage(...)</c>.
/// </summary>
[PublicAPI]
public sealed class NativeRequest
{
    private JsonElement? _payload;
    private byte[]? _rawPayload;
    private int _payloadOffset;
    private int _payloadLength;
    private bool _hasPayload;

    /// <summary>Logical message name, e.g. <c>fs.list</c>.</summary>
    public string? Type { get; set; }

    /// <summary>Optional correlation id; when present the handler replies with the same id.</summary>
    public string? Id { get; set; }

    /// <summary>
    ///     Optional message body. The JSON is only parsed into an element when this is read; typed
    ///     handlers use <see cref="NativeContext.Payload{T}" /> and never allocate the element.
    /// </summary>
    public JsonElement? Payload
    {
        get => _hasPayload ? _payload ??= ParsePayload() : null;
        set
        {
            _payload = value;
            _rawPayload = null;
            _hasPayload = value.HasValue;
        }
    }

    internal bool HasPayload => _hasPayload;

    internal void SetRawPayload(byte[] raw, int offset, int length)
    {
        _rawPayload = raw;
        _payloadOffset = offset;
        _payloadLength = length;
        _payload = null;
        _hasPayload = true;
    }

    internal void ClearPayload()
    {
        _payload = null;
        _rawPayload = null;
        _payloadOffset = 0;
        _payloadLength = 0;
        _hasPayload = false;
    }

    internal T? DeserializePayload<T>(JsonTypeInfo<T> typeInfo) =>
        _payload is { } payload
            ? payload.Deserialize(typeInfo)
            : _rawPayload is not null
                ? JsonSerializer.Deserialize(_rawPayload.AsSpan(_payloadOffset, _payloadLength), typeInfo)
                : default;

    private JsonElement? ParsePayload()
    {
        if (_rawPayload is null)
            return null;

        using var document = JsonDocument.Parse(
            _rawPayload.AsMemory(_payloadOffset, _payloadLength), NativeJson.DocumentOptions());
        return document.RootElement.Clone();
    }
}

/// <summary>
///     A reply sent back to the front-end through <c>window.external.receiveMessage(...)</c>.
/// </summary>
[PublicAPI]
public sealed class NativeResponse
{
    private JsonElement? _data;
    private object? _payload;
    private JsonTypeInfo? _payloadType;
    private bool _hasPayload;

    public string? Id { get; init; }
    public string Type { get; init; } = string.Empty;
    public bool Ok { get; init; }

    /// <summary>
    ///     The body as an element. A response built through <see cref="Success" /> keeps the payload
    ///     object and only serializes it once, when the envelope is written or this is read.
    /// </summary>
    public JsonElement? Data
    {
        get => _hasPayload ? _data ??= NativeJson.ToElement(_payload, _payloadType!) : _data;
        init => _data = value;
    }

    public string? Error { get; init; }

    internal object? Payload => _payload;
    internal JsonTypeInfo? PayloadType => _payloadType;
    internal bool HasPayload => _hasPayload;

    public static NativeResponse Success(string? id, string type, object? data = null)
    {
        var response = new NativeResponse
        {
            Id = id,
            Type = type,
            Ok = true
        };

        if (data is null)
            return response;

        response._payloadType = NativeJson.TypeInfo(data.GetType());
        response._payload = data;
        response._hasPayload = true;
        return response;
    }

    public static NativeResponse Failure(string? id, string type, string error) =>
        new()
        {
            Id = id,
            Type = type,
            Ok = false,
            Error = error
        };
}

/// <summary>
///     An unsolicited push from C# to the front-end (no request id, no reply expected).
/// </summary>
[PublicAPI]
public sealed class NativeEvent
{
    public string Type { get; init; } = string.Empty;
    public JsonElement? Data { get; init; }
}

/// <summary>Everything a handler needs to answer one incoming message.</summary>
[PublicAPI]
public sealed record NativeContext(PhotinoWindow? Window, NativeRequest Request)
{
    public string? Id => Request.Id;

    /// <summary>True when the sender supplied an id and therefore expects a reply.</summary>
    public bool WantsReply => Request.Id is { Length: > 0 };

    public T? Payload<T>() =>
        Request.HasPayload ? Request.DeserializePayload(NativeJson.TypeInfo<T>()) : default;

    public NativeResponse Reply(string type, object? data = null) => NativeResponse.Success(Id, type, data);

    public NativeResponse Fail(string type, string error) => NativeResponse.Failure(Id, type, error);
}

/// <summary>
///     Handles a subset of message types. Returns a response, or <c>null</c> to decline the message
///     (either it belongs to another handler, or it needs no reply).
/// </summary>
[PublicAPI]
public delegate Task<NativeResponse?> NativeMessageHandler(NativeContext context);
