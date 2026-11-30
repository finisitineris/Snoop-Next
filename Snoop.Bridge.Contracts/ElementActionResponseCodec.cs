namespace Snoop.Bridge.Contracts;

using System;
using System.Text.Json;

public static class ElementActionResponseCodec
{
    public static byte[] Encode(ElementActionResult response)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }

        var body = response.ElementHandle is { } handle ? new ActionBody(handle, response.Dispatched) : null;
        return BridgeResponseEnvelope.Encode(response.RequestId, response.AttachmentId, body, response.ErrorCode,
            WriteBody, IsValidBody, nameof(response));
    }

    public static bool TryDecode(byte[]? frame, out ElementActionResult? response)
        => BridgeResponseEnvelope.TryDecode(frame, ReadBody,
            (id, attachment, body) => ElementActionResult.Success(id, attachment, body.ElementHandle, body.Dispatched),
            ElementActionResult.Failure, out response);

    private static void WriteBody(Utf8JsonWriter writer, ActionBody body)
    {
        writer.WriteStartObject("data");
        writer.WriteString("elementHandle", body.ElementHandle);
        writer.WriteBoolean("dispatched", body.Dispatched);
        writer.WriteEndObject();
    }

    private static ActionBody? ReadBody(JsonElement json)
    {
        if (!BridgeWireValidation.IsObjectWithPropertyCount(json, 2)
            || !BridgeWireValidation.TryReadString(json, "elementHandle", out var handle))
        {
            return null;
        }

        var body = new ActionBody(handle, json.GetProperty("dispatched").GetBoolean());
        return IsValidBody(body) ? body : null;
    }

    private static bool IsValidBody(ActionBody body)
        => BridgeWireValidation.IsToken(body.ElementHandle, BridgeWireValidation.MaxHandleLength);

    private sealed class ActionBody
    {
        public ActionBody(string elementHandle, bool dispatched)
        {
            this.ElementHandle = elementHandle;
            this.Dispatched = dispatched;
        }

        public string ElementHandle { get; }

        public bool Dispatched { get; }
    }
}
