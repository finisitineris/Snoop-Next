namespace Snoop.Bridge.Transport;

using System;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;

public static class BridgePipeClient
{
    public static async Task<byte[]> SendAsync(
        string pipeName, byte[] sessionKey, byte[] request, CancellationToken cancellationToken = default)
    {
        PipeWire.ValidateName(pipeName);
        PipeWire.ValidateFrame(request, IpcRequestCodec.MaxFrameBytes, nameof(request));
        var key = PipeWire.CopyKey(sessionKey);
        try
        {
            using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CancellationToken.None);
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            using var interrupt = exchange.Token.Register(pipe.Dispose);
            exchange.CancelAfter(PipeWire.ExchangeTimeoutMilliseconds);
            try
            {
                await pipe.ConnectAsync(PipeWire.ExchangeTimeoutMilliseconds, exchange.Token).ConfigureAwait(false);
                var wire = await PipeWire.ConnectAsync(pipe, key, exchange.Token).ConfigureAwait(false);
                await wire.WriteRequestAsync(request, exchange.Token).ConfigureAwait(false);
                var response = await wire.ReadResponseAsync(exchange.Token).ConfigureAwait(false);
                await pipe.WriteAsync(new[] { PipeWire.Consumed }, 0, 1, exchange.Token).ConfigureAwait(false);
                return response;
            }
            catch (Exception exception) when (exchange.IsCancellationRequested && PipeWire.IsInterruptedIo(exception))
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("The bridge pipe exchange timed out.", exception);
            }
        }
        finally
        {
            Array.Clear(key, 0, key.Length);
        }
    }
}
