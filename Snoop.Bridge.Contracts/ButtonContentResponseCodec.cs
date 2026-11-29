namespace Snoop.Bridge.Contracts;

using System;
using System.Text.Json;

public static class ButtonContentResponseCodec
{
    public static byte[] Encode(ButtonContentResult response)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }

        return BridgeResponseEnvelope.Encode(response.RequestId, response.AttachmentId, response.Change, response.ErrorCode,
            WriteChange, IsValidChange, nameof(response));
    }

    public static bool TryDecode(byte[]? frame, out ButtonContentResult? response)
        => BridgeResponseEnvelope.TryDecode(frame, ReadChange, ButtonContentResult.Success, ButtonContentResult.Failure, out response);

    private static void WriteChange(Utf8JsonWriter writer, ButtonContentChange change)
    {
        writer.WriteStartObject("data");
        writer.WriteString("elementHandle", change.ElementHandle);
        writer.WriteString("before", change.Before);
        writer.WriteString("after", change.After);
        writer.WriteBoolean("canUndo", change.CanUndo);
        writer.WriteEndObject();
    }

    private static ButtonContentChange? ReadChange(JsonElement json)
    {
        if (!BridgeWireValidation.IsObjectWithPropertyCount(json, 4)
            || !BridgeWireValidation.TryReadString(json, "elementHandle", out var handle)
            || !BridgeWireValidation.TryReadString(json, "before", out var before)
            || !BridgeWireValidation.TryReadString(json, "after", out var after))
        {
            return null;
        }

        var change = new ButtonContentChange(handle, before, after, json.GetProperty("canUndo").GetBoolean());
        return IsValidChange(change) ? change : null;
    }

    private static bool IsValidChange(ButtonContentChange change)
        => BridgeWireValidation.IsToken(change.ElementHandle, BridgeWireValidation.MaxHandleLength)
           && ButtonContentRequestCodec.IsContent(change.Before) && ButtonContentRequestCodec.IsContent(change.After)
           && change.CanUndo == !string.Equals(change.Before, change.After, StringComparison.Ordinal);
}
