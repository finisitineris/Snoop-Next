namespace Snoop.Bridge.Contracts;

using System;
using System.Collections.Generic;
using System.Text.Json;

public static class ElementInspectResponseCodec
{
    public const int MaxPathSegments = 64;
    private const string VisualTreeCapability = "visual_tree";

    public static byte[] Encode(ElementInspectResult response)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }

        return BridgeResponseEnvelope.Encode(response.RequestId, response.AttachmentId, response.Summary, response.ErrorCode,
            WriteSummary, IsValidSummary, nameof(response));
    }

    public static bool TryDecode(byte[]? frame, out ElementInspectResult? response)
        => BridgeResponseEnvelope.TryDecode(frame, ReadSummary, ElementInspectResult.Success, ElementInspectResult.Failure, out response);

    private static void WriteSummary(Utf8JsonWriter writer, ElementSummary summary)
    {
        writer.WriteStartObject("data");
        writer.WriteString("elementHandle", summary.ElementHandle);
        writer.WriteString("type", summary.Type);
        writer.WriteString("name", summary.Name);
        writer.WriteStartArray("path");
        foreach (var segment in summary.Path)
        {
            writer.WriteStartObject();
            writer.WriteString("type", segment.Type);
            writer.WriteString("name", segment.Name);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteBoolean("pathPartial", summary.PathPartial);
        if (summary.Bounds is { } bounds)
        {
            writer.WriteStartObject("bounds");
            writer.WriteNumber("x", bounds.X);
            writer.WriteNumber("y", bounds.Y);
            writer.WriteNumber("width", bounds.Width);
            writer.WriteNumber("height", bounds.Height);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("bounds");
        }

        writer.WriteStartArray("capabilities");
        foreach (var capability in summary.Capabilities)
        {
            writer.WriteStringValue(capability);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static ElementSummary? ReadSummary(JsonElement body)
    {
        if (!BridgeWireValidation.IsObjectWithPropertyCount(body, 7)
            || body.GetProperty("elementHandle").GetString() is not { } handle
            || body.GetProperty("type").GetString() is not { } type)
        {
            return null;
        }

        var path = body.GetProperty("path");
        var bounds = body.GetProperty("bounds");
        var capabilities = body.GetProperty("capabilities");
        if (path.ValueKind != JsonValueKind.Array || path.GetArrayLength() is < 1 or > MaxPathSegments
            || capabilities.ValueKind != JsonValueKind.Array || capabilities.GetArrayLength() > 1
            || (capabilities.GetArrayLength() == 1 && capabilities[0].GetString() != VisualTreeCapability)
            || !TryReadBounds(bounds, out var geometry))
        {
            return null;
        }

        var segments = new List<ElementPathSegment>(path.GetArrayLength());
        foreach (var segment in path.EnumerateArray())
        {
            if (!BridgeWireValidation.IsObjectWithPropertyCount(segment, 2)
                || segment.GetProperty("type").GetString() is not { } segmentType)
            {
                return null;
            }

            segments.Add(new ElementPathSegment(segmentType, segment.GetProperty("name").GetString()));
        }

        var supportedCapabilities = capabilities.GetArrayLength() == 0 ? Array.Empty<string>() : new[] { VisualTreeCapability };
        var summary = new ElementSummary(handle, type, body.GetProperty("name").GetString(), segments,
            body.GetProperty("pathPartial").GetBoolean(), geometry, supportedCapabilities);
        return IsValidSummary(summary) ? summary : null;
    }

    private static bool TryReadBounds(JsonElement value, out ElementBounds? bounds)
    {
        bounds = null;
        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (!BridgeWireValidation.IsObjectWithPropertyCount(value, 4)
            || !value.GetProperty("x").TryGetDouble(out var x)
            || !value.GetProperty("y").TryGetDouble(out var y)
            || !value.GetProperty("width").TryGetDouble(out var width)
            || !value.GetProperty("height").TryGetDouble(out var height))
        {
            return false;
        }

        bounds = new ElementBounds(x, y, width, height);
        return IsValidBounds(bounds);
    }

    private static bool IsValidSummary(ElementSummary summary)
    {
        if (!BridgeWireValidation.IsToken(summary.ElementHandle, BridgeWireValidation.MaxHandleLength)
            || !IsValidEntry(summary.Type, summary.Name)
            || summary.Path.Count is < 1 or > MaxPathSegments
            || summary.Capabilities.Count > 1 || (summary.Capabilities.Count == 1 && summary.Capabilities[0] != VisualTreeCapability)
            || (summary.Bounds is { } bounds && !IsValidBounds(bounds)))
        {
            return false;
        }

        foreach (var segment in summary.Path)
        {
            if (segment is null || !IsValidEntry(segment.Type, segment.Name))
            {
                return false;
            }
        }

        var last = summary.Path[summary.Path.Count - 1];
        return last.Type == summary.Type && last.Name == summary.Name;
    }

    private static bool IsValidEntry(string type, string? name)
        => !string.IsNullOrEmpty(type) && BridgeWireValidation.IsMetadata(type)
           && (name is null || BridgeWireValidation.IsMetadata(name));

    private static bool IsValidBounds(ElementBounds bounds)
        => IsFinite(bounds.X) && IsFinite(bounds.Y) && IsFinite(bounds.Width) && IsFinite(bounds.Height)
           && bounds.Width >= 0 && bounds.Height >= 0;

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}
