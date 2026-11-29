namespace Snoop;

using System;
using System.Diagnostics;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;

internal sealed partial class McpAttachConsent
{
    private PendingWrite? pendingWrite;
    private bool writeRequestsEnabled;

    public bool WriteRequestsEnabled
    {
        get
        {
            lock (this.gate)
            {
                return this.writeRequestsEnabled;
            }
        }
    }

    private bool HasPendingConsent => this.pending is not null || this.pendingWrite is not null;

    public bool TrySetWriteRequestsMode(Guid commandId, bool enabled)
    {
        lock (this.gate)
        {
            // The launcher must receive the mode acknowledgement before any prompt in that mode.
            var outcome = this.stopped ? McpClientResult.Rejected
                : enabled ? McpClientResult.WriteRequestsAllowed : McpClientResult.ReadOnly;
            if (!this.output.TryWrite(McpClientRegistry.FormatControlReply(commandId, outcome)))
            {
                return false;
            }

            if (!this.stopped)
            {
                this.writeRequestsEnabled = enabled;
                if (!enabled)
                {
                    this.pendingWrite?.Lifetime.Cancel();
                }
            }

            return true;
        }
    }

    public async Task<McpProbeReadResult> RequestWriteAsync(
        Guid requestId, Guid clientId, ClaimsPrincipal principal, McpPropertyWriteRequest request, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        PendingWrite current;
        lock (this.gate)
        {
            if (this.GetWriteAvailabilityError(principal, cancellationToken) is { } unavailable)
            {
                return WriteFailure(unavailable);
            }

            if (!this.writeRequestsEnabled)
            {
                return WriteFailure("PERMISSION_DENIED");
            }

            if (this.FindProbeUnderGate(principal, request.AttachmentId) is not { } session)
            {
                return WriteFailure(BridgeErrorCodes.TargetNotAttached);
            }

            if (this.HasPendingConsent)
            {
                return WriteFailure("CONSENT_BUSY");
            }

            if (session.FindWriteReplay(request.CallerRequestId) is { } replay)
            {
                return replay.Request == request ? replay.Reply : WriteFailure(BridgeErrorCodes.InvalidValue);
            }

            current = new PendingWrite(requestId, session, lifetime);
            this.pendingWrite = current;
        }

        try
        {
            var inspect = new ElementInspectRequest(requestId.ToString("N"), request.AttachmentId,
                DateTimeOffset.UtcNow.AddSeconds(5), request.ElementHandle);
            var result = await current.Session.InspectAsync(inspect, ElementInspectRequestCodec.Encode(inspect), lifetime.Token);
            lock (this.gate)
            {
                if (this.GetPendingWriteError(current, cancellationToken) is { } expired)
                {
                    return WriteFailure(expired);
                }
            }

            if (result.Data is not ElementSummary element)
            {
                return WriteFailure(result.ErrorCode ?? BridgeErrorCodes.InspectorError);
            }

            string? expectedBefore = null;
            if (element.Type == "System.Windows.Controls.Button" && request.Property == "Content"
                && request.Mode == "preserve_binding" && request.ValueType == "string" && request.StringValue is { } newContent)
            {
                var preflight = new ButtonContentRequest(requestId.ToString("N"), request.AttachmentId,
                    DateTimeOffset.UtcNow.AddSeconds(5), request.ElementHandle, newContent);
                var preview = await current.Session.ExchangeButtonContentAsync(preflight, lifetime.Token);
                if (preview.Data is ButtonContentChange snapshot)
                {
                    expectedBefore = snapshot.Before != newContent ? snapshot.Before : null;
                }
                else if (preview.ErrorCode is not (BridgeErrorCodes.NotSupported or BridgeErrorCodes.ReadOnlyProperty))
                {
                    lock (this.gate)
                    {
                        return WriteFailure(this.GetPendingWriteError(current, cancellationToken)
                            ?? preview.ErrorCode ?? BridgeErrorCodes.InspectorError);
                    }
                }
            }

            lock (this.gate)
            {
                if (this.GetPendingWriteError(current, cancellationToken) is { } expired)
                {
                    return WriteFailure(expired);
                }

                if (expectedBefore is not null && !current.Session.HasWriteReplaySpace)
                {
                    return WriteFailure(BridgeErrorCodes.RateLimited);
                }

                var target = current.Session.TargetProcess;
                var prompt = new McpWritePromptRequest(requestId, clientId, request.AttachmentId,
                    target.ProcessId, target.CreationTime, element.ElementHandle, element.Type, element.Name,
                    request.Property, request.ValueType, request.ValuePreview, request.Mode,
                    expectedBefore is null ? null : SetPropertyTool.FormatStringPreview(expectedBefore));
                if (!this.output.TryWrite(prompt.ToWireLine()))
                {
                    return WriteFailure(BridgeErrorCodes.InspectorError);
                }

                current.ExpectedBefore = expectedBefore;
                current.PromptStartedAt = Stopwatch.GetTimestamp();
            }

            var decision = await current.Decision.Task.WaitAsync(ConsentTimeout, lifetime.Token);
            Task<McpProbeReadResult> applying;
            lock (this.gate)
            {
                if (this.GetPendingWriteError(current, cancellationToken) is { } expired)
                {
                    return WriteFailure(expired);
                }

                if (decision != McpWriteDecision.ApprovedOnce || current.ExpectedBefore is not { } before
                    || request.StringValue is not { } value)
                {
                    return WriteFailure(GetWriteDecisionError(decision));
                }

                var apply = new ButtonContentRequest(requestId.ToString("N"), request.AttachmentId,
                    DateTimeOffset.UtcNow.AddSeconds(5), request.ElementHandle, value, before);
                // Consume this approval before dispatch. A lost reply cannot permit a second mutation.
                current.ApplyStarted = true;
                current.Session.RememberWriteReply(request, WriteFailure(BridgeErrorCodes.InspectorError));
                applying = current.Session.ExchangeButtonContentAsync(apply, lifetime.Token);
            }

            var reply = await applying;
            if (reply.ErrorCode is BridgeErrorCodes.Timeout or BridgeErrorCodes.Cancelled)
            {
                reply = WriteFailure(BridgeErrorCodes.InspectorError);
            }

            lock (this.gate)
            {
                current.Session.RememberWriteReply(request, reply);
                return ReferenceEquals(this.FindProbeUnderGate(principal, request.AttachmentId), current.Session)
                    ? reply : WriteFailure(BridgeErrorCodes.InspectorError);
            }
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException
                                           or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            lock (this.gate)
            {
                return current.ApplyStarted ? WriteFailure(BridgeErrorCodes.InspectorError)
                    : WriteFailure(this.GetPendingWriteError(current, cancellationToken)
                        ?? (exception is TimeoutException ? BridgeErrorCodes.Timeout : BridgeErrorCodes.InspectorError));
            }
        }
        finally
        {
            lock (this.gate)
            {
                if (current.PromptStartedAt is not null && !current.Decision.Task.IsCompletedSuccessfully)
                {
                    this.output.TryWrite(McpWriteControl.FormatCancel(current.RequestId));
                }

                this.pendingWrite = null;
            }
        }
    }

