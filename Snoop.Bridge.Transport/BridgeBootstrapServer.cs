namespace Snoop.Bridge.Transport;

using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

public sealed class BridgeBootstrapServer : IDisposable
{
    private readonly object gate = new();
    private readonly BridgeProcessIdentity expectedTarget;
    private NamedPipeServerStream? pipe;
    private int started;

    public BridgeBootstrapServer(Guid attachmentId, BridgeProcessIdentity expectedTarget)
    {
        this.expectedTarget = expectedTarget;
        this.pipe = WindowsPipe.CreateServer(BridgeBootstrapConnection.GetBootstrapPipeName(attachmentId));
    }

    public async Task<BridgeBootstrapConnection> AcceptAsync(byte[] sessionKey, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref this.started, 1) != 0)
        {
            throw new InvalidOperationException("The bootstrap server only accepts one bridge lease.");
        }

        NamedPipeServerStream current;
        lock (this.gate)
        {
            current = this.pipe ?? throw new ObjectDisposedException(nameof(BridgeBootstrapServer));
        }

        var key = PipeWire.CopyKey(sessionKey);
        SafeProcessHandle? peer = null;
        var transferred = false;
        using var interrupt = cancellationToken.Register(this.Dispose);
        try
        {
            while (peer is null)
            {
                await current.WaitForConnectionAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    peer = WindowsPipe.PinExpectedPeer(current, server: true, this.expectedTarget);
                }
                catch (IOException) when (!cancellationToken.IsCancellationRequested)
                {
                    // A different local process may find the pipe name. It never receives the key.
                    current.Disconnect();
                }
            }

            await current.WriteAsync(key, 0, key.Length, CancellationToken.None).ConfigureAwait(false);
            lock (this.gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (this.pipe is null)
                {
                    throw new ObjectDisposedException(nameof(BridgeBootstrapServer));
                }

                this.pipe = null;
                transferred = true;
            }

            return new BridgeBootstrapConnection(current, peer);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && PipeWire.IsInterruptedIo(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            Array.Clear(key, 0, key.Length);
            if (!transferred)
            {
                peer?.Dispose();
                this.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (this.gate)
        {
            this.pipe?.Dispose();
            this.pipe = null;
        }
    }
}
