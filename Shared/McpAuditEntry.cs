namespace Snoop;

using System;
using System.Globalization;

internal enum McpAuditAction
{
    Request,
    ListProcesses,
    RequestAttach,
    GetVisualTree,
    InspectElement,
    GetProperties,
    SetProperty,
    InvokeElement,
    ListUiaWindows,
    RequestUiaAttach,
    GetAutomationTree,
    InspectUiaElement,
    InvokeUiaElement,
}

internal enum McpAuditOutcome
{
    Succeeded,
    Denied,
    InvalidValue,
    StaleCursor,
    RateLimited,
    InspectorError,
    Cancelled,
    Approved,
    ConsentBusy,
    TargetExited,
    TimedOut,
    TargetNotAttached,
    StaleHandle,
    TargetChanged,
}

internal sealed class McpAuditEntry
{
    public const int Capacity = 128;
    private const string Prefix = "AUDIT2";
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    public McpAuditEntry(DateTimeOffset timestampUtc, McpAuditAction action, McpAuditOutcome outcome, Guid requestId, Guid? clientId)
    {
        this.TimestampUtc = timestampUtc.ToUniversalTime();
        this.Action = action;
        this.Outcome = outcome;
        this.RequestId = requestId;
        this.ClientId = clientId;
    }

    public DateTimeOffset TimestampUtc { get; }

    public McpAuditAction Action { get; }

    public McpAuditOutcome Outcome { get; }

    public Guid RequestId { get; }

    public Guid? ClientId { get; }

    public string ToWireLine()
        => string.Join("\t", Prefix, this.TimestampUtc.ToString(TimestampFormat, CultureInfo.InvariantCulture),
            this.Action.ToString(), this.Outcome.ToString(), this.RequestId.ToString("N"), this.ClientId?.ToString("N") ?? "-");

    public static McpAuditEntry? Parse(string line)
    {
        if (line.Length > 160)
        {
            return null;
        }

        var fields = line.Split('\t');
        if (fields.Length != 6 || fields[0] != Prefix
            || !DateTimeOffset.TryParseExact(fields[1], TimestampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp)
            || !Enum.TryParse<McpAuditAction>(fields[2], out var action)
            || !Enum.IsDefined(typeof(McpAuditAction), action)
            || fields[2] != action.ToString()
            || !Enum.TryParse<McpAuditOutcome>(fields[3], out var outcome)
            || !Enum.IsDefined(typeof(McpAuditOutcome), outcome)
            || fields[3] != outcome.ToString()
            || !McpHostControl.TryParseId(fields[4], out var requestId))
        {
            return null;
        }

        if (fields[5] == "-")
        {
            return new McpAuditEntry(timestamp, action, outcome, requestId, clientId: null);
        }

        return McpHostControl.TryParseId(fields[5], out var clientId)
            ? new McpAuditEntry(timestamp, action, outcome, requestId, clientId)
            : null;
    }
}
