namespace Snoop;

using System;
using System.Globalization;

internal enum McpClientResult
{
    Added,
    Removed,
    Rejected,
    ReadOnly,
    WriteRequestsAllowed,
    WriteGrantRevoked,
}

internal static class McpHostControl
{
    public const int DefaultPort = 39001;
    public const int MaximumClients = 16;
    public const string Path = "/mcp";
    public const string Start = "CONTROL1";
    public const string Ready = "READY";
    public const string PortInUse = "PORT_IN_USE";
    public const string StartFailed = "START_FAILED";
    public const string AddClient = "ADD1";
    public const string RemoveClient = "REMOVE1";
    public const string ClientReply = "CLIENT1";

    public static string GetAuthority(int port) => "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);

    public static string GetEndpoint(int port) => "http://" + GetAuthority(port) + Path;

    public static bool TryParseId(string value, out Guid id)
        => Guid.TryParseExact(value, "N", out id) && id != Guid.Empty && value == id.ToString("N");
}
