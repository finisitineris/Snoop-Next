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
    private readonly Guid attachmentId;
    private readonly BridgeProcessIdentity target;
    private readonly byte[] key;
    private readonly BridgeBootstrapConnection connection;
    private int disposed;

    public McpProbeSession(
        ClaimsPrincipal principal, Guid attachmentId, BridgeProcessIdentity target,
        byte[] key, BridgeBootstrapConnection connection)
    {
        this.Principal = principal;
        this.attachmentId = attachmentId;
        this.target = target;
        this.key = key;
        this.connection = connection;
        this.ConnectionClosed = connection.WaitForCloseAsync(CancellationToken.None);
    }

    public ClaimsPrincipal Principal { get; }

    public Task ConnectionClosed { get; }

    public async Task<bool> VerifyReadyAsync(CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        var request = IpcRequestCodec.Encode(new VisualTreeReadRequest(id, this.attachmentId, deadline, 0, 1));
        var response = await BridgePipeClient.SendAsync(BridgeBootstrapConnection.GetProbePipeName(this.attachmentId),
            this.key, request, this.target, cancellationToken);
        return VisualTreeResponseCodec.TryDecode(response, out var result)
               && result is { IsSuccess: true } && result.AttachmentId == this.attachmentId && result.RequestId == id
               && result.Page?.Items.Count == 1;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            this.connection.Dispose();
            CryptographicOperations.ZeroMemory(this.key);
        }
    }
}
