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
    Launched,
    Attached,
}

internal sealed class McpAttachRequest
{
    public const int ConsentTimeoutSeconds = 30;
    private const string RequestPrefix = "ATTACH1";
    private const string CancelPrefix = "ATTACH_CANCEL1";
    private const string DecisionPrefix = "ATTACH_RESULT1";
    private const string StartPrefix = "ATTACH_START1";
    private const string LaunchedPrefix = "ATTACH_LAUNCHED1";
    private const string ReadyPrefix = "ATTACH_READY1";
    private static readonly long MaximumFileTime = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc();

    public McpAttachRequest(Guid requestId, Guid clientId, int processId, long processCreationTime, long? windowHandle = null)
    {
        this.RequestId = requestId;
        this.ClientId = clientId;
        this.ProcessId = processId;
        this.ProcessCreationTime = processCreationTime;
        this.WindowHandle = windowHandle;
    }

    public Guid RequestId { get; }

    public Guid ClientId { get; }

    public int ProcessId { get; }

    public long ProcessCreationTime { get; }

    public long? WindowHandle { get; }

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
        => TryParseRequestId(line, CancelPrefix, out requestId);

    public static string FormatReady(Guid requestId) => ReadyPrefix + "\t" + requestId.ToString("N");

    public static bool TryParseReady(string line, out Guid requestId)
        => TryParseRequestId(line, ReadyPrefix, out requestId);

    public static string FormatLaunch(Guid requestId, Guid attachmentId)
        => string.Join("\t", StartPrefix, requestId.ToString("N"), attachmentId.ToString("N"));

    public static bool TryParseLaunch(string line, out Guid requestId, out Guid attachmentId)
    {
        requestId = Guid.Empty;
        attachmentId = Guid.Empty;
        if (line.Length != StartPrefix.Length + 66 || !line.StartsWith(StartPrefix + "\t", StringComparison.Ordinal))
        {
            return false;
        }

        var fields = line.Split('\t');
        return fields.Length == 3 && McpHostControl.TryParseId(fields[1], out requestId)
               && McpHostControl.TryParseId(fields[2], out attachmentId);
    }

    public static string FormatLaunched(Guid requestId, McpAttachOutcome outcome)
        => string.Join("\t", LaunchedPrefix, requestId.ToString("N"), outcome.ToString());

    public static bool TryParseLaunched(string line, out Guid requestId, out McpAttachOutcome outcome)
        => TryParseOutcome(line, LaunchedPrefix, out requestId, out outcome)
           && outcome is McpAttachOutcome.Launched or McpAttachOutcome.Busy or McpAttachOutcome.TargetExited
               or McpAttachOutcome.Cancelled or McpAttachOutcome.Unavailable;

    private static bool TryParseRequestId(string line, string prefix, out Guid requestId)
    {
        requestId = Guid.Empty;
        return line.Length == prefix.Length + 33 && line.StartsWith(prefix + "\t", StringComparison.Ordinal)
               && McpHostControl.TryParseId(line.Substring(prefix.Length + 1), out requestId);
    }

    public static string FormatDecision(Guid requestId, McpAttachOutcome outcome)
        => string.Join("\t", DecisionPrefix, requestId.ToString("N"), outcome.ToString());

    public static bool TryParseDecision(string line, out Guid requestId, out McpAttachOutcome outcome)
        => TryParseOutcome(line, DecisionPrefix, out requestId, out outcome)
           && outcome is McpAttachOutcome.Approved or McpAttachOutcome.Denied or McpAttachOutcome.Busy
               or McpAttachOutcome.TargetExited or McpAttachOutcome.Cancelled or McpAttachOutcome.Unavailable;

    private static bool TryParseOutcome(string line, string prefix, out Guid requestId, out McpAttachOutcome outcome)
    {
        requestId = Guid.Empty;
        outcome = McpAttachOutcome.Unavailable;
        if (line.Length > 64 || !line.StartsWith(prefix + "\t", StringComparison.Ordinal))
        {
            return false;
        }

        var fields = line.Split('\t');
        return fields.Length == 3 && McpHostControl.TryParseId(fields[1], out requestId)
               && Enum.TryParse(fields[2], out outcome) && outcome.ToString() == fields[2];
    }
}
