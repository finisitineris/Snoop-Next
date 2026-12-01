namespace Snoop;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class UiaDesktopClient : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    // An action can spend one Worker deadline each on preparation and application.
    private static readonly TimeSpan ActionDeadline = TimeSpan.FromSeconds(13);
    private readonly Process host;
    private readonly Stream input;
    private readonly StreamReader output;
    private readonly object sync = new();
    private readonly SemaphoreSlim operation = new(1, 1);
    private TaskCompletionSource<UiaDesktopReply>? pending;
    private string? closedError;
    private EventHandler? disconnected;

    private UiaDesktopClient(Process host, TaskCompletionSource<UiaDesktopReply> opening)
    {
        this.host = host;
        this.input = host.StandardInput.BaseStream;
        this.output = host.StandardOutput;
        this.pending = opening;
    }

    internal UiaDesktopElement Root { get; private set; } = null!;

    internal string? DisconnectionError
    {
        get
        {
            lock (this.sync)
            {
                return this.closedError;
            }
        }
    }

    internal event EventHandler Disconnected
    {
        add
        {
            lock (this.sync)
            {
                if (this.closedError is null)
                {
                    this.disconnected += value;
                    return;
                }
            }

            // The target may have closed between the open reply and construction of the inspector.
            value(this, EventArgs.Empty);
        }

        remove
        {
            lock (this.sync)
            {
                this.disconnected -= value;
            }
        }
    }

    internal static async Task<UiaDesktopClient> OpenAsync(IntPtr hwnd, int processId, long creationTime, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var architecture = McpHostController.GetNativeArchitecture()
            ?? throw new InvalidOperationException(UiaDesktopProtocol.UnsupportedArchitecture);
        var baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
        var executable = Path.Combine(baseDirectory, "McpHost", architecture, "Snoop.McpHost.exe");
        var worker = GetPackagedWorkerPath(architecture);
        if (!File.Exists(executable))
        {
            throw new InvalidOperationException(UiaDesktopProtocol.HostMissing);
        }

        if (!File.Exists(worker))
        {
            throw new InvalidOperationException(UiaDesktopProtocol.WorkerMissing);
        }

        var arguments = FormattableString.Invariant($"{UiaDesktopProtocol.Option} {hwnd.ToInt64()} {processId} {creationTime} \"{worker}\"");
        var options = new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable),
        };
        options.EnvironmentVariables["DOTNET_DISABLE_GUI_ERRORS"] = "1";
        Process host;
        try
        {
            host = Process.Start(options) ?? throw new InvalidOperationException(UiaDesktopProtocol.HostUnavailable);
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException(UiaDesktopProtocol.HostUnavailable, exception);
        }

        var opening = NewWaiter();
        var client = new UiaDesktopClient(host, opening);
        try
        {
            // Keep stderr drained so apphost diagnostics cannot block the private reply pipe.
            host.ErrorDataReceived += static (_, _) => { };
            host.BeginErrorReadLine();
            _ = Task.Run(client.ReadRepliesAsync);

            var deadline = Task.Delay(Deadline, cancellationToken);
            if (await Task.WhenAny(opening.Task, deadline).ConfigureAwait(false) != opening.Task)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException(UiaDesktopProtocol.Timeout);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var reply = await opening.Task.ConfigureAwait(false);
            if (reply.Error is not null || reply.Element is not { ElementId.Length: > 0 } root)
            {
                throw new InvalidOperationException(reply.Error ?? UiaDesktopProtocol.HostUnavailable);
            }

            client.Root = root;
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal Task<UiaDesktopReply> ReadChildrenAsync(string elementId, string? cursor, CancellationToken queueCancellationToken)
        => this.ExchangeAsync(new UiaDesktopRequest { Operation = "tree", ElementId = elementId, Cursor = cursor }, queueCancellationToken);

    internal Task<UiaDesktopReply> InspectAsync(string elementId, CancellationToken queueCancellationToken)
        => this.ExchangeAsync(new UiaDesktopRequest { Operation = "inspect", ElementId = elementId }, queueCancellationToken);

    internal Task<UiaDesktopReply> ApplyActionAsync(string operation, string elementId, string expectedState, string? value,
        CancellationToken queueCancellationToken)
        => this.ExchangeAsync(new UiaDesktopRequest
        {
            Operation = operation,
            ElementId = elementId,
            ExpectedActionState = expectedState,
            Value = value,
        }, queueCancellationToken);

    internal async Task<UiaDesktopReply> RefreshAsync()
    {
        var reply = await this.ExchangeAsync(new UiaDesktopRequest { Operation = "refresh" }, CancellationToken.None).ConfigureAwait(false);
        if (reply.Element is { } root)
        {
            this.Root = root;
        }

        return reply;
    }

    public void Dispose() => this.Close(UiaDesktopProtocol.TargetNotAttached, notify: false);

    private async Task<UiaDesktopReply> ExchangeAsync(UiaDesktopRequest request, CancellationToken queueCancellationToken)
    {
        await this.operation.WaitAsync(queueCancellationToken).ConfigureAwait(false);

        try
        {
            var isAction = UiaDesktopProtocol.IsAction(request.Operation);
            TaskCompletionSource<UiaDesktopReply> waiter;
            lock (this.sync)
            {
                queueCancellationToken.ThrowIfCancellationRequested();
                if (this.closedError is { } error)
                {
                    return Failure(error, terminal: true);
                }

                waiter = this.pending = NewWaiter();
            }

            // Once a request owns a pending reply, keep draining it even if the UI no longer needs it.
            using var timeout = new CancellationTokenSource(isAction ? ActionDeadline : Deadline);
            var response = this.SendAsync(request, waiter.Task, timeout.Token);
            var expired = Task.Delay(Timeout.Infinite, timeout.Token);
            if (await Task.WhenAny(response, expired).ConfigureAwait(false) != response)
            {
                this.Close(UiaDesktopProtocol.Timeout, notify: true);
            }

            var reply = await (response.IsCompleted ? response : waiter.Task).ConfigureAwait(false);
            var expectedReceipt = reply.Error switch
            {
                null => true,
                UiaDesktopProtocol.ActionOutcomeUnknown => (bool?)null,
                _ => false,
            };
            if (isAction && reply.ActionApplied != expectedReceipt)
            {
                // A lost or malformed reply cannot establish whether the broker completed the action.
                this.Close(UiaDesktopProtocol.ActionOutcomeUnknown, notify: true);
                return Failure(UiaDesktopProtocol.ActionOutcomeUnknown, terminal: true);
            }

            return reply;
        }
        finally
        {
            this.operation.Release();
        }
    }

    private async Task<UiaDesktopReply> SendAsync(UiaDesktopRequest request, Task<UiaDesktopReply> reply, CancellationToken cancellationToken)
    {
        try
        {
            using var frame = new MemoryStream();
            new DataContractJsonSerializer(typeof(UiaDesktopRequest)).WriteObject(frame, request);
            frame.WriteByte((byte)'\n');
            var bytes = frame.ToArray();
            await this.input.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
            await this.input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            this.Close(UiaDesktopProtocol.Timeout, notify: true);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            this.Close(UiaDesktopProtocol.HostUnavailable, notify: true);
        }

        return await reply.ConfigureAwait(false);
    }

    private async Task ReadRepliesAsync()
    {
        try
        {
            var serializer = new DataContractJsonSerializer(typeof(UiaDesktopReply));
            while (await this.output.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length is 0 or > 1024 * 1024)
                {
                    break;
                }

                using var frame = new MemoryStream(Encoding.UTF8.GetBytes(line));
                if (serializer.ReadObject(frame) is not UiaDesktopReply reply || reply.Nodes is null)
                {
                    break;
                }

                if (reply.Terminal)
                {
                    this.Close(reply.Error ?? UiaDesktopProtocol.HostUnavailable, notify: true, reply);
                    return;
                }

                TaskCompletionSource<UiaDesktopReply>? waiter;
                lock (this.sync)
                {
                    waiter = this.pending;
                    this.pending = null;
                }

                if (waiter is null)
                {
                    break;
                }

                waiter.SetResult(reply);
            }

            if (this.host.WaitForExit(200) && UiaDesktopProtocol.IsRuntimeUnavailableExitCode(this.host.ExitCode))
            {
                this.Close(UiaDesktopProtocol.RuntimeUnavailable, notify: true);
                return;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or SerializationException or Win32Exception)
        {
            // An exited or malformed sidecar cannot serve any more requests.
        }

        this.Close(UiaDesktopProtocol.HostUnavailable, notify: true);
    }

    private void Close(string error, bool notify, UiaDesktopReply? terminalReply = null)
    {
        EventHandler? handlers;
        TaskCompletionSource<UiaDesktopReply>? waiter;
        lock (this.sync)
        {
            if (this.closedError is not null)
            {
                return;
            }

            this.closedError = error;
            waiter = this.pending;
            this.pending = null;
            handlers = this.disconnected;
            this.disconnected = null;
        }

        _ = Task.Run(this.StopHost);
        waiter?.SetResult(terminalReply ?? Failure(error, terminal: true));
        if (notify)
        {
            handlers?.Invoke(this, EventArgs.Empty);
        }
    }

    private void StopHost()
    {
        try
        {
            this.input.Dispose();
            if (!this.host.WaitForExit(1000))
            {
                this.host.Kill();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception)
        {
            // The host may have ended while its pipes were closing.
        }
        finally
        {
            this.output.Dispose();
            this.host.Dispose();
        }
    }

    internal static string GetPackagedWorkerPath(string architecture)
        => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "UiaWorker", architecture, "Snoop.Uia.Worker.exe");

    private static TaskCompletionSource<UiaDesktopReply> NewWaiter() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static UiaDesktopReply Failure(string code, bool terminal = false) => new() { Error = code, Terminal = terminal };
}
