namespace Snoop;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Snoop.Bridge.Contracts;

internal sealed class VisualTreeTool
{
    public const string Name = "get_visual_tree";

    public static readonly Tool Definition = new()
    {
        Name = Name,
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

    private readonly McpAttachConsent attachments;
    private readonly McpAuditWriter audit;

    public VisualTreeTool(McpAttachConsent attachments, McpAuditWriter audit)
    {
        this.attachments = attachments;
        this.audit = audit;
    }

    public async ValueTask<CallToolResult> CallAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        if (context.User is not { } principal || McpClientRegistry.GetClientId(principal) is not { } clientId)
        {
            return this.Error(requestId, clientId: null, "UNAUTHENTICATED");
        }

        var correlation = requestId.ToString("N");
        if (!TryBuildRequest(context.Params?.Arguments, correlation, out var request, out var frame))
        {
            return this.Error(requestId, clientId, BridgeErrorCodes.InvalidValue);
        }

        var attachmentId = request.AttachmentId;
        if (this.attachments.FindProbe(principal, attachmentId) is not { } session)
        {
            return this.Error(requestId, clientId, BridgeErrorCodes.TargetNotAttached);
        }

        CallToolResult? response = null;
        string? errorCode;
        try
        {
            var result = await session.ReadAsync(request, frame, cancellationToken);
            errorCode = result.ErrorCode;
            if (result.Page is { } page)
            {
                response = McpToolResult.Create(requestId, page, error: null, attachmentId);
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
            return this.Error(requestId, clientId, BridgeErrorCodes.Cancelled);
        }

        // The authenticated read may complete concurrently with revocation or replacement.
        // Check the exact session again before returning any tree data or handles.
        if (!ReferenceEquals(this.attachments.FindProbe(principal, attachmentId), session))
        {
            return this.Error(requestId, clientId, BridgeErrorCodes.TargetNotAttached);
        }

        if (response is null)
        {
            var code = errorCode ?? BridgeErrorCodes.InspectorError;
            return this.Error(requestId, clientId, code, attachmentId,
                allowRetry: request.Cursor is null || code == BridgeErrorCodes.RateLimited);
        }

        this.audit.Record(McpAuditAction.GetVisualTree, McpAuditOutcome.Succeeded, requestId, clientId);
        return response;
    }

    private static bool TryBuildRequest(IDictionary<string, JsonElement>? arguments,
        string requestId, [NotNullWhen(true)] out VisualTreeReadRequest? request, out byte[] frame)
    {
        request = null;
        frame = Array.Empty<byte>();
        try
        {
            request = ReadArguments(arguments, requestId);
            if (request is null)
            {
                return false;
            }

            frame = IpcRequestCodec.Encode(request);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // The bridge codec also enforces the limits and token syntax advertised by the tool.
            return false;
        }
    }

    private static VisualTreeReadRequest? ReadArguments(IDictionary<string, JsonElement>? arguments, string requestId)
    {
        if (arguments is null
            || !arguments.TryGetValue("attachmentId", out var id) || id.ValueKind != JsonValueKind.String
            || id.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var attachmentId)
            || !string.Equals(text, attachmentId.ToString("D"), StringComparison.OrdinalIgnoreCase)
            || !arguments.TryGetValue("depth", out var depth) || depth.ValueKind != JsonValueKind.Number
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

        return new VisualTreeReadRequest(
            requestId, attachmentId, DateTimeOffset.UtcNow.AddSeconds(5), maxDepth, pageSize, rootHandle, cursorToken);
    }

    private static bool TryReadOptionalText(JsonElement input, out string? value)
    {
        value = input.ValueKind == JsonValueKind.String ? input.GetString() : null;
        return input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || value is not null;
    }

    private CallToolResult Error(Guid requestId, Guid? clientId, string code, Guid? attachmentId = null, bool allowRetry = true)
    {
        var (message, retryable, outcome) = code switch
        {
            "UNAUTHENTICATED" => ("A paired client is required.", false, McpAuditOutcome.Denied),
            BridgeErrorCodes.InvalidValue => ("Expected an attachment ID, a depth from 0 to 6, and a page size from 1 to 250.", false, McpAuditOutcome.InvalidValue),
            BridgeErrorCodes.TargetNotAttached => ("The attachment is unavailable to this client.", false, McpAuditOutcome.TargetNotAttached),
            BridgeErrorCodes.StaleHandle => ("The root handle or continuation is no longer available.", false, McpAuditOutcome.StaleHandle),
            BridgeErrorCodes.TargetExited => ("The attached WPF target exited.", false, McpAuditOutcome.TargetExited),
            BridgeErrorCodes.RateLimited => ("The Probe cannot accept another visual tree read right now.", true, McpAuditOutcome.RateLimited),
            BridgeErrorCodes.Timeout => ("The visual tree read timed out.", true, McpAuditOutcome.TimedOut),
            BridgeErrorCodes.Cancelled => ("The visual tree read was cancelled.", false, McpAuditOutcome.Cancelled),
            BridgeErrorCodes.NotSupported => ("The Probe does not support this request.", false, McpAuditOutcome.InspectorError),
            _ => ("The Probe could not read the visual tree.", true, McpAuditOutcome.InspectorError),
        };
        this.audit.Record(McpAuditAction.GetVisualTree, outcome, requestId, clientId);
        return McpToolResult.Create(requestId, data: null, new McpToolError(code, message, retryable && allowRetry), attachmentId);
    }
}
