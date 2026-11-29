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

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 8,
    };

    private static readonly string[] DeadlineFormats =
    {
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
    };

    public static byte[] Encode(VisualTreeReadRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (!IsValid(request))
        {
            throw new ArgumentException("The request does not match the visual-tree IPC contract.", nameof(request));
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("protocolVersion", ProtocolVersion);
            writer.WriteString("requestId", request.RequestId);
            writer.WriteString("attachmentId", request.AttachmentId);
            writer.WriteString("operation", VisualTreeOperation);
            writer.WriteString("deadlineUtc", request.DeadlineUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteStartObject("payload");
            writer.WriteNumber("depth", request.Depth);
            writer.WriteNumber("pageSize", request.PageSize);
            writer.WriteString("root", request.Root);
            writer.WriteString("cursor", request.Cursor);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    // The receiver supplies its current attachment and clock at the point where the request is read.
    public static bool TryDecode(
        byte[]? frame,
        Guid currentAttachmentId,
        DateTimeOffset utcNow,
        out VisualTreeReadRequest? request,
        out string? errorCode)
    {
        request = null;
        errorCode = BridgeErrorCodes.InvalidValue;
        if (frame is null || frame.Length == 0 || frame.Length > MaxFrameBytes)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(frame, DocumentOptions);
            var envelope = document.RootElement;
            if (envelope.ValueKind != JsonValueKind.Object
                || !TryReadString(envelope, "protocolVersion", out var version)
                || !TryReadString(envelope, "operation", out var operation))
            {
                return false;
            }

            if (version != ProtocolVersion || operation != VisualTreeOperation)
            {
                errorCode = BridgeErrorCodes.NotSupported;
                return false;
            }

            var candidate = ReadVisualTreeRequest(envelope);
            if (candidate is null)
            {
                return false;
            }

            if (currentAttachmentId == Guid.Empty)
            {
                errorCode = BridgeErrorCodes.TargetNotAttached;
                return false;
            }

            if (candidate.AttachmentId != currentAttachmentId)
            {
                errorCode = BridgeErrorCodes.StaleHandle;
                return false;
            }

            if (candidate.DeadlineUtc <= utcNow)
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

    private static VisualTreeReadRequest? ReadVisualTreeRequest(JsonElement envelope)
    {
        if (envelope.GetPropertyCount() != 6
            || !TryReadString(envelope, "requestId", out var requestId)
            || !TryReadString(envelope, "attachmentId", out var attachmentIdText)
            || attachmentIdText.Length != 36
            || !Guid.TryParseExact(attachmentIdText, "D", out var attachmentId)
            || !string.Equals(attachmentIdText, attachmentId.ToString("D"), StringComparison.OrdinalIgnoreCase)
            || !TryReadString(envelope, "deadlineUtc", out var deadlineText)
            || !TryParseUtcDeadline(deadlineText, out var deadline)
            || !envelope.TryGetProperty("payload", out var payload)
            || payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var hasRoot = payload.TryGetProperty("root", out var rootElement);
        var hasCursor = payload.TryGetProperty("cursor", out var cursorElement);
        if (payload.GetPropertyCount() != 2 + (hasRoot ? 1 : 0) + (hasCursor ? 1 : 0)
            || !TryReadInteger(payload, "depth", out var depth)
            || !TryReadInteger(payload, "pageSize", out var pageSize)
            || !TryReadOptionalString(rootElement, out var root)
            || !TryReadOptionalString(cursorElement, out var cursor))
        {
            return null;
        }

        var request = new VisualTreeReadRequest(requestId, attachmentId, deadline, depth, pageSize, root, cursor);
        return IsValid(request) ? request : null;
    }

    private static bool TryReadString(JsonElement parent, string name, out string value)
    {
        value = string.Empty;
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString()!;
        return true;
    }

    private static bool TryReadInteger(JsonElement parent, string name, out int value)
    {
        value = default;
        return parent.TryGetProperty(name, out var element)
               && element.ValueKind == JsonValueKind.Number
               && element.TryGetInt32(out value);
    }

    private static bool TryReadOptionalString(JsonElement element, out string? value)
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

    private static bool TryParseUtcDeadline(string value, out DateTimeOffset deadline)
    {
        deadline = default;
        return value.Length is (20 or >= 22 and <= 28)
               && DateTimeOffset.TryParseExact(
                   value, DeadlineFormats, CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out deadline);
    }

    private static bool IsValid(VisualTreeReadRequest request)
        => request.AttachmentId != Guid.Empty
           && request.Depth is >= 0 and <= MaxTreeDepth
           && request.PageSize is >= 1 and <= MaxTreePageSize
           && IsToken(request.RequestId, 128, allowDot: true)
           && (request.Root is null || IsToken(request.Root, 128))
           && (request.Cursor is null || IsToken(request.Cursor, 256));

    private static bool IsToken(string value, int maximumLength, bool allowDot = false)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maximumLength)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')
                && !(allowDot && character == '.'))
            {
                return false;
            }
        }

        return true;
    }
}
