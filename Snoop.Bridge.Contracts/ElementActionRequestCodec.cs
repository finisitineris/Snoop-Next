namespace Snoop.Bridge.Contracts;

using System;
using System.Text.Json;

public static class ElementActionRequestCodec
{
    public const string ScrollIntoViewAction = "scroll_into_view";
    public const string PrepareOperation = "prepare_element_action";
    public const string ApplyOperation = "invoke_element";

    public static byte[] Encode(ElementActionRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.AttachmentId == Guid.Empty
            || !BridgeWireValidation.IsToken(request.RequestId, BridgeWireValidation.MaxRequestIdLength, allowDot: true)
            || !BridgeWireValidation.IsToken(request.ElementHandle, BridgeWireValidation.MaxHandleLength))
        {
            throw new ArgumentException("The request does not match the element action IPC contract.", nameof(request));
        }

        var operation = request.PrepareOnly ? PrepareOperation : ApplyOperation;
        return IpcRequestCodec.EncodeRequest(request.RequestId, request.AttachmentId, request.DeadlineUtc, operation, writer =>
        {
            writer.WriteString("elementHandle", request.ElementHandle);
            writer.WriteString("action", ScrollIntoViewAction);
        });
    }

    public static bool TryDecode(byte[]? frame, Guid expectedAttachmentId, DateTimeOffset utcNow,
        out ElementActionRequest? request, out string? errorCode)
    {
        var apply = IpcRequestCodec.IsOperation(frame, ApplyOperation);
        return IpcRequestCodec.TryDecodeRequest(frame, expectedAttachmentId, utcNow, apply ? ApplyOperation : PrepareOperation,
            (id, attachment, deadline, payload) => ReadPayload(id, attachment, deadline, payload, prepareOnly: !apply),
            out request, out errorCode);
    }

    public static bool IsActionOperation(byte[]? frame)
        => IpcRequestCodec.IsOperation(frame, PrepareOperation) || IpcRequestCodec.IsOperation(frame, ApplyOperation);

    private static ElementActionRequest? ReadPayload(
        string id, Guid attachment, DateTimeOffset deadline, JsonElement payload, bool prepareOnly)
    {
        if (!BridgeWireValidation.IsObjectWithPropertyCount(payload, 2)
            || !BridgeWireValidation.TryReadString(payload, "elementHandle", out var handle)
            || !BridgeWireValidation.IsToken(handle, BridgeWireValidation.MaxHandleLength)
            || !BridgeWireValidation.TryReadString(payload, "action", out var action) || action != ScrollIntoViewAction)
        {
            return null;
        }

        return new ElementActionRequest(id, attachment, deadline, handle, prepareOnly);
    }
}
