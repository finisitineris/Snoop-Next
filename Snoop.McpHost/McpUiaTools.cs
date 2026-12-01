namespace Snoop;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Snoop.Bridge.Contracts;

internal sealed record McpUiaAttachmentData(
    Guid AttachmentId, int ProcessId, string ProcessCreationTime, string WindowHandle, string Root,
    string[] Capabilities, string State = "attached", string Backend = "uia");

[SupportedOSPlatform("windows")]
internal sealed class McpUiaTools
{
    public const string ListName = "list_uia_windows";
    public const string AttachName = "request_uia_attach";
    public const string TreeName = "get_automation_tree";
    public const string InspectName = "inspect_uia_element";
    public const string ActionName = "invoke_uia_element";

    private static readonly long MaximumFileTime = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc();

    public static readonly Tool[] Definitions =
    {
        Define(ListName, "List visible top-level windows allowed by this UI Automation Host.",
            @"{""type"":""object"",""additionalProperties"":false,""properties"":{}}", readOnly: true),
        Define(AttachName, "Request a UI Automation attachment to a window returned by list_uia_windows.",
            @"{""type"":""object"",""additionalProperties"":false,
               ""required"":[""processId"",""processCreationTime"",""windowHandle""],""properties"":{
                 ""processId"":{""type"":""integer"",""minimum"":1,""maximum"":2147483647},
                 ""processCreationTime"":{""type"":""string"",""pattern"":""^[1-9][0-9]{0,18}$"",""description"":""Exact FILETIME from discovery.""},
                 ""windowHandle"":{""type"":""string"",""pattern"":""^-?[1-9][0-9]{0,18}$"",""description"":""Exact HWND from discovery.""}
               }}", readOnly: false),
        Define(TreeName, "Read a bounded page of the UI Automation tree in this client's attachment.",
            @"{""type"":""object"",""additionalProperties"":false,
               ""required"":[""attachmentId"",""depth"",""pageSize""],""properties"":{
                 ""attachmentId"":{""type"":""string"",""format"":""uuid""},
                 ""depth"":{""type"":""integer"",""minimum"":0,""maximum"":6},
                 ""pageSize"":{""type"":""integer"",""minimum"":1,""maximum"":50},
                 ""root"":{""type"":[""string"",""null""],""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""},
                 ""cursor"":{""type"":[""string"",""null""],""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""}
               }}", readOnly: true),
        Define(InspectName, "Read a UI Automation element's current properties and available control patterns.",
            @"{""type"":""object"",""additionalProperties"":false,
               ""required"":[""attachmentId"",""elementHandle""],""properties"":{
                 ""attachmentId"":{""type"":""string"",""format"":""uuid""},
                 ""elementHandle"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""}
               }}", readOnly: true, idempotent: true),
        Define(ActionName, "Request one-time local approval for an available UI Automation control pattern action.",
            @"{""type"":""object"",""additionalProperties"":false,
               ""required"":[""attachmentId"",""elementHandle"",""action"",""requestId""],""properties"":{
                 ""attachmentId"":{""type"":""string"",""format"":""uuid""},
                 ""elementHandle"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""},
                 ""action"":{""type"":""string"",""enum"":[""invoke"",""set_value"",""toggle""]},
                 ""requestId"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_.-]+$""},
                 ""value"":{""type"":""string"",""maxLength"":256}
               },""oneOf"":[
                 {""properties"":{""action"":{""const"":""set_value""}},""required"":[""value""]},
                 {""properties"":{""action"":{""enum"":[""invoke"",""toggle""]}},""not"":{""required"":[""value""]}}
               ]}", readOnly: false),
    };

    public static readonly Tool[] ReadOnlyDefinitions = Array.FindAll(Definitions, tool => tool.Name != ActionName);

    private readonly McpAttachConsent consent;
    private readonly McpAuditWriter audit;

    public McpUiaTools(McpAttachConsent consent, McpAuditWriter audit)
    {
        this.consent = consent;
        this.audit = audit;
    }

    public static bool IsToolName(string? name) => name is ListName or AttachName or TreeName or InspectName or ActionName;

    public async ValueTask<CallToolResult> CallAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var auditAction = context.Params?.Name switch
        {
            ListName => McpAuditAction.ListUiaWindows,
            AttachName => McpAuditAction.RequestUiaAttach,
            TreeName => McpAuditAction.GetAutomationTree,
            InspectName => McpAuditAction.InspectUiaElement,
            ActionName => McpAuditAction.InvokeUiaElement,
            _ => McpAuditAction.Request,
        };
        var requestId = Guid.NewGuid();
        if (context.User is not { } principal || McpClientRegistry.GetClientId(principal) is not { } clientId)
        {
            return this.Error(auditAction, requestId, null, "UNAUTHENTICATED");
        }

