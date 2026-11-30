namespace Snoop.Bridge.Contracts;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

public static class VisualTreeResponseCodec
{
    public const int MaxFrameBytes = BridgeResponseEnvelope.MaxFrameBytes;
    private const int MaxCursorLength = 256;

    public static byte[] Encode(VisualTreeReadResult response)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }

        return BridgeResponseEnvelope.Encode(response.RequestId, response.AttachmentId, response.Page, response.ErrorCode,
            WritePage, IsValidPage, nameof(response));
    }

    public static bool TryDecode(byte[]? frame, out VisualTreeReadResult? response)
        => BridgeResponseEnvelope.TryDecode(frame, ReadPage, VisualTreeReadResult.Success, VisualTreeReadResult.Failure, out response);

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

    private static VisualTreePage? ReadPage(JsonElement data)
    {
        if (!BridgeWireValidation.IsObjectWithPropertyCount(data, 4)
            || !BridgeWireValidation.TryReadUtc(data.GetProperty("capturedUtc").GetString(), out var capturedUtc))
        {
            return null;
        }

        var cursor = data.GetProperty("nextCursor").GetString();
        var partial = data.GetProperty("partial").GetBoolean();
        var items = data.GetProperty("items");
        if ((cursor is not null && !BridgeWireValidation.IsToken(cursor, MaxCursorLength))
            || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > IpcRequestCodec.MaxTreePageSize)
        {
            return null;
        }

        var nodes = new List<VisualTreeNode>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            if (!BridgeWireValidation.IsObjectWithPropertyCount(item, 6)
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

    private static bool IsValidPage(VisualTreePage page)
    {
        if (page.Items.Count > IpcRequestCodec.MaxTreePageSize
            || (page.NextCursor is not null && !BridgeWireValidation.IsToken(page.NextCursor, MaxCursorLength)))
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
        => BridgeWireValidation.IsToken(item.Handle, BridgeWireValidation.MaxHandleLength)
           && (item.ParentHandle is null || BridgeWireValidation.IsToken(item.ParentHandle, BridgeWireValidation.MaxHandleLength))
           && !string.IsNullOrEmpty(item.Type) && BridgeWireValidation.IsMetadata(item.Type)
           && (item.Name is null || BridgeWireValidation.IsMetadata(item.Name))
           && item.ChildCount >= 0;
}
