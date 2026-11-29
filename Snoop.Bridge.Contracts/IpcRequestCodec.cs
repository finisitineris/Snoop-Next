namespace Snoop.Bridge.Contracts;

using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

public static class IpcRequestCodec
{
    public const string ProtocolVersion = "1.0";
    public const string VisualTreeOperation = "get_visual_tree";
    public const int MaxFrameBytes = 16 * 1024;
    public const int MaxTreeDepth = 6;
    public const int MaxTreePageSize = 250;

    public static byte[] Encode(VisualTreeReadRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.AttachmentId == Guid.Empty
            || !BridgeWireValidation.IsToken(request.RequestId, BridgeWireValidation.MaxRequestIdLength, allowDot: true)
            || !IsValidPayload(request))
        {
            throw new ArgumentException("The request does not match the visual-tree IPC contract.", nameof(request));
        }

        return EncodeRequest(request.RequestId, request.AttachmentId, request.DeadlineUtc, VisualTreeOperation, writer =>
        {
            writer.WriteNumber("depth", request.Depth);
            writer.WriteNumber("pageSize", request.PageSize);
            writer.WriteString("root", request.Root);
            writer.WriteString("cursor", request.Cursor);
        });
    }

    // The receiver supplies its current attachment and clock at the point where the request is read.
    public static bool TryDecode(
        byte[]? frame,
        Guid currentAttachmentId,
        DateTimeOffset utcNow,
        out VisualTreeReadRequest? request,
        out string? errorCode)
        => TryDecodeRequest(frame, currentAttachmentId, utcNow, VisualTreeOperation, ReadVisualTreePayload, out request, out errorCode);

    internal static bool IsOperation(byte[]? frame, string expectedOperation)
    {
        if (frame is null || frame.Length == 0 || frame.Length > MaxFrameBytes)
        {
            return false;
        }

        try
        {
            using var document = BridgeJsonDocument.Parse(frame);
            var envelope = document.RootElement;
            return envelope.ValueKind == JsonValueKind.Object
                   && BridgeWireValidation.TryReadString(envelope, "operation", out var operation)
                   && operation == expectedOperation;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static byte[] EncodeRequest(
        string requestId, Guid attachmentId, DateTimeOffset deadline, string operation, Action<Utf8JsonWriter> writePayload)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("protocolVersion", ProtocolVersion);
            writer.WriteString("requestId", requestId);
            writer.WriteString("attachmentId", attachmentId);
            writer.WriteString("operation", operation);
            writer.WriteString("deadlineUtc", deadline.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteStartObject("payload");
            writePayload(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    internal static bool TryDecodeRequest<T>(
        byte[]? frame, Guid currentAttachmentId, DateTimeOffset utcNow, string expectedOperation,
        Func<string, Guid, DateTimeOffset, JsonElement, T?> decodePayload, out T? request, out string? errorCode)
        where T : class
    {
        request = null;
        errorCode = BridgeErrorCodes.InvalidValue;
        if (frame is null || frame.Length == 0 || frame.Length > MaxFrameBytes)
        {
            return false;
        }

        try
        {
            using var document = BridgeJsonDocument.Parse(frame);
            var envelope = document.RootElement;
            if (envelope.ValueKind != JsonValueKind.Object
                || !BridgeWireValidation.TryReadString(envelope, "protocolVersion", out var version)
                || !BridgeWireValidation.TryReadString(envelope, "operation", out var operation))
            {
                return false;
            }

            if (version != ProtocolVersion || operation != expectedOperation)
            {
                errorCode = BridgeErrorCodes.NotSupported;
                return false;
            }

            if (BridgeJsonDocument.GetPropertyCount(envelope) != 6
                || !BridgeWireValidation.TryReadString(envelope, "requestId", out var requestId)
                || !BridgeWireValidation.IsToken(requestId, BridgeWireValidation.MaxRequestIdLength, allowDot: true)
                || !BridgeWireValidation.TryReadString(envelope, "attachmentId", out var attachmentText)
                || !BridgeWireValidation.TryReadNonemptyGuid(attachmentText, out var attachmentId)
                || !BridgeWireValidation.TryReadString(envelope, "deadlineUtc", out var deadlineText)
                || !BridgeWireValidation.TryReadUtc(deadlineText, out var deadline)
                || !envelope.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var candidate = decodePayload(requestId, attachmentId, deadline, payload);
            if (candidate is null)
            {
                return false;
            }

            if (currentAttachmentId == Guid.Empty)
            {
                errorCode = BridgeErrorCodes.TargetNotAttached;
                return false;
            }

            if (attachmentId != currentAttachmentId)
            {
                errorCode = BridgeErrorCodes.StaleHandle;
                return false;
            }

            if (deadline <= utcNow)
            {
                errorCode = BridgeErrorCodes.Timeout;
                return false;
            }

            request = candidate;
            errorCode = null;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // JSON string decoding can fail after the document has already been parsed.
            return false;
        }
    }

    private static VisualTreeReadRequest? ReadVisualTreePayload(string requestId, Guid attachmentId, DateTimeOffset deadline, JsonElement payload)
    {
        var hasRoot = payload.TryGetProperty("root", out var rootElement);
        var hasCursor = payload.TryGetProperty("cursor", out var cursorElement);
        if (BridgeJsonDocument.GetPropertyCount(payload) != 2 + (hasRoot ? 1 : 0) + (hasCursor ? 1 : 0)
            || !TryReadInteger(payload, "depth", out var depth)
            || !TryReadInteger(payload, "pageSize", out var pageSize)
            || !TryReadOptionalString(rootElement, out var root)
            || !TryReadOptionalString(cursorElement, out var cursor))
        {
            return null;
        }

        var request = new VisualTreeReadRequest(requestId, attachmentId, deadline, depth, pageSize, root, cursor);
        return IsValidPayload(request) ? request : null;
    }

    private static bool TryReadInteger(JsonElement parent, string name, out int value)
    {
        value = default;
        return parent.TryGetProperty(name, out var element)
               && element.ValueKind == JsonValueKind.Number
               && element.TryGetInt32(out value);
    }

    internal static bool TryReadOptionalString(JsonElement element, out string? value)
    {
        value = null;
        if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();
        return true;
    }

    private static bool IsValidPayload(VisualTreeReadRequest request)
        => request.Depth is >= 0 and <= MaxTreeDepth
           && request.PageSize is >= 1 and <= MaxTreePageSize
           && (request.Root is null || BridgeWireValidation.IsToken(request.Root, BridgeWireValidation.MaxHandleLength))
           && (request.Cursor is null || BridgeWireValidation.IsToken(request.Cursor, 256));
}
