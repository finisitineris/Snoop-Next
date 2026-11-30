namespace Snoop;

using System;

internal enum McpWriteDecision
{
    Denied,
    Busy,
    Cancelled,
    Unavailable,
    TargetExited,
    ApprovedOnce,
    ApprovedSession,
}

internal static class McpWriteControl
{
    public const string ScrollIntoViewAction = "scroll_into_view";
    public const int GrantLifetimeMinutes = 10;
    public const int MaximumTokenLength = 128;
    public const int MaximumStringValueLength = 256;
    public const int MaximumValuePreviewLength = (MaximumStringValueLength * 6) + 2;
    private const string ModePrefix = "WRITE_MODE1";
    private const string DecisionPrefix = "WRITE_RESULT1";
    private const string CancelPrefix = "WRITE_CANCEL1";
    private const string GrantClearedPrefix = "WRITE_GRANT_CLEAR1";
    private const string GrantRevokePrefix = "WRITE_GRANT_REVOKE1";

    public static string FormatMode(Guid commandId, bool enabled)
        => string.Join("\t", ModePrefix, commandId.ToString("N"), enabled ? "1" : "0");

    public static bool TryParseMode(string line, out Guid commandId, out bool enabled)
    {
        commandId = Guid.Empty;
        enabled = false;
        if (line.Length != ModePrefix.Length + 35 || !line.StartsWith(ModePrefix + "\t", StringComparison.Ordinal))
        {
            return false;
        }

        var fields = line.Split('\t');
        if (fields.Length != 3 || !McpHostControl.TryParseId(fields[1], out commandId) || fields[2] is not ("0" or "1"))
        {
            return false;
        }

        enabled = fields[2] == "1";
        return true;
    }

    public static string FormatDecision(Guid requestId, McpWriteDecision decision)
        => string.Join("\t", DecisionPrefix, requestId.ToString("N"), decision.ToString());

    public static bool TryParseDecision(string line, out Guid requestId, out McpWriteDecision decision)
    {
        requestId = Guid.Empty;
        decision = McpWriteDecision.Unavailable;
        if (line.Length > 72 || !line.StartsWith(DecisionPrefix + "\t", StringComparison.Ordinal))
        {
            return false;
        }

        var fields = line.Split('\t');
        return fields.Length == 3 && McpHostControl.TryParseId(fields[1], out requestId)
               && Enum.TryParse(fields[2], out decision) && Enum.IsDefined(typeof(McpWriteDecision), decision)
               && fields[2] == decision.ToString();
    }

    public static string FormatCancel(Guid requestId) => CancelPrefix + "\t" + requestId.ToString("N");

    public static bool TryParseCancel(string line, out Guid requestId)
        => TryParseIdFrame(line, CancelPrefix, out requestId);

    public static string FormatGrantCleared(Guid grantId) => GrantClearedPrefix + "\t" + grantId.ToString("N");

    public static bool TryParseGrantCleared(string line, out Guid grantId)
        => TryParseIdFrame(line, GrantClearedPrefix, out grantId);

    public static string FormatGrantRevoke(Guid commandId, Guid grantId)
        => string.Join("\t", GrantRevokePrefix, commandId.ToString("N"), grantId.ToString("N"));

    public static bool TryParseGrantRevoke(string line, out Guid commandId, out Guid grantId)
    {
        commandId = Guid.Empty;
        grantId = Guid.Empty;
        if (line.Length != GrantRevokePrefix.Length + 66
            || !line.StartsWith(GrantRevokePrefix + "\t", StringComparison.Ordinal))
        {
            return false;
        }

        var fields = line.Split('\t');
        return fields.Length == 3 && McpHostControl.TryParseId(fields[1], out commandId)
               && McpHostControl.TryParseId(fields[2], out grantId);
    }

    public static bool IsToken(string? value, bool allowDot = false)
    {
        if (value is not { Length: >= 1 and <= MaximumTokenLength })
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!(character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')
                && !(allowDot && character == '.'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsWriteMode(string? value) => value is "preserve_binding" or "overwrite_local";

    public static bool IsValueType(string? value) => value is "string" or "double" or "boolean" or "null";

    private static bool TryParseIdFrame(string line, string prefix, out Guid id)
    {
        id = Guid.Empty;
        return line.Length == prefix.Length + 33 && line.StartsWith(prefix + "\t", StringComparison.Ordinal)
               && McpHostControl.TryParseId(line.Substring(prefix.Length + 1), out id);
    }
}