    public void CompleteWrite(Guid requestId, McpWriteDecision decision)
    {
        lock (this.gate)
        {
            if (this.pendingWrite is { PromptStartedAt: { } startedAt } current && current.RequestId == requestId
                && Stopwatch.GetElapsedTime(startedAt) < ConsentTimeout
                && this.GetPendingWriteError(current, CancellationToken.None) is null)
            {
                current.Decision.TrySetResult(decision == McpWriteDecision.ApprovedOnce && current.ExpectedBefore is null
                    ? McpWriteDecision.Denied : decision);
            }
        }
    }

    private static McpProbeReadResult WriteFailure(string errorCode) => new(Data: null, errorCode);

    private static string GetWriteDecisionError(McpWriteDecision decision)
        => decision switch
        {
            McpWriteDecision.Denied => "PERMISSION_DENIED",
            McpWriteDecision.Busy => "CONSENT_BUSY",
            McpWriteDecision.Cancelled => BridgeErrorCodes.Cancelled,
            McpWriteDecision.TargetExited => BridgeErrorCodes.TargetExited,
            _ => BridgeErrorCodes.InspectorError,
        };

    private string? GetWriteAvailabilityError(ClaimsPrincipal principal, CancellationToken cancellationToken)
        => this.CheckAvailability(principal, cancellationToken) switch
        {
            McpAttachOutcome.Cancelled => BridgeErrorCodes.Cancelled,
            McpAttachOutcome.ClientDisconnected => "CLIENT_DISCONNECTED",
            _ => null,
        };

    private string? GetPendingWriteError(PendingWrite write, CancellationToken cancellationToken)
    {
        if (this.GetWriteAvailabilityError(write.Session.Principal, cancellationToken) is { } unavailable)
        {
            return unavailable;
        }

        if (write.Session.ConnectionClosed.IsCompleted || !ReferenceEquals(this.activeSession, write.Session))
        {
            return BridgeErrorCodes.TargetExited;
        }

        return write.Lifetime.IsCancellationRequested || !this.writeRequestsEnabled ? BridgeErrorCodes.Cancelled : null;
    }

    private sealed class PendingWrite
    {
        public PendingWrite(Guid requestId, McpProbeSession session, CancellationTokenSource lifetime)
        {
            this.RequestId = requestId;
            this.Session = session;
            this.Lifetime = lifetime;
        }

        public Guid RequestId { get; }

        public McpProbeSession Session { get; }

        public CancellationTokenSource Lifetime { get; }

        public long? PromptStartedAt { get; set; }

        public string? ExpectedBefore { get; set; }

        public bool ApplyStarted { get; set; }

        public TaskCompletionSource<McpWriteDecision> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
