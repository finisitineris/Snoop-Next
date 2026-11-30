namespace Snoop;

using System.Globalization;

internal static class McpHostControl
{
    public const int DefaultPort = 39001;
    public const string Path = "/mcp";
    public const string Ready = "READY";
    public const string PortInUse = "PORT_IN_USE";
    public const string StartFailed = "START_FAILED";

    public static string GetAuthority(int port) => "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);

    public static string GetEndpoint(int port) => "http://" + GetAuthority(port) + Path;
}
