namespace Snoop;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Snoop.Bridge.Contracts;

internal sealed class McpProbeReadTools
{
    public const string VisualTreeName = "get_visual_tree";
    public const string InspectElementName = "inspect_element";
    public const string GetPropertiesName = PropertiesReadRequestCodec.Operation;

    public static readonly Tool VisualTree = new()
    {
        Name = VisualTreeName,
        Description = "Read one bounded page of the WPF visual tree from this client's approved attachment.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            @"{""type"":""object"",""additionalProperties"":false,
               ""required"":[""attachmentId"",""depth"",""pageSize""],""properties"":{
                 ""attachmentId"":{""type"":""string"",""format"":""uuid""},
                 ""depth"":{""type"":""integer"",""minimum"":0,""maximum"":6},
                 ""pageSize"":{""type"":""integer"",""minimum"":1,""maximum"":250},
                 ""root"":{""type"":[""string"",""null""],""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""},
                 ""cursor"":{""type"":[""string"",""null""],""minLength"":1,""maxLength"":256,""pattern"":""^[A-Za-z0-9_-]+$""}
               }}"),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = true,
            DestructiveHint = false,
            IdempotentHint = false,
            OpenWorldHint = false,
        },
    };

    public static readonly Tool InspectElement = new()
    {
        Name = InspectElementName,
        Description = "Read the type, name, scoped visual path and bounds of a node from this client's approved attachment.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            @"{""type"":""object"",""additionalProperties"":false,""required"":[""attachmentId"",""elementHandle""],""properties"":{
                 ""attachmentId"":{""type"":""string"",""format"":""uuid""},
                 ""elementHandle"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""}
               }}"),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = true,
            DestructiveHint = false,
            IdempotentHint = true,
            OpenWorldHint = false,
        },
    };

    public static readonly Tool GetProperties = new()
    {
        Name = GetPropertiesName,
        Description = "Read allowed WPF layout and state properties for a node in this client's approved attachment.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            @"{""type"":""object"",""additionalProperties"":false,""required"":[""attachmentId"",""elementHandle""],""properties"":{
                 ""attachmentId"":{""type"":""string"",""format"":""uuid""},
                 ""elementHandle"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""},
                 ""filter"":{""type"":[""string"",""null""],""minLength"":1,""maxLength"":64,""pattern"":""^[A-Za-z0-9_]+$""},
                 ""pageSize"":{""type"":""integer"",""minimum"":1,""maximum"":32,""default"":16}
               }}"),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = true,
            DestructiveHint = false,
            IdempotentHint = true,
            OpenWorldHint = false,
        },
    };

    private readonly McpAttachConsent attachments;
    private readonly McpAuditWriter audit;

    public McpProbeReadTools(McpAttachConsent attachments, McpAuditWriter audit)
    {
        this.attachments = attachments;
        this.audit = audit;
    }

    public async ValueTask<CallToolResult> CallAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var action = context.Params?.Name switch
        {
            InspectElementName => McpAuditAction.InspectElement,
            GetPropertiesName => McpAuditAction.GetProperties,
            _ => McpAuditAction.GetVisualTree,
        };
        var requestId = Guid.NewGuid();
        if (context.User is not { } principal || McpClientRegistry.GetClientId(principal) is not { } clientId)
        {
            return this.Error(action, requestId, clientId: null, "UNAUTHENTICATED");
        }

        var correlation = requestId.ToString("N");
        if (BuildRequest(context.Params?.Arguments, correlation, action) is not { } request)
        {
            return this.Error(action, requestId, clientId, BridgeErrorCodes.InvalidValue);
        }

        var attachmentId = request.AttachmentId;
        if (this.attachments.FindProbe(principal, attachmentId) is not { } session)
        {
            return this.Error(action, requestId, clientId, BridgeErrorCodes.TargetNotAttached);
        }

        CallToolResult? response = null;
        string? errorCode;
        try
        {
            var result = await request.Read(session, cancellationToken);
            errorCode = result.ErrorCode;
            if (result.Data is { } data)
            {
                response = McpToolResult.Create(requestId, data, error: null, attachmentId);
            }
        }
        catch (TimeoutException)
        {
            errorCode = BridgeErrorCodes.Timeout;
        }
        catch (OperationCanceledException)
        {
            errorCode = BridgeErrorCodes.Cancelled;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            errorCode = BridgeErrorCodes.InspectorError;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return this.Error(action, requestId, clientId, BridgeErrorCodes.Cancelled);
        }

        // The authenticated read may complete concurrently with revocation or replacement.
        // Check the exact session again before returning any Probe data.
        if (!ReferenceEquals(this.attachments.FindProbe(principal, attachmentId), session))
        {
            return this.Error(action, requestId, clientId, BridgeErrorCodes.TargetNotAttached);
        }

        if (response is null)
        {
            var code = errorCode ?? BridgeErrorCodes.InspectorError;
            return this.Error(action, requestId, clientId, code, attachmentId,
                allowRetry: !request.UsesCursor || code == BridgeErrorCodes.RateLimited);
        }

        this.audit.Record(action, McpAuditOutcome.Succeeded, requestId, clientId);
        return response;
    }

    private static ProbeRead? BuildRequest(IDictionary<string, JsonElement>? arguments, string requestId, McpAuditAction action)
    {
        try
        {
            if (arguments is null
                || !arguments.TryGetValue("attachmentId", out var id) || id.ValueKind != JsonValueKind.String
                || id.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var attachmentId)
                || !string.Equals(text, attachmentId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return action switch
            {
                McpAuditAction.InspectElement => BuildElementRead(arguments, requestId, attachmentId),
                McpAuditAction.GetProperties => BuildPropertiesRead(arguments, requestId, attachmentId),
                _ => BuildTreeRead(arguments, requestId, attachmentId),
            };
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // The bridge codec also enforces the limits and token syntax advertised by the tool.
            return null;
        }
    }

    private static ProbeRead? BuildElementRead(IDictionary<string, JsonElement> arguments, string requestId, Guid attachmentId)
    {
        if (arguments.Count != 2 || !arguments.TryGetValue("elementHandle", out var handle)
            || handle.ValueKind != JsonValueKind.String || handle.GetString() is not { } elementHandle)
        {
            return null;
        }

        var request = new ElementInspectRequest(requestId, attachmentId, DateTimeOffset.UtcNow.AddSeconds(5), elementHandle);
        var frame = ElementInspectRequestCodec.Encode(request);
        return new ProbeRead(attachmentId, (session, token) => session.InspectAsync(request, frame, token));
    }

    private static ProbeRead? BuildPropertiesRead(IDictionary<string, JsonElement> arguments, string requestId, Guid attachmentId)
    {
        if (!arguments.TryGetValue("elementHandle", out var handle)
            || handle.ValueKind != JsonValueKind.String || handle.GetString() is not { } elementHandle)
        {
            return null;
        }

        var hasFilter = arguments.TryGetValue("filter", out var rawFilter);
        var hasPageSize = arguments.TryGetValue("pageSize", out var rawPageSize);
        var pageSize = PropertiesReadRequestCodec.DefaultPageSize;
        if (arguments.Count != 2 + (hasFilter ? 1 : 0) + (hasPageSize ? 1 : 0)
            || !TryReadOptionalText(rawFilter, out var filter)
            || (hasPageSize && (rawPageSize.ValueKind != JsonValueKind.Number || !rawPageSize.TryGetInt32(out pageSize))))
        {
            return null;
        }

        var request = new PropertiesReadRequest(requestId, attachmentId, DateTimeOffset.UtcNow.AddSeconds(5), elementHandle, filter, pageSize);
        var frame = PropertiesReadRequestCodec.Encode(request);
        return new ProbeRead(attachmentId, (session, token) => session.ReadPropertiesAsync(request, frame, token));
    }

    private static ProbeRead? BuildTreeRead(IDictionary<string, JsonElement> arguments, string requestId, Guid attachmentId)
    {
        if (!arguments.TryGetValue("depth", out var depth) || depth.ValueKind != JsonValueKind.Number
            || !depth.TryGetInt32(out var maxDepth)
            || !arguments.TryGetValue("pageSize", out var size) || size.ValueKind != JsonValueKind.Number
            || !size.TryGetInt32(out var pageSize))
        {
            return null;
        }

        var hasRoot = arguments.TryGetValue("root", out var root);
        var hasCursor = arguments.TryGetValue("cursor", out var cursor);
        if (arguments.Count != 3 + (hasRoot ? 1 : 0) + (hasCursor ? 1 : 0)
            || !TryReadOptionalText(root, out var rootHandle) || !TryReadOptionalText(cursor, out var cursorToken))
        {
            return null;
        }

        var request = new VisualTreeReadRequest(
            requestId, attachmentId, DateTimeOffset.UtcNow.AddSeconds(5), maxDepth, pageSize, rootHandle, cursorToken);
        var frame = IpcRequestCodec.Encode(request);
        return new ProbeRead(attachmentId, (session, token) => session.ReadAsync(request, frame, token), UsesCursor: cursorToken is not null);
    }

    private static bool TryReadOptionalText(JsonElement input, out string? value)
    {
        value = input.ValueKind == JsonValueKind.String ? input.GetString() : null;
        return input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || value is not null;
    }

    private CallToolResult Error(
        McpAuditAction action, Guid requestId, Guid? clientId, string code, Guid? attachmentId = null, bool allowRetry = true)
    {
        var properties = action == McpAuditAction.GetProperties;
        var element = action == McpAuditAction.InspectElement;
        var (message, retryable, outcome) = code switch
        {
            "UNAUTHENTICATED" => ("A paired client is required.", false, McpAuditOutcome.Denied),
            BridgeErrorCodes.InvalidValue when properties => ("Expected an attachment ID, an element handle, a valid filter, and a page size from 1 to 32.", false, McpAuditOutcome.InvalidValue),
            BridgeErrorCodes.InvalidValue when element => ("Expected an attachment ID and an element handle from its visual tree.", false, McpAuditOutcome.InvalidValue),
            BridgeErrorCodes.InvalidValue => ("Expected an attachment ID, a depth from 0 to 6, and a page size from 1 to 250.", false, McpAuditOutcome.InvalidValue),
            BridgeErrorCodes.TargetNotAttached => ("The attachment is unavailable to this client.", false, McpAuditOutcome.TargetNotAttached),
            BridgeErrorCodes.StaleHandle when element || properties => ("The element handle is no longer available.", false, McpAuditOutcome.StaleHandle),
            BridgeErrorCodes.StaleHandle => ("The root handle or continuation is no longer available.", false, McpAuditOutcome.StaleHandle),
            BridgeErrorCodes.TargetExited => ("The attached WPF target exited.", false, McpAuditOutcome.TargetExited),
            BridgeErrorCodes.RateLimited => ("The Probe cannot accept another read right now.", true, McpAuditOutcome.RateLimited),
            BridgeErrorCodes.Timeout => ("The Probe read timed out.", true, McpAuditOutcome.TimedOut),
            BridgeErrorCodes.Cancelled => ("The Probe read was cancelled.", false, McpAuditOutcome.Cancelled),
            BridgeErrorCodes.NotSupported => ("The Probe does not support this request.", false, McpAuditOutcome.InspectorError),
            _ when properties => ("The Probe could not read the element's properties.", true, McpAuditOutcome.InspectorError),
            _ when element => ("The Probe could not inspect the element.", true, McpAuditOutcome.InspectorError),
            _ => ("The Probe could not read the visual tree.", true, McpAuditOutcome.InspectorError),
        };
        this.audit.Record(action, outcome, requestId, clientId);
        return McpToolResult.Create(requestId, data: null, new McpToolError(code, message, retryable && allowRetry), attachmentId);
    }

    private sealed record ProbeRead(
        Guid AttachmentId,
        Func<McpProbeSession, CancellationToken, Task<McpProbeReadResult>> Read,
        bool UsesCursor = false);
}
