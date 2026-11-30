namespace Snoop.Bridge.Contracts;

using System;
using System.Collections.Generic;
using System.Text.Json;

public static class PropertiesReadResponseCodec
{
    public static byte[] Encode(PropertiesReadResult response)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }

        return BridgeResponseEnvelope.Encode(response.RequestId, response.AttachmentId, response.Page, response.ErrorCode,
            WritePage, IsValidPage, nameof(response));
    }

    public static bool TryDecode(byte[]? frame, out PropertiesReadResult? response)
        => BridgeResponseEnvelope.TryDecode(frame, ReadPage, PropertiesReadResult.Success, PropertiesReadResult.Failure, out response);

    private static void WritePage(Utf8JsonWriter writer, PropertiesReadPage page)
    {
        writer.WriteStartObject("data");
        writer.WriteString("elementHandle", page.ElementHandle);
        writer.WriteStartArray("items");
        foreach (var item in page.Items)
        {
            writer.WriteStartObject();
            writer.WriteString("name", item.Name);
            WriteValue(writer, item.Value);
            writer.WriteString("valueSource", item.ValueSource);
            writer.WriteBoolean("isWritable", item.IsWritable);
            writer.WriteBoolean("isDataBound", item.IsDataBound);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteBoolean("partial", page.Partial);
        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case bool boolean:
                writer.WriteBoolean("value", boolean);
                break;
            case double number:
                writer.WriteNumber("value", number);
                break;
            case string text:
                writer.WriteString("value", text);
                break;
            default:
                writer.WriteNull("value");
                break;
        }
    }

    private static PropertiesReadPage? ReadPage(JsonElement body)
    {
        if (!BridgeWireValidation.IsObjectWithPropertyCount(body, 3)
            || !BridgeWireValidation.TryReadString(body, "elementHandle", out var handle))
        {
            return null;
        }

        var items = body.GetProperty("items");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > PropertiesReadRequestCodec.MaxPageSize)
        {
            return null;
        }

        var rows = new List<PropertyReadItem>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            if (!BridgeWireValidation.IsObjectWithPropertyCount(item, 5)
                || !BridgeWireValidation.TryReadString(item, "name", out var name)
                || !BridgeWireValidation.TryReadString(item, "valueSource", out var source))
            {
                return null;
            }

            rows.Add(new PropertyReadItem(name, ReadValue(item.GetProperty("value")), source,
                item.GetProperty("isWritable").GetBoolean(), item.GetProperty("isDataBound").GetBoolean()));
        }

        var page = new PropertiesReadPage(handle, rows, body.GetProperty("partial").GetBoolean());
        return IsValidPage(page) ? page : null;
    }

    private static object? ReadValue(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.True or JsonValueKind.False => element.GetBoolean(),
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.String => element.GetString(),
            _ => throw new JsonException("The property value must be a scalar."),
        };

    private static bool IsValidPage(PropertiesReadPage page)
    {
        if (!BridgeWireValidation.IsToken(page.ElementHandle, BridgeWireValidation.MaxHandleLength)
            || page.Items.Count > PropertiesReadRequestCodec.MaxPageSize)
        {
            return false;
        }

        string? previousName = null;
        foreach (var item in page.Items)
        {
            if (item is null || string.CompareOrdinal(previousName, item.Name) >= 0
                || !IsValidValueSource(item.ValueSource) || !IsValidValue(item.Name, item.Value))
            {
                return false;
            }

            previousName = item.Name;
        }

        return true;
    }

    private static bool IsValidValueSource(string source)
        => source is "Unknown" or "Default" or "Inherited" or "DefaultStyle" or "DefaultStyleTrigger"
            or "Style" or "TemplateTrigger" or "StyleTrigger" or "ImplicitStyleReference"
            or "ParentTemplate" or "ParentTemplateTrigger" or "Local";

    private static bool IsValidValue(string name, object? value)
        => name switch
        {
            "ActualHeight" or "ActualWidth" or "Height" or "MaxHeight" or "MaxWidth" or "MinHeight" or "MinWidth" or "Opacity" or "Width"
                => value is null || (value is double number && !double.IsNaN(number) && !double.IsInfinity(number)),
            "ClipToBounds" or "IsEnabled" or "IsHitTestVisible" or "IsVisible" or "SnapsToDevicePixels" or "UseLayoutRounding"
                => value is null or bool,
            "FlowDirection" => value is null or "LeftToRight" or "RightToLeft",
            "HorizontalAlignment" => value is null or "Left" or "Center" or "Right" or "Stretch",
            "VerticalAlignment" => value is null or "Top" or "Center" or "Bottom" or "Stretch",
            "Visibility" => value is null or "Visible" or "Hidden" or "Collapsed",
            _ => false,
        };
}
