namespace Snoop.Bridge.Contracts;

using System;
using System.Text.Json;

public static class ElementInspectRequestCodec
{
    public const string Operation = "inspect_element";

    public static byte[] Encode(ElementInspectRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.AttachmentId == Guid.Empty
            || !BridgeWireValidation.IsToken(request.RequestId, BridgeWireValidation.MaxRequestIdLength, allowDot: true)
            || !BridgeWireValidation.IsToken(request.ElementHandle, BridgeWireValidation.MaxHandleLength))
        {
            throw new ArgumentException("The request does not match the element inspection IPC contract.", nameof(request));
        }

        return IpcRequestCodec.EncodeRequest(request.RequestId, request.AttachmentId, request.DeadlineUtc, Operation,
            writer => writer.WriteString("elementHandle", request.ElementHandle));
    }

    public static bool TryDecode(byte[]? frame, Guid expectedAttachmentId, DateTimeOffset utcNow,
        out ElementInspectRequest? request, out string? errorCode)
        => IpcRequestCodec.TryDecodeRequest(frame, expectedAttachmentId, utcNow, Operation,
            ReadPayload, out request, out errorCode);

    public static bool IsInspectOperation(byte[]? frame)
    {
        if (frame is null || frame.Length == 0 || frame.Length > IpcRequestCodec.MaxFrameBytes)
        {
            return false;
        }

        try
        {
            using var document = BridgeJsonDocument.Parse(frame);
            var envelope = document.RootElement;
            return envelope.ValueKind == JsonValueKind.Object
                   && BridgeWireValidation.TryReadString(envelope, "operation", out var operation)
                   && operation == Operation;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static ElementInspectRequest? ReadPayload(string requestId, Guid attachmentId, DateTimeOffset deadline, JsonElement payload)
        => BridgeJsonDocument.GetPropertyCount(payload) == 1
           && BridgeWireValidation.TryReadString(payload, "elementHandle", out var handle)
           && BridgeWireValidation.IsToken(handle, BridgeWireValidation.MaxHandleLength)
            ? new ElementInspectRequest(requestId, attachmentId, deadline, handle)
            : null;
}
