namespace Snoop;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Snoop.Bridge.Contracts;

internal sealed record McpPropertyWriteRequest(
    Guid AttachmentId, string ElementHandle, string Property, string ValueType, string ValuePreview, string Mode,
    string CallerRequestId, string? StringValue) : McpWriteRequest(AttachmentId, ElementHandle, CallerRequestId);

internal sealed class SetPropertyTool
{
    public const string Name = "set_property";

    public static readonly Tool Definition = new()
    {
        Name = Name,
        Description = "Request a WPF property write through the Launcher. Supported button text edits may be approved once or for the current session.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            @"{""type"":""object"",""additionalProperties"":false,
               ""required"":[""attachmentId"",""elementHandle"",""property"",""value"",""mode"",""requestId""],
               ""properties"":{
                 ""attachmentId"":{""type"":""string"",""format"":""uuid""},
                 ""elementHandle"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""},
                 ""property"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_.-]+$""},
                 ""value"":{""type"":""object"",""additionalProperties"":false,""required"":[""type"",""value""],
                            ""properties"":{""type"":{""enum"":[""string"",""double"",""boolean"",""null""]},
                                             ""value"":{""type"":[""string"",""number"",""boolean"",""null""],""maxLength"":256}}},
                 ""mode"":{""type"":""string"",""enum"":[""preserve_binding"",""overwrite_local""]},
                 ""requestId"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_.-]+$""}
               }}"),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = false,
            DestructiveHint = true,
            IdempotentHint = false,
            OpenWorldHint = false,
        },
    };

    private static readonly JsonSerializerOptions PreviewJson = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    private readonly McpAttachConsent consent;
    private readonly McpAuditWriter audit;

    public SetPropertyTool(McpAttachConsent consent, McpAuditWriter audit)
    {
        this.consent = consent;
        this.audit = audit;
    }

    public async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        if (context.User is not { } principal || McpClientRegistry.GetClientId(principal) is not { } clientId)
        {
            this.audit.Record(McpAuditAction.Request, McpAuditOutcome.Denied, requestId);
            return McpToolResult.Create(requestId, data: null,
                new McpToolError("UNAUTHENTICATED", "A paired client is required.", Retryable: false));
        }

        if (!this.consent.WriteRequestsEnabled)
        {
            return this.Error(requestId, clientId, "PERMISSION_DENIED", "Property writes are disabled in read-only mode.", McpAuditOutcome.Denied);
        }

        McpPropertyWriteRequest? request;
        try
        {
            request = ReadArguments(context.Params?.Arguments);
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException)
        {
            // JsonElement can defer validating escaped strings until they are read.
            request = null;
        }

        if (request is null)
        {
            return this.Error(requestId, clientId, "INVALID_VALUE", "Expected an attachment, element, and bounded typed property value.",
                McpAuditOutcome.InvalidValue);
        }

        var result = await this.consent.RequestWriteAsync(requestId, clientId, principal, request, cancellationToken);
        if (result.Data is ButtonContentChange change)
        {
            this.audit.Record(McpAuditAction.SetProperty, McpAuditOutcome.Succeeded, requestId, clientId);
            return McpToolResult.Create(requestId, new
            {
                change.Before,
                change.After,
                valueSource = "Local",
                bindingPreserved = true,
                change.CanUndo,
            }, error: null, request.AttachmentId);
        }

        var code = result.ErrorCode ?? BridgeErrorCodes.InspectorError;
        var (message, auditOutcome, retryable) = code switch
        {
            "PERMISSION_DENIED" => ("The property write request was denied.", McpAuditOutcome.Denied, false),
            "CONSENT_BUSY" => ("Another request is awaiting consent or completing an attachment.", McpAuditOutcome.ConsentBusy, true),
            "CLIENT_DISCONNECTED" => ("The calling client is no longer paired.", McpAuditOutcome.Denied, false),
            "TARGET_NOT_ATTACHED" => ("The attachment is unavailable to this client.", McpAuditOutcome.TargetNotAttached, false),
            "TARGET_EXITED" => ("The approved WPF target is no longer available.", McpAuditOutcome.TargetExited, false),
            "STALE_HANDLE" => ("The element handle is no longer available.", McpAuditOutcome.StaleHandle, false),
            "NOT_SUPPORTED" => ("The Probe cannot perform the requested property operation.", McpAuditOutcome.InspectorError, false),
            BridgeErrorCodes.ReadOnlyProperty => ("The button no longer has writable local text.", McpAuditOutcome.Denied, false),
            BridgeErrorCodes.TargetChanged => ("The current button text differs from the value shown for approval.", McpAuditOutcome.TargetChanged, false),
            BridgeErrorCodes.InvalidValue => ("The property value does not match the operation or the original request.", McpAuditOutcome.InvalidValue, false),
            "CANCELLED" => ("The property write request was cancelled.", McpAuditOutcome.Cancelled, false),
            "TIMEOUT" => ("Property review timed out.", McpAuditOutcome.TimedOut, true),
            "RATE_LIMITED" => ("The property write could not be accepted within the current limits.", McpAuditOutcome.RateLimited, false),
            _ => ("The property write result could not be confirmed.", McpAuditOutcome.InspectorError, false),
        };
        return this.Error(requestId, clientId, code, message, auditOutcome, retryable);
    }

    internal static string FormatStringPreview(string text) => JsonSerializer.Serialize(text, PreviewJson);

    private static McpPropertyWriteRequest? ReadArguments(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is not { Count: 6 }
            || ReadText(arguments, "attachmentId") is not { Length: 36 } id
            || !Guid.TryParseExact(id, "D", out var attachmentId) || attachmentId == Guid.Empty
            || !string.Equals(id, attachmentId.ToString("D"), StringComparison.OrdinalIgnoreCase)
            || ReadText(arguments, "elementHandle") is not { } elementHandle || !McpWriteControl.IsToken(elementHandle)
            || ReadText(arguments, "property") is not { } property || !McpWriteControl.IsToken(property, allowDot: true)
            || ReadText(arguments, "mode") is not { } mode || !McpWriteControl.IsWriteMode(mode)
            || ReadText(arguments, "requestId") is not { } callerRequestId || !McpWriteControl.IsToken(callerRequestId, allowDot: true)
            || !arguments.TryGetValue("value", out var typedValue) || typedValue.ValueKind != JsonValueKind.Object
            || typedValue.EnumerateObject().Count() != 2
            || !typedValue.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
            || type.GetString() is not { } valueType
            || !typedValue.TryGetProperty("value", out var value) || FormatValue(valueType, value) is not { } preview
            || preview.Length > McpWriteControl.MaximumValuePreviewLength)
        {
            return null;
        }

        return new McpPropertyWriteRequest(attachmentId, elementHandle, property, valueType, preview, mode,
            callerRequestId, valueType == "string" ? value.GetString() : null);
    }

    private static string? ReadText(IDictionary<string, JsonElement> arguments, string name)
        => arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? FormatValue(string type, JsonElement value)
        => type switch
        {
            "string" when value.ValueKind == JsonValueKind.String
                          && value.GetString() is { Length: <= McpWriteControl.MaximumStringValueLength } text
                => FormatStringPreview(text),
            "double" when value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
                => number.ToString("R", CultureInfo.InvariantCulture),
            "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            "null" when value.ValueKind == JsonValueKind.Null => "null",
            _ => null,
        };

    private CallToolResult Error(Guid requestId, Guid clientId, string code, string message, McpAuditOutcome outcome, bool retryable = false)
    {
        this.audit.Record(McpAuditAction.SetProperty, outcome, requestId, clientId);
        return McpToolResult.Create(requestId, data: null, new McpToolError(code, message, retryable));
    }
}
