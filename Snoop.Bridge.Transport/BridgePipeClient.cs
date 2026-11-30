namespace Snoop.Bridge.Transport;

using System;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;

public static class BridgePipeClient
{
    public static Task<byte[]> SendAsync(
        string pipeName, byte[] sessionKey, byte[] request, CancellationToken cancellationToken = default)
        => SendCoreAsync(pipeName, sessionKey, request, expectedServer: null, cancellationToken);

    public static Task<byte[]> SendAsync(
        string pipeName, byte[] sessionKey, byte[] request, BridgeProcessIdentity expectedServer, CancellationToken cancellationToken)
        => SendCoreAsync(pipeName, sessionKey, request, expectedServer, cancellationToken);

    private static async Task<byte[]> SendCoreAsync(
        string pipeName, byte[] sessionKey, byte[] request, BridgeProcessIdentity? expectedServer, CancellationToken cancellationToken)
    {
        PipeWire.ValidateName(pipeName);
        PipeWire.ValidateFrame(request, IpcRequestCodec.MaxFrameBytes, nameof(request));
        var key = PipeWire.CopyKey(sessionKey);
        try
        {
            using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CancellationToken.None);
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            exchange.CancelAfter(PipeWire.ExchangeTimeoutMilliseconds);
            try
            {
                await pipe.ConnectAsync(PipeWire.ExchangeTimeoutMilliseconds, exchange.Token).ConfigureAwait(false);
                using var interrupt = exchange.Token.Register(pipe.Dispose);
                using var peer = expectedServer is { } identity ? WindowsPipe.PinExpectedPeer(pipe, server: false, identity) : null;
                // Closing the pipe interrupts I/O. Also passing the token can race
                // the CLR4 CancelIoEx callback with closing its SafeHandle.
                var wire = await PipeWire.ConnectAsync(pipe, key, CancellationToken.None).ConfigureAwait(false);
                await wire.WriteRequestAsync(request, CancellationToken.None).ConfigureAwait(false);
                var response = await wire.ReadResponseAsync(CancellationToken.None).ConfigureAwait(false);
                await pipe.WriteAsync(new[] { PipeWire.Consumed }, 0, 1, CancellationToken.None).ConfigureAwait(false);
                exchange.Token.ThrowIfCancellationRequested();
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
