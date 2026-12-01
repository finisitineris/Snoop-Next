namespace Snoop;

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

internal static class Program
{
    private const int MaxRequestLength = 16 * 1024;

    // Keep UIA calls and element references on the same windowless, multi-threaded COM apartment.
    [MTAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive
            || !Console.IsInputRedirected || !Console.IsOutputRedirected
            || args.Length is not (2 or 3 or 4)
            || (args.Length == 4 && args[3] != "--allow-actions")
            || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var processId)
            || processId <= 0
            || !long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var creationTime)
            || creationTime <= 0)
        {
            return 1;
        }

        var selectedWindow = IntPtr.Zero;
        if (args.Length >= 3
            && (!IntPtr.TryParse(args[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out selectedWindow)
                || selectedWindow == IntPtr.Zero))
        {
            return 1;
        }

        using var session = new WindowsUiaSession(processId, creationTime, selectedWindow, allowActions: args.Length != 3);
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        try
        {
            while (input.ReadLine() is { } line)
            {
                var reply = new UiaWorkerReply(Error: "INVALID_ARGUMENT");
                if (line.Length <= MaxRequestLength)
                {
                    try
                    {
                        if (JsonSerializer.Deserialize<UiaWorkerRequest>(line) is { } request)
                        {
                            reply = session.Handle(request);
                        }
                    }
                    catch (JsonException)
                    {
                        // Requests only arrive over the worker's private stdin pipe.
                    }
                }

                output.WriteLine(JsonSerializer.Serialize(reply));
            }
        }
        catch (IOException)
        {
            // The owning host closed the pipe, so no handles can remain reachable.
        }

        return 0;
    }
}
