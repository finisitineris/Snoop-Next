namespace Snoop;

using System;
using System.Globalization;

internal enum McpAttachOutcome
{
    Approved,
    Denied,
    Busy,
    TargetExited,
    Cancelled,
    TimedOut,
    Unavailable,
    ClientDisconnected,
}

internal sealed class McpAttachRequest
{
    public const int ConsentTimeoutSeconds = 30;
    private const string RequestPrefix = "ATTACH1";
    private const string CancelPrefix = "ATTACH_CANCEL1";
    private const string DecisionPrefix = "ATTACH_RESULT1";
    private static readonly long MaximumFileTime = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc();

    public McpAttachRequest(Guid requestId, Guid clientId, int processId, long processCreationTime)
    {
        this.RequestId = requestId;
        this.ClientId = clientId;
        this.ProcessId = processId;
        this.ProcessCreationTime = processCreationTime;
    }

    public Guid RequestId { get; }

    public Guid ClientId { get; }

    public int ProcessId { get; }

    public long ProcessCreationTime { get; }

    public string ToWireLine()
        => string.Join("\t", RequestPrefix, this.RequestId.ToString("N"), this.ClientId.ToString("N"),
            this.ProcessId.ToString(CultureInfo.InvariantCulture), this.ProcessCreationTime.ToString(CultureInfo.InvariantCulture));

    public static McpAttachRequest? Parse(string line)
    {
        if (line.Length > 112 || !line.StartsWith(RequestPrefix + "\t", StringComparison.Ordinal))
        {
            return null;
        }

        var fields = line.Split('\t');
        return fields.Length == 5 && McpHostControl.TryParseId(fields[1], out var requestId)
               && McpHostControl.TryParseId(fields[2], out var clientId)
               && int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
               && pid > 0 && fields[3] == pid.ToString(CultureInfo.InvariantCulture)
               && long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var created)
               && created > 0 && created <= MaximumFileTime && fields[4] == created.ToString(CultureInfo.InvariantCulture)
            ? new McpAttachRequest(requestId, clientId, pid, created)
            : null;
    }

    public static string FormatCancel(Guid requestId) => CancelPrefix + "\t" + requestId.ToString("N");

    public static bool TryParseCancel(string line, out Guid requestId)
    {
        requestId = Guid.Empty;
        return line.Length == CancelPrefix.Length + 33 && line.StartsWith(CancelPrefix + "\t", StringComparison.Ordinal)
               && McpHostControl.TryParseId(line.Substring(CancelPrefix.Length + 1), out requestId);
    }

    public static string FormatDecision(Guid requestId, McpAttachOutcome outcome)
        => string.Join("\t", DecisionPrefix, requestId.ToString("N"), outcome.ToString());

    public static bool TryParseDecision(string line, out Guid requestId, out McpAttachOutcome outcome)
    {
        requestId = Guid.Empty;
        outcome = McpAttachOutcome.Unavailable;
        if (line.Length > 64 || !line.StartsWith(DecisionPrefix + "\t", StringComparison.Ordinal))
        {
            return false;
        }

        var fields = line.Split('\t');
        return fields.Length == 3 && McpHostControl.TryParseId(fields[1], out requestId)
               && Enum.TryParse(fields[2], out outcome) && outcome.ToString() == fields[2]
               && outcome is McpAttachOutcome.Approved or McpAttachOutcome.Denied or McpAttachOutcome.Busy
                   or McpAttachOutcome.TargetExited or McpAttachOutcome.Cancelled or McpAttachOutcome.Unavailable;
    }
}
