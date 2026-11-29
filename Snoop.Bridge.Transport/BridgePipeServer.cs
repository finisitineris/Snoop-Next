namespace Snoop.Bridge.Transport;

using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;

public sealed class BridgePipeServer : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private readonly byte[] key;
    private int started;
    private int disposed;

    public BridgePipeServer(string pipeName, byte[] sessionKey)
    {
        PipeWire.ValidateName(pipeName);
        this.key = PipeWire.CopyKey(sessionKey);
        try
        {
            this.pipe = WindowsPipe.CreateServer(pipeName);
        }
        catch
        {
            Array.Clear(this.key, 0, this.key.Length);
            throw;
        }
    }

    public async Task ServeOnceAsync(
        Func<byte[], CancellationToken, Task<byte[]>> handler, CancellationToken cancellationToken = default)
    {
        if (handler is null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        if (Interlocked.Exchange(ref this.started, 1) != 0)
        {
            throw new InvalidOperationException("Each bridge pipe endpoint serves one request.");
        }

        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CancellationToken.None);
        using var interrupt = exchange.Token.Register(this.pipe.Dispose);
        try
        {
            await this.pipe.WaitForConnectionAsync(exchange.Token).ConfigureAwait(false);
            exchange.CancelAfter(PipeWire.ExchangeTimeoutMilliseconds);
            var wire = await PipeWire.AcceptAsync(this.pipe, this.key, exchange.Token).ConfigureAwait(false);
            var frame = await wire.ReadRequestAsync(exchange.Token).ConfigureAwait(false);
            await this.RespondAsync(wire, frame, handler, exchange.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exchange.IsCancellationRequested && PipeWire.IsInterruptedIo(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("The bridge pipe exchange timed out.", exception);
        }
        finally
        {
            this.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            this.pipe.Dispose();
            Array.Clear(this.key, 0, this.key.Length);
        }
    }

    private async Task RespondAsync(
        PipeWire wire, byte[] frame, Func<byte[], CancellationToken, Task<byte[]>> handler, CancellationToken cancellationToken)
    {
        using var workCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CancellationToken.None);
        var workToken = workCancellation.Token;
        var acknowledgement = new byte[1];
        // While application work runs, EOF or a premature byte means the peer abandoned the exchange.
        var monitor = this.pipe.ReadAsync(acknowledgement, 0, acknowledgement.Length, cancellationToken);
        var work = Task.Run(() => handler(frame, workToken), workToken);
        try
        {
            await Task.WhenAny(work, monitor).ConfigureAwait(false);
            if (monitor.IsCompleted)
            {
                await monitor.ConfigureAwait(false);
                throw new IOException("The bridge client disconnected or sent unexpected data.");
            }

            var response = await work.ConfigureAwait(false);
            PipeWire.ValidateFrame(response, VisualTreeResponseCodec.MaxFrameBytes, nameof(response));
            await wire.WriteResponseAsync(response, cancellationToken).ConfigureAwait(false);
            if (await monitor.ConfigureAwait(false) != 1 || acknowledgement[0] != PipeWire.Consumed)
            {
                throw new IOException("The bridge client did not acknowledge the response.");
            }
        }
        finally
        {
            try
            {
                if (!work.IsCompleted)
                {
                    workCancellation.Cancel();
                }
            }
            finally
            {
                ObserveFailure(work);
                ObserveFailure(monitor);
            }
        }
    }

    private static void ObserveFailure(Task task)
        => _ = task.ContinueWith(failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
