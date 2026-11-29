namespace Snoop;

using System;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;
using Snoop.Bridge.Transport;

internal sealed record McpProbeReadResult(object? Data, string? ErrorCode);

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

    public bool SupportsElementInspection { get; private set; }

    public async Task<bool> VerifyReadyAsync(CancellationToken cancellationToken)
    {
        // Issued element handles are GUIDs. A correlated STALE_HANDLE for this token
        // confirms the operation before the tree read marks the inspector ready.
        var inspect = new ElementInspectRequest(Guid.NewGuid().ToString("N"), this.AttachmentId,
            DateTimeOffset.UtcNow.AddSeconds(5), "inspect-capability-check");
        var inspection = await this.ExchangeAsync(ElementInspectRequestCodec.Encode(inspect),
            response => DecodeInspection(response, inspect, allowLegacyUnsupported: true), cancellationToken);
        this.SupportsElementInspection = inspection.ErrorCode == BridgeErrorCodes.StaleHandle;
        if (!this.SupportsElementInspection && inspection.ErrorCode != BridgeErrorCodes.NotSupported)
        {
            return false;
        }

        var request = new VisualTreeReadRequest(Guid.NewGuid().ToString("N"), this.AttachmentId,
            DateTimeOffset.UtcNow.AddSeconds(5), 0, 1);
        var result = await this.ReadAsync(request, IpcRequestCodec.Encode(request), cancellationToken);
        return result.Data is VisualTreePage { Items.Count: 1 };
    }

    public Task<McpProbeReadResult> ReadAsync(VisualTreeReadRequest request, byte[] frame, CancellationToken cancellationToken)
        => this.ExchangeAsync(frame, response =>
            VisualTreeResponseCodec.TryDecode(response, out var result)
            && result is not null && result.RequestId == request.RequestId && result.AttachmentId == this.AttachmentId
            && (result.Page is not { } page || page.Items.Count <= request.PageSize)
                ? new McpProbeReadResult(result.Page, result.ErrorCode)
                : Failure(BridgeErrorCodes.InspectorError), cancellationToken);

    public Task<McpProbeReadResult> InspectAsync(ElementInspectRequest request, byte[] frame, CancellationToken cancellationToken)
        => this.SupportsElementInspection
            ? this.ExchangeAsync(frame, response => DecodeInspection(response, request), cancellationToken)
            : Task.FromResult(Failure(BridgeErrorCodes.NotSupported));

    private static McpProbeReadResult DecodeInspection(
        byte[] response, ElementInspectRequest request, bool allowLegacyUnsupported = false)
    {
        if (ElementInspectResponseCodec.TryDecode(response, out var result) && result is not null)
        {
            if (result.RequestId == request.RequestId && result.AttachmentId == request.AttachmentId
                && (result.Summary is not { } summary || summary.ElementHandle == request.ElementHandle))
            {
                return new McpProbeReadResult(result.Summary, result.ErrorCode);
            }

            // Version 1 tree-only probes reject unknown operations before reading correlation fields.
            if (allowLegacyUnsupported && result is { RequestId: null, ErrorCode: BridgeErrorCodes.NotSupported }
                && result.AttachmentId == Guid.Empty)
            {
                return Failure(BridgeErrorCodes.NotSupported);
            }
        }

        return Failure(BridgeErrorCodes.InspectorError);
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

    private static McpProbeReadResult Failure(string code) => new(Data: null, ErrorCode: code);

    private async Task<McpProbeReadResult> ExchangeAsync(
        byte[] frame, Func<byte[], McpProbeReadResult> decode, CancellationToken cancellationToken)
    {
        CancellationTokenSource exchange;
        byte[] exchangeKey;
        lock (this.gate)
        {
            if (this.disposed || this.ConnectionClosed.IsCompleted)
            {
                return Failure(BridgeErrorCodes.TargetNotAttached);
            }

            if (this.reading)
            {
                return Failure(BridgeErrorCodes.RateLimited);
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
            return decode(response);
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
}
