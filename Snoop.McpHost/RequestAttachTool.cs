namespace Snoop;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

[SupportedOSPlatform("windows")]
internal sealed class RequestAttachTool
{
    public const string Name = "request_attach";

    public static readonly Tool Definition = new()
    {
        Name = Name,
        Description = "Ask the Snoop launcher to approve and attach to this WPF target, then establish a read-only Probe session.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            @"{""type"":""object"",""additionalProperties"":false,
               ""required"":[""processId"",""processStartUtc"",""requestId""],""properties"":{
                 ""processId"":{""type"":""integer"",""minimum"":1,""maximum"":2147483647},
                 ""processStartUtc"":{""type"":""string"",""format"":""date-time"",""description"":""Exact UTC start time from list_processes.""},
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

    private static readonly string[] UtcFormats = { "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF" };
    private readonly WindowsTargetDiscovery discovery = new();
    private readonly McpAttachConsent consent;
    private readonly McpClientRegistry clients;
    private readonly McpAuditWriter audit;

    public RequestAttachTool(McpAttachConsent consent, McpClientRegistry clients, McpAuditWriter audit)
    {
        this.consent = consent;
        this.clients = clients;
        this.audit = audit;
    }

    public async ValueTask<CallToolResult> CallAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var correlationId = Guid.NewGuid();
        if (context.User is not { } principal || McpClientRegistry.GetClientId(principal) is not { } clientId)
        {
            return this.Error(correlationId, null, McpAuditOutcome.Denied, "UNAUTHENTICATED", "A paired client is required.");
        }

        if (!TryReadArguments(context.Params?.Arguments, out var pid, out var creationTime))
        {
            return this.Error(correlationId, clientId, McpAuditOutcome.InvalidValue, "INVALID_VALUE",
                "A process ID, exact process start in UTC, and request ID are required.");
        }

        McpAttachOutcome outcome;
        try
        {
            if (!this.clients.IsCurrent(principal))
            {
                outcome = McpAttachOutcome.ClientDisconnected;
            }
            else if (this.discovery.Find(pid, creationTime, cancellationToken) is null)
            {
                outcome = McpAttachOutcome.TargetExited;
            }
            else
            {
                var result = await this.consent.RequestAsync(
                    new McpAttachRequest(correlationId, clientId, pid, creationTime), principal,
                    token => this.discovery.Find(pid, creationTime, token), cancellationToken);
                outcome = result.Outcome;
                if (result is { Outcome: McpAttachOutcome.Attached, Target: { } target, AttachmentId: { } attachmentId })
                {
                    var capabilities = new List<string> { "visual_tree" };
                    if (result.SupportsElementInspection)
                    {
                        capabilities.Add(McpProbeReadTools.InspectElementName);
                    }

                    if (result.SupportsPropertyReads)
                    {
                        capabilities.Add(McpProbeReadTools.GetPropertiesName);
                    }

                    this.audit.Record(McpAuditAction.RequestAttach, McpAuditOutcome.Succeeded, correlationId, clientId);
                    return McpToolResult.Create(correlationId, new
                    {
                        state = "attached",
                        processId = target.Pid,
                        processStartUtc = target.ProcessStartUtc,
                        architecture = target.Architecture,
                        capabilities,
                    }, error: null, attachmentId);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = McpAttachOutcome.Cancelled;
        }
        catch (Win32Exception)
        {
            outcome = McpAttachOutcome.Unavailable;
        }

        return outcome switch
        {
            McpAttachOutcome.Denied => this.Error(correlationId, clientId, McpAuditOutcome.Denied,
                "PERMISSION_DENIED", "The launcher declined the request."),
            McpAttachOutcome.Busy => this.Error(correlationId, clientId, McpAuditOutcome.ConsentBusy,
                "CONSENT_BUSY", "The launcher is reviewing another request.", retryable: true),
            McpAttachOutcome.TargetExited => this.Error(correlationId, clientId, McpAuditOutcome.TargetExited,
                "TARGET_EXITED", "The requested WPF process instance is unavailable."),
            McpAttachOutcome.ClientDisconnected => this.Error(correlationId, clientId, McpAuditOutcome.Cancelled,
                "CLIENT_DISCONNECTED", "The requesting client is no longer paired."),
            McpAttachOutcome.Cancelled => this.Error(correlationId, clientId, McpAuditOutcome.Cancelled,
                "CANCELLED", "The request was cancelled."),
            McpAttachOutcome.TimedOut => this.Error(correlationId, clientId, McpAuditOutcome.TimedOut,
                "TIMEOUT", "Approval or Probe startup did not complete before its deadline.", retryable: true),
            _ => this.Error(correlationId, clientId, McpAuditOutcome.InspectorError,
                "INSPECTOR_ERROR", "The launcher could not establish a Probe session.", retryable: true),
        };
    }

    private static bool TryReadArguments(IDictionary<string, JsonElement>? arguments, out int pid, out long creationTime)
    {
        pid = 0;
        creationTime = 0;
        if (arguments is not { Count: 3 }
            || !arguments.TryGetValue("processId", out var processId) || processId.ValueKind != JsonValueKind.Number
            || !processId.TryGetInt32(out pid) || pid <= 0
            || !arguments.TryGetValue("processStartUtc", out var start) || start.ValueKind != JsonValueKind.String
            || start.GetString() is not { Length: >= 20 and <= 33 } utc
            || !arguments.TryGetValue("requestId", out var id) || id.ValueKind != JsonValueKind.String
            || id.GetString() is not { Length: > 0 and <= 128 } callerId
            || !callerId.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-'))
        {
            return false;
        }

        var clock = utc.EndsWith('Z') ? utc.AsSpan(0, utc.Length - 1)
            : utc.EndsWith("+00:00", StringComparison.Ordinal) ? utc.AsSpan(0, utc.Length - 6)
            : ReadOnlySpan<char>.Empty;
        if (!DateTime.TryParseExact(clock, UtcFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            || parsed <= DateTime.FromFileTimeUtc(0))
        {
            return false;
        }

        creationTime = parsed.ToFileTimeUtc();
        return true;
    }

    private CallToolResult Error(Guid requestId, Guid? clientId, McpAuditOutcome outcome, string code, string message, bool retryable = false)
    {
        this.audit.Record(McpAuditAction.RequestAttach, outcome, requestId, clientId);
        return McpToolResult.Create(requestId, data: null, new McpToolError(code, message, retryable));
    }
}
