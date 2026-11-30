namespace Snoop;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;
using Snoop.Bridge.Transport;

internal sealed record McpProbeReadResult(object? Data, string? ErrorCode);

internal sealed record McpWriteReplay(McpWriteRequest Request, McpProbeReadResult Reply);

internal sealed class McpProbeSession : IDisposable
{
    private const string CapabilityCheckHandle = "inspect-capability-check";
    private const int MaximumConsumedWrites = 128;

    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly BridgeProcessIdentity target;
    private readonly byte[] key;
    private readonly BridgeBootstrapConnection connection;
    private readonly Dictionary<string, McpWriteReplay> writeReplays = new(StringComparer.Ordinal);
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

    public BridgeProcessIdentity TargetProcess => this.target;

    public Task ConnectionClosed { get; }

    public bool SupportsElementInspection { get; private set; }

    public bool SupportsPropertyReads { get; private set; }

    // The consent gate serializes all replay access. Keeping the cache on the session
    // binds caller IDs to the exact pairing and attachment that consumed the approvals.
    public bool HasWriteReplaySpace => this.writeReplays.Count < MaximumConsumedWrites;

    public McpWriteReplay? FindWriteReplay(string callerRequestId)
        => this.writeReplays.TryGetValue(callerRequestId, out var replay) ? replay : null;

    public void RememberWriteReply(McpWriteRequest request, McpProbeReadResult reply)
        => this.writeReplays[request.CallerRequestId] = new McpWriteReplay(request, reply);

    public async Task<bool> VerifyReadyAsync(CancellationToken cancellationToken)
    {
        // Issued element handles are GUIDs. A correlated STALE_HANDLE for this token
        // confirms a supported operation before the tree read marks the inspector ready.
        var inspect = new ElementInspectRequest(Guid.NewGuid().ToString("N"), this.AttachmentId,
            DateTimeOffset.UtcNow.AddSeconds(5), CapabilityCheckHandle);
        var inspection = await this.ExchangeAsync(ElementInspectRequestCodec.Encode(inspect),
            response => DecodeInspection(response, inspect, allowLegacyUnsupported: true), cancellationToken);
        this.SupportsElementInspection = inspection.ErrorCode == BridgeErrorCodes.StaleHandle;
        if (!this.SupportsElementInspection && inspection.ErrorCode != BridgeErrorCodes.NotSupported)
        {
            return false;
        }

        var properties = new PropertiesReadRequest(Guid.NewGuid().ToString("N"), this.AttachmentId,
            DateTimeOffset.UtcNow.AddSeconds(5), CapabilityCheckHandle);
        var propertyRead = await this.ExchangeAsync(PropertiesReadRequestCodec.Encode(properties),
            response => DecodeProperties(response, properties, allowLegacyUnsupported: true), cancellationToken);
        this.SupportsPropertyReads = propertyRead.ErrorCode == BridgeErrorCodes.StaleHandle;
        if (!this.SupportsPropertyReads && propertyRead.ErrorCode != BridgeErrorCodes.NotSupported)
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

    public Task<McpProbeReadResult> ReadPropertiesAsync(
        PropertiesReadRequest request, byte[] frame, CancellationToken cancellationToken)
        => this.SupportsPropertyReads
            ? this.ExchangeAsync(frame, response => DecodeProperties(response, request), cancellationToken)
            : Task.FromResult(Failure(BridgeErrorCodes.NotSupported));

    public Task<McpProbeReadResult> ExchangeButtonContentAsync(ButtonContentRequest request, CancellationToken cancellationToken)
        => this.ExchangeAsync(ButtonContentRequestCodec.Encode(request), response => DecodeButtonContent(response, request), cancellationToken);

    public Task<McpProbeReadResult> ExchangeElementActionAsync(ElementActionRequest request, CancellationToken cancellationToken)
        => this.ExchangeAsync(ElementActionRequestCodec.Encode(request), response => DecodeElementAction(response, request), cancellationToken);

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

            if (allowLegacyUnsupported && IsLegacyUnsupported(result.RequestId, result.AttachmentId, result.ErrorCode))
            {
                return Failure(BridgeErrorCodes.NotSupported);
            }
        }

        return Failure(BridgeErrorCodes.InspectorError);
    }

    private static McpProbeReadResult DecodeProperties(
        byte[] response, PropertiesReadRequest request, bool allowLegacyUnsupported = false)
    {
        if (!PropertiesReadResponseCodec.TryDecode(response, out var result) || result is null)
        {
            return Failure(BridgeErrorCodes.InspectorError);
        }

        if (allowLegacyUnsupported && IsLegacyUnsupported(result.RequestId, result.AttachmentId, result.ErrorCode))
        {
            return Failure(BridgeErrorCodes.NotSupported);
        }

        if (result.RequestId != request.RequestId || result.AttachmentId != request.AttachmentId)
        {
            return Failure(BridgeErrorCodes.InspectorError);
        }

        if (result.Page is { } page && (page.ElementHandle != request.ElementHandle || page.Items.Count > request.PageSize
            || (page.Partial && page.Items.Count != request.PageSize)
            || (request.Filter is { } filter
                && page.Items.Any(item => !item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))))
        {
            return Failure(BridgeErrorCodes.InspectorError);
        }

        return new McpProbeReadResult(result.Page, result.ErrorCode);
    }

    private static McpProbeReadResult DecodeButtonContent(byte[] response, ButtonContentRequest request)
    {
        if (!ButtonContentResponseCodec.TryDecode(response, out var result) || result is null)
        {
            return Failure(BridgeErrorCodes.InspectorError);
        }

        if (request.ExpectedBefore is null && IsLegacyUnsupported(result.RequestId, result.AttachmentId, result.ErrorCode))
        {
            return Failure(BridgeErrorCodes.NotSupported);
        }

        if (result.RequestId != request.RequestId || result.AttachmentId != request.AttachmentId)
        {
            return Failure(BridgeErrorCodes.InspectorError);
        }

        if (result.Change is { } change && (change.ElementHandle != request.ElementHandle
            || (request.ExpectedBefore is null
                ? change.CanUndo || change.Before != change.After
                : !change.CanUndo || change.Before != request.ExpectedBefore || change.After != request.NewContent)))
        {
            return Failure(BridgeErrorCodes.InspectorError);
        }

        return new McpProbeReadResult(result.Change, result.ErrorCode);
    }

    private static McpProbeReadResult DecodeElementAction(byte[] response, ElementActionRequest request)
    {
        if (!ElementActionResponseCodec.TryDecode(response, out var result) || result is null)
        {
            return Failure(BridgeErrorCodes.InspectorError);
        }

        if (request.PrepareOnly && IsLegacyUnsupported(result.RequestId, result.AttachmentId, result.ErrorCode))
        {
            return Failure(BridgeErrorCodes.NotSupported);
        }

        if (result.RequestId != request.RequestId || result.AttachmentId != request.AttachmentId)
        {
            return Failure(BridgeErrorCodes.InspectorError);
        }

        if (result.ErrorCode is { } error)
        {
            return Failure(error);
        }

        return result.ElementHandle == request.ElementHandle && result.Dispatched == !request.PrepareOnly
            ? new McpProbeReadResult(result, ErrorCode: null) : Failure(BridgeErrorCodes.InspectorError);
    }

    // Older probes reject unknown operations before reading correlation fields.
    private static bool IsLegacyUnsupported(string? requestId, Guid attachmentId, string? errorCode)
        => requestId is null && attachmentId == Guid.Empty && errorCode == BridgeErrorCodes.NotSupported;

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
