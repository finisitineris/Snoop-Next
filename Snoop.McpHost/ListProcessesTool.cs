namespace Snoop;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

[SupportedOSPlatform("windows")]
internal sealed class ListProcessesTool
{
    private const string ToolName = "list_processes";
    private const int DefaultPageSize = 25;
    private const int MaximumPageSize = 100;
    private const int MaximumQueryLength = 128;
    private const int MaximumCursors = 16;
    private static readonly TimeSpan CursorLifetime = TimeSpan.FromSeconds(30);

    private static readonly Tool Definition = new()
    {
        Name = ToolName,
        Description = "List visible local WPF process candidates for the current Windows user and session.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            @"{""type"":""object"",""additionalProperties"":false,""properties"":{
                ""query"":{""type"":""string"",""maxLength"":128,""description"":""Case-insensitive process-name search.""},
                ""pageSize"":{""type"":""integer"",""minimum"":1,""maximum"":100,""default"":25},
                ""cursor"":{""type"":""string"",""description"":""Continuation token from the previous page; the same query is reused when omitted.""}
            }}"),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = true,
            DestructiveHint = false,
            OpenWorldHint = false,
        },
    };

    private readonly WindowsTargetDiscovery discovery = new();
    private readonly McpAuditWriter audit;
    private readonly Dictionary<string, Continuation> cursors = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private int capturing;

    public ListProcessesTool(McpAuditWriter audit)
    {
        this.audit = audit;
    }

    public static ValueTask<ListToolsResult> ListAsync(
        RequestContext<ListToolsRequestParams> context, CancellationToken cancellationToken)
        => ValueTask.FromResult(new ListToolsResult { Tools = new[] { Definition } });

    public ValueTask<CallToolResult> CallAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        if (context.User is not { } principal || McpClientRegistry.GetClientId(principal) is not { } clientId)
        {
            this.audit.Record(McpAuditAction.Request, McpAuditOutcome.Denied);
            throw new McpProtocolException("A paired client is required.", McpErrorCode.InvalidRequest);
        }

        if (context.Params?.Name != ToolName)
        {
            this.audit.Record(McpAuditAction.Request, McpAuditOutcome.InvalidValue, clientId: clientId);
            throw new McpProtocolException("Unknown tool.", McpErrorCode.InvalidParams);
        }

        try
        {
            if (!TryReadArguments(context.Params.Arguments, out var query, out var pageSize, out var cursor))
            {
                return ValueTask.FromResult(this.Error(clientId, "INVALID_VALUE", "Expected a process query, page size from 1 to 100, and optional cursor."));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(cursor is null
                ? this.Capture(principal, clientId, query ?? string.Empty, pageSize, cancellationToken)
                : this.Continue(principal, clientId, cursor, query, pageSize, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.audit.Record(McpAuditAction.ListProcesses, McpAuditOutcome.Cancelled, clientId: clientId);
            throw;
        }
        catch
        {
            this.audit.Record(McpAuditAction.ListProcesses, McpAuditOutcome.InspectorError, clientId: clientId);
            throw;
        }
    }

    private CallToolResult Capture(
        ClaimsPrincipal principal, Guid clientId, string query, int pageSize, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref this.capturing, 1, 0) != 0)
        {
            return this.Error(clientId, "RATE_LIMITED", "Process discovery is already running.", retryable: true);
        }

        try
        {
            var snapshot = this.discovery.Capture(query, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var capturedUtc = DateTimeOffset.UtcNow;
            var capturedAt = Stopwatch.GetTimestamp();
            lock (this.gate)
            {
                var continuation = new Continuation(principal, query, snapshot, capturedUtc, capturedAt, 0);
                return this.Result(clientId, this.Page(continuation, pageSize), error: null);
            }
        }
        catch (Win32Exception)
        {
            return this.Error(clientId, "INSPECTOR_ERROR", "Windows process discovery is unavailable.", retryable: true);
        }
        finally
        {
            Volatile.Write(ref this.capturing, 0);
        }
    }

    private CallToolResult Continue(
        ClaimsPrincipal principal, Guid clientId, string cursor, string? query, int pageSize, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            this.RemoveExpiredCursors();
            // Each registration has its own principal, even if a client ID is reissued.
            if (cursor.Length != 32
                || !this.cursors.TryGetValue(cursor, out var continuation)
                || !ReferenceEquals(continuation.Principal, principal)
                || (query is not null && !string.Equals(query, continuation.Query, StringComparison.OrdinalIgnoreCase)))
            {
                return this.Error(clientId, "STALE_HANDLE", "The discovery cursor is unavailable for this request.");
            }

            this.cursors.Remove(cursor);
            return this.Result(clientId, this.Page(continuation, pageSize), error: null);
        }
    }

    private DiscoveryPage Page(Continuation continuation, int pageSize)
    {
        var items = continuation.Snapshot.Candidates.Skip(continuation.Offset).Take(pageSize).ToArray();
        var nextOffset = continuation.Offset + items.Length;
        string? cursor = null;
        if (nextOffset < continuation.Snapshot.Candidates.Count)
        {
            this.RemoveExpiredCursors();
            if (this.cursors.Count == MaximumCursors)
            {
                var oldest = this.cursors.MinBy(value => value.Value.CapturedAt);
                this.cursors.Remove(oldest.Key);
            }

            cursor = Guid.NewGuid().ToString("N");
            this.cursors.Add(cursor, continuation with { Offset = nextOffset });
        }

        return new DiscoveryPage(items, cursor, continuation.CapturedUtc, cursor is not null || continuation.Snapshot.Partial);
    }

    private void RemoveExpiredCursors()
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var cursor in this.cursors)
        {
            if (Stopwatch.GetElapsedTime(cursor.Value.CapturedAt, now) >= CursorLifetime)
            {
                // Dictionary removal does not invalidate enumeration on the Host's .NET runtime.
                this.cursors.Remove(cursor.Key);
            }
        }
    }

    private static bool TryReadArguments(
        IDictionary<string, JsonElement>? arguments, out string? query, out int pageSize, out string? cursor)
    {
        query = null;
        pageSize = DefaultPageSize;
        cursor = null;
        if (arguments is null)
        {
            return true;
        }

        try
        {
            foreach (var (name, value) in arguments)
            {
                switch (name)
                {
                    case "query" when value.ValueKind == JsonValueKind.String
                                      && value.GetString() is { Length: <= MaximumQueryLength } term
                                      && !term.Any(char.IsControl):
                        query = term.Trim();
                        break;
                    case "pageSize" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var size)
                                         && size is >= 1 and <= MaximumPageSize:
                        pageSize = size;
                        break;
                    case "cursor" when value.ValueKind == JsonValueKind.String:
                        cursor = value.GetString();
                        break;
                    default:
                        return false;
                }
            }

            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private CallToolResult Error(Guid clientId, string code, string message, bool retryable = false)
        => this.Result(clientId, page: null, new ToolError(code, message, retryable));

    private CallToolResult Result(Guid clientId, DiscoveryPage? page, ToolError? error)
    {
        var requestId = Guid.NewGuid();
        var output = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = "1.0",
            requestId = requestId.ToString("N"),
            attachmentId = (string?)null,
            ok = error is null,
            data = page,
            error,
        }, JsonSerializerOptions.Web);
        this.audit.Record(McpAuditAction.ListProcesses, error?.Code switch
        {
            null => McpAuditOutcome.Succeeded,
            "INVALID_VALUE" => McpAuditOutcome.InvalidValue,
            "STALE_HANDLE" => McpAuditOutcome.StaleCursor,
            "RATE_LIMITED" => McpAuditOutcome.RateLimited,
            _ => McpAuditOutcome.InspectorError,
        }, requestId, clientId);
        return new CallToolResult
        {
            IsError = error is not null,
            StructuredContent = output,
            Content = new[] { new TextContentBlock { Text = output.GetRawText() } },
        };
    }

    private sealed record Continuation(
        ClaimsPrincipal Principal, string Query, DiscoverySnapshot Snapshot, DateTimeOffset CapturedUtc, long CapturedAt, int Offset);

    private sealed record DiscoveryPage(
        IReadOnlyList<DiscoveryCandidate> Items, string? NextCursor, DateTimeOffset CapturedUtc, bool Partial);

    private sealed record ToolError(string Code, string Message, bool Retryable);
}