        var arguments = context.Params?.Arguments;
        var attachmentId = Guid.Empty;
        string? cursor = null;
        McpProbeReadResult result;
        try
        {
            switch (auditAction)
            {
                case McpAuditAction.ListUiaWindows when arguments is null or { Count: 0 }:
                    result = await this.consent.ListUiaWindowsAsync(principal, cancellationToken);
                    break;
                case McpAuditAction.RequestUiaAttach when arguments is { Count: 3 }
                    && TryReadInt32(arguments, "processId", 1, int.MaxValue, out var processId)
                    && TryReadDecimal(arguments, "processCreationTime", NumberStyles.None, out var creationTime)
                    && creationTime > 0 && creationTime <= MaximumFileTime
                    && TryReadDecimal(arguments, "windowHandle", NumberStyles.AllowLeadingSign, out var windowHandle)
                    && windowHandle != 0:
                    result = await this.consent.RequestUiaAttachAsync(requestId, clientId, principal,
                        processId, creationTime, windowHandle, cancellationToken);
                    break;
                case McpAuditAction.GetAutomationTree when arguments is not null
                    && TryReadTree(arguments, out attachmentId, out var root, out var depth, out var pageSize, out cursor):
                    result = await this.consent.ReadUiaAsync(principal, attachmentId,
                        new UiaWorkerRequest("tree", ElementId: root, Depth: depth, PageSize: pageSize, Cursor: cursor), cancellationToken);
                    break;
                case McpAuditAction.InspectUiaElement when arguments is { Count: 2 }
                    && TryReadAttachment(arguments, out attachmentId)
                    && ReadText(arguments, "elementHandle") is { } inspectHandle && McpWriteControl.IsToken(inspectHandle):
                    result = await this.consent.ReadUiaAsync(principal, attachmentId,
                        new UiaWorkerRequest("inspect", ElementId: inspectHandle), cancellationToken);
                    break;
                case McpAuditAction.InvokeUiaElement when arguments is not null
                    && TryReadAction(arguments, out attachmentId, out var handle, out var action, out var callerRequestId, out var value):
                    result = await this.consent.RequestUiaWriteAsync(requestId, clientId, principal, attachmentId,
                        handle, action, callerRequestId, value, cancellationToken);
                    break;
                default:
                    return this.Error(auditAction, requestId, clientId, BridgeErrorCodes.InvalidValue);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return this.Error(auditAction, requestId, clientId, BridgeErrorCodes.Cancelled);
        }

        if (result.ErrorCode is not null || result.Data is null)
        {
            return this.Error(auditAction, requestId, clientId, result.ErrorCode ?? BridgeErrorCodes.InspectorError,
                attachmentId == Guid.Empty ? null : attachmentId, cursor is not null);
        }

        if (result.Data is McpUiaAttachmentData attachment)
        {
            attachmentId = attachment.AttachmentId;
        }

        this.audit.Record(auditAction, McpAuditOutcome.Succeeded, requestId, clientId);
        return McpToolResult.Create(requestId, result.Data, error: null, attachmentId == Guid.Empty ? null : attachmentId);
    }

