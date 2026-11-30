namespace Snoop;

using System;
using System.Globalization;

internal sealed class McpWriteGrant
{
    private const string ActivePrefix = "WRITE_GRANT1";

    public McpWriteGrant(Guid grantId, Guid clientId, Guid attachmentId, string elementHandle, DateTime expiresUtc)
    {
        this.GrantId = grantId;
        this.ClientId = clientId;
        this.AttachmentId = attachmentId;
        this.ElementHandle = elementHandle;
        this.ExpiresUtc = expiresUtc.ToUniversalTime();
    }

    public Guid GrantId { get; }

    public Guid ClientId { get; }

    public Guid AttachmentId { get; }

    public string ElementHandle { get; }

    public DateTime ExpiresUtc { get; }

    public string ToWireLine()
        => string.Join("\t", ActivePrefix, this.GrantId.ToString("N"), this.ClientId.ToString("N"),
            this.AttachmentId.ToString("N"), this.ElementHandle, this.ExpiresUtc.Ticks.ToString(CultureInfo.InvariantCulture));

    public static McpWriteGrant? Parse(string line)
    {
        if (line.Length > 260 || !line.StartsWith(ActivePrefix + "\t", StringComparison.Ordinal))
        {
            return null;
        }

        var fields = line.Split('\t');
        if (fields.Length != 6 || !McpHostControl.TryParseId(fields[1], out var grantId)
            || !McpHostControl.TryParseId(fields[2], out var clientId)
            || !McpHostControl.TryParseId(fields[3], out var attachmentId) || !McpWriteControl.IsToken(fields[4])
            || !long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks <= 0 || ticks > DateTime.MaxValue.Ticks || fields[5] != ticks.ToString(CultureInfo.InvariantCulture))
        {
            return null;
        }

        return new McpWriteGrant(grantId, clientId, attachmentId, fields[4], new DateTime(ticks, DateTimeKind.Utc));
    }
}
