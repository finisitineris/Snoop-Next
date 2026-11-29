namespace Snoop.Bridge.Contracts;

using System;
using System.Text.Json;

public static class ButtonContentRequestCodec
{
    public const int MaximumContentLength = 256;
    public const string PrepareOperation = "prepare_button_content";
    public const string ApplyOperation = "set_button_content";

    public static byte[] Encode(ButtonContentRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.AttachmentId == Guid.Empty
            || !BridgeWireValidation.IsToken(request.RequestId, BridgeWireValidation.MaxRequestIdLength, allowDot: true)
            || !BridgeWireValidation.IsToken(request.ElementHandle, BridgeWireValidation.MaxHandleLength)
            || !IsContent(request.NewContent)
            || (request.ExpectedBefore is { } before && !IsContent(before)))
        {
            throw new ArgumentException("The request does not match the button content IPC contract.", nameof(request));
        }

        var operation = request.ExpectedBefore is null ? PrepareOperation : ApplyOperation;
        return IpcRequestCodec.EncodeRequest(request.RequestId, request.AttachmentId, request.DeadlineUtc, operation, writer =>
        {
            writer.WriteString("elementHandle", request.ElementHandle);
            writer.WriteString("newContent", request.NewContent);
            if (request.ExpectedBefore is { } expected)
            {
                writer.WriteString("expectedBefore", expected);
            }
        });
    }

    public static bool TryDecode(byte[]? frame, Guid expectedAttachmentId, DateTimeOffset utcNow,
        out ButtonContentRequest? request, out string? errorCode)
    {
        var apply = IpcRequestCodec.IsOperation(frame, ApplyOperation);
        return IpcRequestCodec.TryDecodeRequest(frame, expectedAttachmentId, utcNow, apply ? ApplyOperation : PrepareOperation,
            (id, attachment, deadline, payload) => ReadPayload(id, attachment, deadline, payload, apply), out request, out errorCode);
    }

    public static bool IsContentOperation(byte[]? frame)
        => IpcRequestCodec.IsOperation(frame, PrepareOperation) || IpcRequestCodec.IsOperation(frame, ApplyOperation);

    internal static bool IsContent(string? value) => value is { Length: <= MaximumContentLength };

    private static ButtonContentRequest? ReadPayload(
        string id, Guid attachment, DateTimeOffset deadline, JsonElement payload, bool apply)
    {
        if (BridgeJsonDocument.GetPropertyCount(payload) != (apply ? 3 : 2)
            || !BridgeWireValidation.TryReadString(payload, "elementHandle", out var handle)
            || !BridgeWireValidation.IsToken(handle, BridgeWireValidation.MaxHandleLength)
            || !BridgeWireValidation.TryReadString(payload, "newContent", out var content) || !IsContent(content))
        {
            return null;
        }

        string? expected = null;
        if (apply && (!BridgeWireValidation.TryReadString(payload, "expectedBefore", out expected) || !IsContent(expected)))
        {
            return null;
        }

        return new ButtonContentRequest(id, attachment, deadline, handle, content, expected);
    }
}
