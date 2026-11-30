namespace Snoop.Bridge.Transport;

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

public sealed class BridgeBootstrapConnection : IDisposable
{
    private const int KeySize = 32;
    private readonly PipeStream pipe;
    private readonly SafeProcessHandle peer;
    private readonly byte[]? key;
    private int monitoring;
    private int disposed;

    internal BridgeBootstrapConnection(PipeStream pipe, SafeProcessHandle peer, byte[]? key = null)
    {
        this.pipe = pipe;
        this.peer = peer;
        this.key = key;
    }

    [SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "The lease owns and clears this buffer. Bridge endpoints copy it before serving.")]
    public byte[] SessionKey => this.key ?? throw new InvalidOperationException("This endpoint did not receive a session key.");

    public static string GetProbePipeName(Guid attachmentId) => GetPipeName("Probe", attachmentId);

    public static async Task<BridgeBootstrapConnection> ConnectAsync(
        Guid attachmentId, BridgeProcessIdentity expectedHost, CancellationToken cancellationToken)
    {
        var pipeName = GetBootstrapPipeName(attachmentId);
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        var key = new byte[KeySize];
        SafeProcessHandle? peer = null;
        var transferred = false;
        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CancellationToken.None);
        exchange.CancelAfter(PipeWire.ExchangeTimeoutMilliseconds);
        try
        {
            await pipe.ConnectAsync(PipeWire.ExchangeTimeoutMilliseconds, exchange.Token).ConfigureAwait(false);
            using var interrupt = exchange.Token.Register(pipe.Dispose);
            peer = WindowsPipe.PinExpectedPeer(pipe, server: false, expectedHost);
            var received = 0;
            while (received < key.Length)
            {
                var read = await pipe.ReadAsync(key, received, key.Length - received, CancellationToken.None).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("The bootstrap pipe closed before sending a session key.");
                }

                received += read;
            }

            interrupt.Dispose();
            exchange.Token.ThrowIfCancellationRequested();
            transferred = true;
            return new BridgeBootstrapConnection(pipe, peer, key);
        }
        catch (Exception exception) when (exchange.IsCancellationRequested && PipeWire.IsInterruptedIo(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("The bridge bootstrap timed out.", exception);
        }
        finally
        {
            if (!transferred)
            {
                Array.Clear(key, 0, key.Length);
                peer?.Dispose();
                pipe.Dispose();
            }
        }
    }

    public async Task WaitForCloseAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref this.monitoring, 1) != 0)
        {
            throw new InvalidOperationException("The bridge lease already has a monitor.");
        }

        using var interrupt = cancellationToken.Register(this.Dispose);
        try
        {
            // Bootstrap has no traffic after the key. Either EOF or any further byte ends the lease.
            await this.pipe.ReadAsync(new byte[1], 0, 1, CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
            this.peer.Dispose();
            if (this.key is { } bytes)
            {
                Array.Clear(bytes, 0, bytes.Length);
            }
        }
    }

    internal static string GetBootstrapPipeName(Guid attachmentId) => GetPipeName("Bootstrap", attachmentId);

    private static string GetPipeName(string kind, Guid attachmentId)
    {
        if (attachmentId == Guid.Empty)
        {
            throw new ArgumentException("A bridge attachment ID is required.", nameof(attachmentId));
        }

        return "Snoop.Next." + kind + ".1." + attachmentId.ToString("N");
    }
}
