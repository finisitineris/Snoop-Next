namespace Snoop;

using System;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;
using Snoop.Bridge.Transport;

internal sealed class McpProbeSession : IDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly BridgeProcessIdentity target;
    private readonly byte[] key;
    private readonly BridgeBootstrapConnection connection;
    private bool reading;
    private bool disposed;

    public McpProbeSession(
        ClaimsPrincipal principal, Guid attachmentId, BridgeProcessIdentity target,
        byte[] key, BridgeBootstrapConnection connection)
    {
        this.Principal = principal;
        this.AttachmentId = attachmentId;
        this.target = target;
        this.key = key;
        this.connection = connection;
        this.ConnectionClosed = connection.WaitForCloseAsync(CancellationToken.None);
    }

    public ClaimsPrincipal Principal { get; }

    public Guid AttachmentId { get; }

    public Task ConnectionClosed { get; }

    public async Task<bool> VerifyReadyAsync(CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        var request = new VisualTreeReadRequest(id, this.AttachmentId, deadline, 0, 1);
        var result = await this.ReadAsync(request, IpcRequestCodec.Encode(request), cancellationToken);
        return result.Page?.Items.Count == 1;
    }

    public async Task<VisualTreeReadResult> ReadAsync(VisualTreeReadRequest request, byte[] frame, CancellationToken cancellationToken)
    {
        CancellationTokenSource exchange;
        byte[] exchangeKey;
        lock (this.gate)
        {
            if (this.disposed || this.ConnectionClosed.IsCompleted)
            {
                return VisualTreeReadResult.Failure(request.RequestId, this.AttachmentId, BridgeErrorCodes.TargetNotAttached);
            }

            if (this.reading)
            {
                return VisualTreeReadResult.Failure(request.RequestId, this.AttachmentId, BridgeErrorCodes.RateLimited);
            }

            exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetime.Token);
            exchangeKey = (byte[])this.key.Clone();
            this.reading = true;
        }

        try
        {
            var response = await BridgePipeClient.SendAsync(BridgeBootstrapConnection.GetProbePipeName(this.AttachmentId),
                exchangeKey, frame, this.target, exchange.Token);
            exchange.Token.ThrowIfCancellationRequested();
            return VisualTreeResponseCodec.TryDecode(response, out var result)
                   && result is not null && result.RequestId == request.RequestId && result.AttachmentId == this.AttachmentId
                   && (result.Page is not { } page || page.Items.Count <= request.PageSize)
                ? result
                : VisualTreeReadResult.Failure(request.RequestId, this.AttachmentId, BridgeErrorCodes.InspectorError);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(exchangeKey);
            exchange.Dispose();
            lock (this.gate)
            {
                this.reading = false;
            }
        }
    }

    public void Dispose()
    {
        lock (this.gate)
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
            CryptographicOperations.ZeroMemory(this.key);
        }

        try
        {
            this.lifetime.Cancel();
        }
        finally
        {
            this.connection.Dispose();
            this.lifetime.Dispose();
        }
    }
}
