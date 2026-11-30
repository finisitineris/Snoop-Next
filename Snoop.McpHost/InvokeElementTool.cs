namespace Snoop;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Snoop.Bridge.Contracts;

internal sealed record McpScrollIntoViewRequest(Guid AttachmentId, string ElementHandle, string CallerRequestId)
    : McpWriteRequest(AttachmentId, ElementHandle, CallerRequestId);

internal sealed class InvokeElementTool
{
    public const string Name = "invoke_element";

    public static readonly Tool Definition = new()
    {
        Name = Name,
        Description = "Request one-time local approval to scroll an eligible WPF Button into view.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            @"{""type"":""object"",""additionalProperties"":false,
               ""required"":[""attachmentId"",""elementHandle"",""action"",""requestId""],
               ""properties"":{
                 ""attachmentId"":{""type"":""string"",""format"":""uuid""},
                 ""elementHandle"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""},
                 ""action"":{""type"":""string"",""enum"":[""scroll_into_view""]},
                 ""requestId"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_.-]+$""}
               }}"),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = false,
            DestructiveHint = false,
            IdempotentHint = false,
            OpenWorldHint = false,
        },
    };

    private readonly McpAttachConsent consent;
    private readonly McpAuditWriter audit;

    public InvokeElementTool(McpAttachConsent consent, McpAuditWriter audit)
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
            return this.Error(requestId, clientId, "PERMISSION_DENIED", "Element actions are disabled in read-only mode.", McpAuditOutcome.Denied);
        }

        McpScrollIntoViewRequest? request;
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
            return this.Error(requestId, clientId, BridgeErrorCodes.InvalidValue,
                "Expected an attachment, an element handle, the scroll_into_view action and a bounded request ID.",
                McpAuditOutcome.InvalidValue);
        }

        var result = await this.consent.RequestWriteAsync(requestId, clientId, principal, request, cancellationToken);
        if (result.Data is ElementActionResult { Dispatched: true })
        {
            this.audit.Record(McpAuditAction.InvokeElement, McpAuditOutcome.Succeeded, requestId, clientId);
            return McpToolResult.Create(requestId, new { action = ElementActionRequestCodec.ScrollIntoViewAction, dispatched = true },
                error: null, request.AttachmentId);
        }

        var code = result.ErrorCode ?? BridgeErrorCodes.InspectorError;
        var (message, outcome, retryable) = code switch
        {
            "PERMISSION_DENIED" => ("The element action was denied.", McpAuditOutcome.Denied, false),
            "CONSENT_BUSY" => ("Another request is awaiting consent or completing an attachment.", McpAuditOutcome.ConsentBusy, true),
            "CLIENT_DISCONNECTED" => ("The calling client is no longer paired.", McpAuditOutcome.Denied, false),
            BridgeErrorCodes.TargetNotAttached => ("The attachment is unavailable to this client.", McpAuditOutcome.TargetNotAttached, false),
            BridgeErrorCodes.TargetExited => ("The approved WPF target is no longer available.", McpAuditOutcome.TargetExited, false),
            BridgeErrorCodes.StaleHandle => ("The element handle is no longer available.", McpAuditOutcome.StaleHandle, false),
            BridgeErrorCodes.NotSupported => ("The scroll action is unavailable for this element.", McpAuditOutcome.InspectorError, false),
            BridgeErrorCodes.TargetChanged => ("The element changed after its scroll action was prepared.", McpAuditOutcome.TargetChanged, false),
            BridgeErrorCodes.InvalidValue => ("The action does not match the operation or the original request.", McpAuditOutcome.InvalidValue, false),
            BridgeErrorCodes.Cancelled => ("The element action was cancelled.", McpAuditOutcome.Cancelled, false),
            BridgeErrorCodes.Timeout => ("The element action review timed out.", McpAuditOutcome.TimedOut, true),
            BridgeErrorCodes.RateLimited => ("The element action could not be accepted within the current limits.", McpAuditOutcome.RateLimited, false),
            _ => ("The element action result could not be confirmed.", McpAuditOutcome.InspectorError, false),
        };
        return this.Error(requestId, clientId, code, message, outcome, retryable);
    }

    private static McpScrollIntoViewRequest? ReadArguments(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is not { Count: 4 }
            || ReadText(arguments, "attachmentId") is not { Length: 36 } id
            || !Guid.TryParseExact(id, "D", out var attachmentId) || attachmentId == Guid.Empty
            || !string.Equals(id, attachmentId.ToString("D"), StringComparison.OrdinalIgnoreCase)
            || ReadText(arguments, "elementHandle") is not { } elementHandle || !McpWriteControl.IsToken(elementHandle)
            || ReadText(arguments, "action") != ElementActionRequestCodec.ScrollIntoViewAction
            || ReadText(arguments, "requestId") is not { } callerRequestId || !McpWriteControl.IsToken(callerRequestId, allowDot: true))
        {
            return null;
        }

        return new McpScrollIntoViewRequest(attachmentId, elementHandle, callerRequestId);
    }

    private static string? ReadText(IDictionary<string, JsonElement> arguments, string name)
        => arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private CallToolResult Error(Guid requestId, Guid clientId, string code, string message, McpAuditOutcome outcome, bool retryable = false)
    {
        this.audit.Record(McpAuditAction.InvokeElement, outcome, requestId, clientId);
        return McpToolResult.Create(requestId, data: null, new McpToolError(code, message, retryable));
    }
}