    private static Tool Define(string name, string description, string schema, bool readOnly, bool idempotent = false)
        => new()
        {
            Name = name,
            Description = description,
            InputSchema = JsonSerializer.Deserialize<JsonElement>(schema),
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = readOnly,
                DestructiveHint = name == ActionName,
                IdempotentHint = idempotent,
                OpenWorldHint = false,
            },
        };

    private static bool TryReadTree(IDictionary<string, JsonElement> arguments, out Guid attachmentId,
        out string? root, out int depth, out int pageSize, out string? cursor)
    {
        root = cursor = null;
        depth = pageSize = 0;
        var hasRoot = arguments.TryGetValue("root", out var rootValue);
        var hasCursor = arguments.TryGetValue("cursor", out var cursorValue);
        return TryReadAttachment(arguments, out attachmentId)
               && arguments.Count == 3 + (hasRoot ? 1 : 0) + (hasCursor ? 1 : 0)
               && TryReadInt32(arguments, "depth", 0, 6, out depth)
               && TryReadInt32(arguments, "pageSize", 1, 50, out pageSize)
               && TryReadOptionalToken(rootValue, out root)
               && TryReadOptionalToken(cursorValue, out cursor);
    }

    private static bool TryReadAction(IDictionary<string, JsonElement> arguments, out Guid attachmentId,
        out string elementHandle, out string action, out string callerRequestId, out string? value)
    {
        elementHandle = ReadText(arguments, "elementHandle") ?? string.Empty;
        action = ReadText(arguments, "action") ?? string.Empty;
        callerRequestId = ReadText(arguments, "requestId") ?? string.Empty;
        value = ReadText(arguments, "value");
        var validAction = action switch
        {
            "set_value" => arguments.Count == 5 && value is { Length: <= McpWriteControl.MaximumStringValueLength },
            "invoke" or "toggle" => arguments.Count == 4 && !arguments.ContainsKey("value"),
            _ => false,
        };
        return TryReadAttachment(arguments, out attachmentId)
               && McpWriteControl.IsToken(elementHandle) && McpWriteControl.IsToken(callerRequestId, allowDot: true) && validAction;
    }

    private static bool TryReadAttachment(IDictionary<string, JsonElement> arguments, out Guid attachmentId)
    {
        attachmentId = Guid.Empty;
        return ReadText(arguments, "attachmentId") is { Length: 36 } id
               && Guid.TryParseExact(id, "D", out attachmentId) && attachmentId != Guid.Empty
               && string.Equals(id, attachmentId.ToString("D"), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadInt32(IDictionary<string, JsonElement> arguments, string name, int minimum, int maximum, out int value)
    {
        value = 0;
        return arguments.TryGetValue(name, out var raw) && raw.ValueKind == JsonValueKind.Number
               && raw.TryGetInt32(out value) && value >= minimum && value <= maximum;
    }

    private static bool TryReadDecimal(IDictionary<string, JsonElement> arguments, string name, NumberStyles style, out long value)
    {
        value = 0;
        return ReadText(arguments, name) is { Length: >= 1 and <= 20 } text
               && long.TryParse(text, style, CultureInfo.InvariantCulture, out value)
               && text == value.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryReadOptionalToken(JsonElement input, out string? value)
    {
        value = ReadText(input);
        return input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || McpWriteControl.IsToken(value);
    }

    private static string? ReadText(IDictionary<string, JsonElement> arguments, string name)
        => arguments.TryGetValue(name, out var value) ? ReadText(value) : null;

    private static string? ReadText(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try
        {
            return value.GetString();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // JsonElement can defer validation of escaped strings until they are read.
            return null;
        }
    }

    private CallToolResult Error(McpAuditAction action, Guid requestId, Guid? clientId, string code,
        Guid? attachmentId = null, bool usedCursor = false)
    {
        var (message, outcome, retryable) = code switch
        {
            "UNAUTHENTICATED" => ("A paired client is required.", McpAuditOutcome.Denied, false),
            "CLIENT_DISCONNECTED" => ("The client pairing ended.", McpAuditOutcome.Denied, false),
            "PERMISSION_DENIED" => ("UI Automation access or local approval was denied.", McpAuditOutcome.Denied, false),
            "ACCESS_DENIED" => ("Windows denied access to the UI Automation target.", McpAuditOutcome.Denied, false),
            "CONSENT_BUSY" => ("Another request is awaiting local approval or completing its operation.", McpAuditOutcome.ConsentBusy, true),
            BridgeErrorCodes.InvalidValue => ("Arguments must match the tool schema and the original request ID payload.", McpAuditOutcome.InvalidValue, false),
            "INVALID_CURSOR" => ("The UI Automation continuation is unavailable for this request.", McpAuditOutcome.StaleCursor, false),
            BridgeErrorCodes.TargetNotAttached => ("The attachment is unavailable to this client.", McpAuditOutcome.TargetNotAttached, false),
            BridgeErrorCodes.TargetExited => ("The selected UI Automation window or its process is no longer available.", McpAuditOutcome.TargetExited, false),
            "WINDOW_NOT_FOUND" => ("The UI Automation window is unavailable.", McpAuditOutcome.TargetExited, false),
            BridgeErrorCodes.StaleHandle => ("The UI Automation element handle is no longer available.", McpAuditOutcome.StaleHandle, false),
            BridgeErrorCodes.TargetChanged => ("The element changed after the action was prepared.", McpAuditOutcome.TargetChanged, false),
            BridgeErrorCodes.NotSupported => ("The requested UI Automation operation is unavailable for this element.", McpAuditOutcome.InspectorError, false),
            "ELEMENT_NOT_ENABLED" => ("The element is disabled.", McpAuditOutcome.InspectorError, false),
            BridgeErrorCodes.Cancelled => ("The UI Automation request was cancelled.", McpAuditOutcome.Cancelled, false),
            BridgeErrorCodes.Timeout => ("The UI Automation request exceeded its deadline.", McpAuditOutcome.TimedOut, !usedCursor),
            BridgeErrorCodes.RateLimited => ("The UI Automation request exceeds the current resource limits.", McpAuditOutcome.RateLimited, false),
            "ACTION_OUTCOME_UNKNOWN" => ("The action may have been dispatched. Inspect the target state before requesting a new action.", McpAuditOutcome.InspectorError, false),
            _ => ("The UI Automation operation could not be completed.", McpAuditOutcome.InspectorError, false),
        };
        this.audit.Record(action, outcome, requestId, clientId);
        return McpToolResult.Create(requestId, data: null, new McpToolError(code, message, retryable), attachmentId);
    }
}
