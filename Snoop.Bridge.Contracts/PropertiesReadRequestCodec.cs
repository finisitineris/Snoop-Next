namespace Snoop.Bridge.Contracts;

using System;
using System.Text.Json;

public static class PropertiesReadRequestCodec
{
    public const string Operation = "get_properties";
    public const int DefaultPageSize = 16;
    public const int MaxPageSize = 32;
    public const int MaxFilterLength = 64;

    public static byte[] Encode(PropertiesReadRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.AttachmentId == Guid.Empty
            || !BridgeWireValidation.IsToken(request.RequestId, BridgeWireValidation.MaxRequestIdLength, allowDot: true)
            || !IsValidPayload(request))
        {
            throw new ArgumentException("The request does not match the property-read IPC contract.", nameof(request));
        }

        return IpcRequestCodec.EncodeRequest(request.RequestId, request.AttachmentId, request.DeadlineUtc, Operation, writer =>
        {
            writer.WriteString("elementHandle", request.ElementHandle);
            writer.WriteString("filter", request.Filter);
            writer.WriteNumber("pageSize", request.PageSize);
        });
    }

    public static bool TryDecode(byte[]? frame, Guid expectedAttachmentId, DateTimeOffset utcNow,
        out PropertiesReadRequest? request, out string? errorCode)
        => IpcRequestCodec.TryDecodeRequest(frame, expectedAttachmentId, utcNow, Operation, ReadPayload, out request, out errorCode);

    public static bool IsPropertiesOperation(byte[]? frame)
        => IpcRequestCodec.IsOperation(frame, Operation);

    private static PropertiesReadRequest? ReadPayload(string requestId, Guid attachmentId, DateTimeOffset deadline, JsonElement payload)
    {
        var hasFilter = payload.TryGetProperty("filter", out var filterElement);
        var hasPageSize = payload.TryGetProperty("pageSize", out var pageSizeElement);
        var pageSize = DefaultPageSize;
        if (BridgeJsonDocument.GetPropertyCount(payload) != 1 + (hasFilter ? 1 : 0) + (hasPageSize ? 1 : 0)
            || !BridgeWireValidation.TryReadString(payload, "elementHandle", out var handle)
            || !IpcRequestCodec.TryReadOptionalString(filterElement, out var filter)
            || (hasPageSize && (pageSizeElement.ValueKind != JsonValueKind.Number || !pageSizeElement.TryGetInt32(out pageSize))))
        {
            return null;
        }

        var request = new PropertiesReadRequest(requestId, attachmentId, deadline, handle, filter, pageSize);
        return IsValidPayload(request) ? request : null;
    }

    private static bool IsValidPayload(PropertiesReadRequest request)
        => BridgeWireValidation.IsToken(request.ElementHandle, BridgeWireValidation.MaxHandleLength)
           && request.PageSize is >= 1 and <= MaxPageSize
           && (request.Filter is not { } filter
               || BridgeWireValidation.IsToken(filter, MaxFilterLength, allowDash: false));
}
