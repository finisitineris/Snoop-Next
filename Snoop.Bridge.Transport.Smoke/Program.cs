namespace Snoop.Bridge.Transport.Smoke;

using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using Snoop.Bridge.Contracts;
using Snoop.Bridge.Probe;

internal static class Program
{
    private const string ChildArgument = "--child";
    private const string ChildReady = "READY";
    private const string RequestId = "cross-process-read";
    private const string RootName = "SmokeRoot";
    private const string ChildName = "SmokeChild";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == ChildArgument)
            {
                ServeVisualTree();
            }
            else if (args.Length == 0)
            {
                ReadChildVisualTreeAsync().GetAwaiter().GetResult();
                Console.WriteLine("PASS: authenticated pipe read a visual tree on the child WPF Dispatcher.");
            }
            else
            {
                return 2;
            }

            return 0;
        }
        catch (Exception exception)
        {
            // Connection credentials are sent only on inherited standard input.
            Console.Error.WriteLine($"FAIL: {exception.GetType().Name}");
            return 1;
        }
    }

    private static void ServeVisualTree()
    {
        if (!Console.IsInputRedirected)
        {
            throw new InvalidOperationException("The child requires inherited standard input.");
        }

        using var timeout = new CancellationTokenSource(Timeout);
        var pipeName = ReadChildInput(timeout.Token);
        var key = Convert.FromBase64String(ReadChildInput(timeout.Token));
        try
        {
            var attachmentId = Guid.ParseExact(ReadChildInput(timeout.Token), "D");
            var dispatcher = Dispatcher.CurrentDispatcher;
            var root = new StackPanel { Name = RootName };
            root.Children.Add(new Border { Name = ChildName });
            using var probe = new VisualTreeProbe(attachmentId, root);
            using var server = new BridgePipeServer(pipeName, key);
            var serving = server.ServeOnceAsync(async (frame, token) =>
                VisualTreeResponseCodec.Encode(await probe.ReadAsync(frame, token).ConfigureAwait(false)), timeout.Token);
            _ = serving.ContinueWith(
                _ => dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Console.WriteLine(ChildReady);
            Dispatcher.Run();
            serving.GetAwaiter().GetResult();
            GC.KeepAlive(root);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task ReadChildVisualTreeAsync()
    {
        var pipeName = "snoop-bridge-smoke-" + Guid.NewGuid().ToString("N");
        var attachmentId = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(32);
        using var timeout = new CancellationTokenSource(Timeout);
        using var child = Process.Start(CreateChildStartInfo())
            ?? throw new InvalidOperationException("Could not start the child process.");

        try
        {
            await child.StandardInput.WriteLineAsync(pipeName.AsMemory(), timeout.Token).ConfigureAwait(false);
            await child.StandardInput.WriteLineAsync(Convert.ToBase64String(key).AsMemory(), timeout.Token).ConfigureAwait(false);
            await child.StandardInput.WriteLineAsync(attachmentId.ToString("D").AsMemory(), timeout.Token).ConfigureAwait(false);
            child.StandardInput.Close();
            if (await child.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) != ChildReady)
            {
                throw new InvalidOperationException("The child did not start its pipe server.");
            }

            var frame = IpcRequestCodec.Encode(new VisualTreeReadRequest(
                RequestId, attachmentId, DateTimeOffset.UtcNow.AddSeconds(5), 1, 10));
            var reply = await BridgePipeClient.SendAsync(pipeName, key, frame, timeout.Token).ConfigureAwait(false);
            if (!VisualTreeResponseCodec.TryDecode(reply, out var response)
                || response is null || !response.IsSuccess
                || response.RequestId != RequestId || response.AttachmentId != attachmentId
                || response.Page is not { Items.Count: 2, NextCursor: null } page
                || page.Items[0].Name != RootName || page.Items[0].ParentHandle is not null
                || page.Items[1].Name != ChildName || page.Items[1].ParentHandle != page.Items[0].Handle)
            {
                throw new InvalidOperationException("The child did not return the expected visual tree.");
            }

            await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (child.ExitCode != 0)
            {
                throw new InvalidOperationException("The child process did not stop cleanly.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (!child.HasExited)
            {
                try
                {
                    child.Kill();
                }
                catch (InvalidOperationException) when (child.HasExited)
                {
                    // The child finished between inspection and Kill.
                }

                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }
    }

    private static ProcessStartInfo CreateChildStartInfo()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path.");
        var startInfo = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
        }

        startInfo.ArgumentList.Add(ChildArgument);
        return startInfo;
    }

    private static string ReadChildInput(CancellationToken cancellationToken)
        => Console.In.ReadLineAsync(cancellationToken).AsTask().GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("Missing input from the parent process.");
}
