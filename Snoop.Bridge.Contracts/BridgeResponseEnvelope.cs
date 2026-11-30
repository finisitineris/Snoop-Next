namespace Snoop.Bridge.Contracts;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

internal static class BridgeResponseEnvelope
{
    public const int MaxFrameBytes = 2 * 1024 * 1024;
    private const string SchemaVersion = "1.0";

    public static byte[] Encode<T>(string? requestId, Guid attachmentId, T? body, string? errorCode,
        Action<Utf8JsonWriter, T> writeBody, Func<T, bool> validateBody, string parameterName)
        where T : class
    {
        var validBody = body is null
            ? IsKnownErrorCode(errorCode)
            : requestId is not null && attachmentId != Guid.Empty && validateBody(body);
        if (!validBody || (requestId is not null
                           && !BridgeWireValidation.IsToken(requestId, BridgeWireValidation.MaxRequestIdLength, allowDot: true)))
        {
            throw new ArgumentException("The response does not match the IPC contract.", parameterName);
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("schemaVersion", SchemaVersion);
            writer.WriteString("requestId", requestId);
            if (attachmentId == Guid.Empty)
            {
                writer.WriteNull("attachmentId");
            }
            else
            {
                writer.WriteString("attachmentId", attachmentId);
            }

            writer.WriteBoolean("ok", body is not null);
            if (body is not null)
            {
                writeBody(writer, body);
                writer.WriteNull("error");
            }
            else
            {
                writer.WriteNull("data");
                writer.WriteStartObject("error");
                writer.WriteString("code", errorCode);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (buffer.Length > MaxFrameBytes)
        {
            throw new ArgumentException("The encoded response exceeds the IPC frame limit.", parameterName);
        }

        return buffer.ToArray();
    }

    public static bool TryDecode<T, TResult>(byte[]? frame, Func<JsonElement, T?> readBody,
        Func<string, Guid, T, TResult> success, Func<string?, Guid, string, TResult> failure, out TResult? response)
        where T : class
        where TResult : class
    {
        response = null;
        if (frame is null || frame.Length == 0 || frame.Length > MaxFrameBytes)
        {
            return false;
        }

        try
        {
            using var document = BridgeJsonDocument.Parse(frame);
            response = ReadResponse(document.RootElement, readBody, success, failure);
            return response is not null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            // JSON values are decoded lazily, including UTF-8 and escaped strings.
            return false;
        }
    }

    private static TResult? ReadResponse<T, TResult>(JsonElement envelope, Func<JsonElement, T?> readBody,
        Func<string, Guid, T, TResult> success, Func<string?, Guid, string, TResult> failure)
        where T : class
        where TResult : class
    {
        if (!BridgeWireValidation.IsObjectWithPropertyCount(envelope, 6)
            || envelope.GetProperty("schemaVersion").GetString() != SchemaVersion)
        {
            return null;
        }

        var attachmentId = Guid.Empty;
        var attachment = envelope.GetProperty("attachmentId");
        if (attachment.ValueKind != JsonValueKind.Null && !BridgeWireValidation.TryReadNonemptyGuid(attachment.GetString(), out attachmentId))
        {
            return null;
        }

        var requestId = envelope.GetProperty("requestId").GetString();
        if (requestId is not null && !BridgeWireValidation.IsToken(requestId, BridgeWireValidation.MaxRequestIdLength, allowDot: true))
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

            var body = readBody(data);
            return body is null ? null : success(requestId, attachmentId, body);
        }

        if (data.ValueKind != JsonValueKind.Null || !BridgeWireValidation.IsObjectWithPropertyCount(error, 1))
        {
            return null;
        }

        var errorCode = error.GetProperty("code").GetString();
        return errorCode is not null && IsKnownErrorCode(errorCode) ? failure(requestId, attachmentId, errorCode) : null;
    }

    private static bool IsKnownErrorCode(string? code)
        => code is BridgeErrorCodes.InvalidValue or BridgeErrorCodes.NotSupported or BridgeErrorCodes.TargetNotAttached
            or BridgeErrorCodes.StaleHandle or BridgeErrorCodes.Timeout or BridgeErrorCodes.Cancelled
            or BridgeErrorCodes.TargetExited or BridgeErrorCodes.RateLimited or BridgeErrorCodes.InspectorError
            or BridgeErrorCodes.ReadOnlyProperty or BridgeErrorCodes.TargetChanged;
}
