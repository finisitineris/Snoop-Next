namespace Snoop.Bridge.Contracts;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

public static class VisualTreeResponseCodec
{
    public const int MaxFrameBytes = 2 * 1024 * 1024;

    private const string SchemaVersion = "1.0";
    private const int MaxRequestIdLength = 128;
    private const int MaxHandleLength = 128;
    private const int MaxCursorLength = 256;
    private const int MaxMetadataLength = 256;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 8,
    };

    private static readonly string[] CaptureTimeFormats =
    {
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
    };

    public static byte[] Encode(VisualTreeReadResult response)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }

        var page = response.Page;
        var validBody = page is null
            ? IsKnownErrorCode(response.ErrorCode)
            : response.RequestId is not null && response.AttachmentId != Guid.Empty && IsValidPage(page);
        if (!validBody || (response.RequestId is not null && !IsToken(response.RequestId, MaxRequestIdLength, allowDot: true)))
        {
            throw new ArgumentException("The response does not match the visual-tree IPC contract.", nameof(response));
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("schemaVersion", SchemaVersion);
            writer.WriteString("requestId", response.RequestId);
            if (response.AttachmentId == Guid.Empty)
            {
                writer.WriteNull("attachmentId");
            }
            else
            {
                writer.WriteString("attachmentId", response.AttachmentId);
            }

            writer.WriteBoolean("ok", page is not null);
            if (page is not null)
            {
                WritePage(writer, page);
                writer.WriteNull("error");
            }
            else
            {
                writer.WriteNull("data");
                writer.WriteStartObject("error");
                writer.WriteString("code", response.ErrorCode);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (buffer.Length > MaxFrameBytes)
        {
            throw new ArgumentException("The encoded response exceeds the IPC frame limit.", nameof(response));
        }

        return buffer.ToArray();
    }

    public static bool TryDecode(byte[]? frame, out VisualTreeReadResult? response)
    {
        response = null;
        if (frame is null || frame.Length == 0 || frame.Length > MaxFrameBytes)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(frame, DocumentOptions);
            response = ReadResponse(document.RootElement);
            return response is not null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            // JSON values are decoded lazily, including UTF-8 and escaped strings.
            return false;
        }
    }

    private static void WritePage(Utf8JsonWriter writer, VisualTreePage page)
    {
        writer.WriteStartObject("data");
        writer.WriteStartArray("items");
        foreach (var item in page.Items)
        {
            writer.WriteStartObject();
            writer.WriteString("handle", item.Handle);
            writer.WriteString("parentHandle", item.ParentHandle);
            writer.WriteString("type", item.Type);
            writer.WriteString("name", item.Name);
            writer.WriteNumber("childCount", item.ChildCount);
            writer.WriteBoolean("hasMoreChildren", item.HasMoreChildren);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteString("nextCursor", page.NextCursor);
        writer.WriteString("capturedUtc", page.CapturedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteBoolean("partial", page.Partial);
        writer.WriteEndObject();
    }

    private static VisualTreeReadResult? ReadResponse(JsonElement envelope)
    {
        if (!IsObjectWithPropertyCount(envelope, 6)
            || envelope.GetProperty("schemaVersion").GetString() != SchemaVersion
            || !TryReadAttachmentId(envelope.GetProperty("attachmentId"), out var attachmentId))
        {
            return null;
        }

        var requestId = envelope.GetProperty("requestId").GetString();
        if (requestId is not null && !IsToken(requestId, MaxRequestIdLength, allowDot: true))
        {
            return null;
        }

        var data = envelope.GetProperty("data");
        var error = envelope.GetProperty("error");
        if (envelope.GetProperty("ok").GetBoolean())
        {
            if (requestId is null || attachmentId == Guid.Empty || error.ValueKind != JsonValueKind.Null)
            {
                return null;
            }

            var page = ReadPage(data);
            return page is null ? null : VisualTreeReadResult.Success(requestId, attachmentId, page);
        }

        if (data.ValueKind != JsonValueKind.Null || !IsObjectWithPropertyCount(error, 1))
        {
            return null;
        }

        var errorCode = error.GetProperty("code").GetString();
        return errorCode is not null && IsKnownErrorCode(errorCode)
            ? VisualTreeReadResult.Failure(requestId, attachmentId, errorCode)
            : null;
    }

    private static VisualTreePage? ReadPage(JsonElement data)
    {
        if (!IsObjectWithPropertyCount(data, 4)
            || !TryReadCaptureTime(data.GetProperty("capturedUtc").GetString(), out var capturedUtc))
        {
            return null;
        }

        var cursor = data.GetProperty("nextCursor").GetString();
        var partial = data.GetProperty("partial").GetBoolean();
        var items = data.GetProperty("items");
        if ((cursor is not null && !IsToken(cursor, MaxCursorLength))
            || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > IpcRequestCodec.MaxTreePageSize)
        {
            return null;
        }

        var nodes = new List<VisualTreeNode>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            if (!IsObjectWithPropertyCount(item, 6)
                || item.GetProperty("handle").GetString() is not { } handle
                || item.GetProperty("type").GetString() is not { } type)
            {
                return null;
            }

            var node = new VisualTreeNode(handle, item.GetProperty("parentHandle").GetString(), type,
                item.GetProperty("name").GetString(), item.GetProperty("childCount").GetInt32(),
                item.GetProperty("hasMoreChildren").GetBoolean());
            if (!IsValidNode(node))
            {
                return null;
            }

            nodes.Add(node);
        }

        return new VisualTreePage(nodes, cursor, capturedUtc, partial);
    }

    private static bool TryReadAttachmentId(JsonElement value, out Guid attachmentId)
    {
        attachmentId = Guid.Empty;
        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        var text = value.GetString();
        return text is { Length: 36 }
               && Guid.TryParseExact(text, "D", out attachmentId)
               && attachmentId != Guid.Empty
               && string.Equals(text, attachmentId.ToString("D"), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadCaptureTime(string? value, out DateTimeOffset capturedUtc)
    {
        capturedUtc = default;
        return value is { Length: 20 or >= 22 and <= 28 }
               && DateTimeOffset.TryParseExact(
                   value, CaptureTimeFormats, CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out capturedUtc);
    }

    private static bool IsObjectWithPropertyCount(JsonElement element, int count)
        => element.ValueKind == JsonValueKind.Object && element.GetPropertyCount() == count;

    private static bool IsValidPage(VisualTreePage page)
    {
        if (page.Items.Count > IpcRequestCodec.MaxTreePageSize
            || (page.NextCursor is not null && !IsToken(page.NextCursor, MaxCursorLength)))
        {
            return false;
        }

        foreach (var item in page.Items)
        {
            if (item is null || !IsValidNode(item))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidNode(VisualTreeNode item)
        => IsToken(item.Handle, MaxHandleLength)
           && (item.ParentHandle is null || IsToken(item.ParentHandle, MaxHandleLength))
           && !string.IsNullOrEmpty(item.Type) && IsMetadata(item.Type)
           && (item.Name is null || IsMetadata(item.Name))
           && item.ChildCount >= 0;

    private static bool IsKnownErrorCode(string? code)
        => code is BridgeErrorCodes.InvalidValue or BridgeErrorCodes.NotSupported or BridgeErrorCodes.TargetNotAttached
            or BridgeErrorCodes.StaleHandle or BridgeErrorCodes.Timeout or BridgeErrorCodes.Cancelled
            or BridgeErrorCodes.TargetExited or BridgeErrorCodes.RateLimited or BridgeErrorCodes.InspectorError;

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

    private static bool IsMetadata(string text)
    {
        if (text.Length > MaxMetadataLength)
        {
            return false;
        }

        for (var index = 0; index < text.Length; ++index)
        {
            if (!char.IsSurrogate(text[index]))
            {
                continue;
            }

            if (index == text.Length - 1 || !char.IsSurrogatePair(text[index], text[index + 1]))
            {
                return false;
            }

            ++index;
        }

        return true;
    }
}
