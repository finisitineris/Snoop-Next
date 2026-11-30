namespace Snoop;

using System;
using System.Globalization;

internal enum McpAuditAction
{
    Request,
    ListProcesses,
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
}

internal sealed class McpAuditEntry
{
    public const int Capacity = 128;
    private const string Prefix = "AUDIT1";
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    public McpAuditEntry(DateTimeOffset timestampUtc, McpAuditAction action, McpAuditOutcome outcome, Guid requestId)
    {
        this.TimestampUtc = timestampUtc.ToUniversalTime();
        this.Action = action;
        this.Outcome = outcome;
        this.RequestId = requestId;
    }

    public DateTimeOffset TimestampUtc { get; }

    public McpAuditAction Action { get; }

    public McpAuditOutcome Outcome { get; }

    public Guid RequestId { get; }

    public string ToWireLine()
        => string.Join("\t", Prefix, this.TimestampUtc.ToString(TimestampFormat, CultureInfo.InvariantCulture),
            this.Action.ToString(), this.Outcome.ToString(), this.RequestId.ToString("N"));

    public static McpAuditEntry? Parse(string line)
    {
        if (line.Length > 128)
        {
            return null;
        }

        var fields = line.Split('\t');
        if (fields.Length != 5 || fields[0] != Prefix
            || !DateTimeOffset.TryParseExact(fields[1], TimestampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp)
            || !Enum.TryParse<McpAuditAction>(fields[2], out var action)
            || !Enum.IsDefined(typeof(McpAuditAction), action)
            || fields[2] != action.ToString()
            || !Enum.TryParse<McpAuditOutcome>(fields[3], out var outcome)
            || !Enum.IsDefined(typeof(McpAuditOutcome), outcome)
            || fields[3] != outcome.ToString()
            || !Guid.TryParseExact(fields[4], "N", out var requestId)
            || requestId == Guid.Empty || fields[4] != requestId.ToString("N"))
        {
            return null;
        }

        return new McpAuditEntry(timestamp, action, outcome, requestId);
    }
}
