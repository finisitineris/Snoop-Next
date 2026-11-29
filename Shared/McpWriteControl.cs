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
}

internal static class McpWriteControl
{
    public const int MaximumTokenLength = 128;
    public const int MaximumStringValueLength = 256;
    public const int MaximumValuePreviewLength = (MaximumStringValueLength * 6) + 2;
    private const string ModePrefix = "WRITE_MODE1";
    private const string DecisionPrefix = "WRITE_RESULT1";
    private const string CancelPrefix = "WRITE_CANCEL1";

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
    {
        requestId = Guid.Empty;
        return line.Length == CancelPrefix.Length + 33 && line.StartsWith(CancelPrefix + "\t", StringComparison.Ordinal)
               && McpHostControl.TryParseId(line.Substring(CancelPrefix.Length + 1), out requestId);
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
}
