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

    public async Task<string> RequestWriteAsync(
        Guid requestId, Guid clientId, ClaimsPrincipal principal, McpPropertyWriteRequest request, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        PendingWrite current;
        lock (this.gate)
        {
            if (this.GetWriteAvailabilityError(principal, cancellationToken) is { } unavailable)
            {
                return unavailable;
            }

            if (!this.writeRequestsEnabled)
            {
                return "PERMISSION_DENIED";
            }

            if (this.FindProbeUnderGate(principal, request.AttachmentId) is not { } session)
            {
                return BridgeErrorCodes.TargetNotAttached;
            }

            if (this.HasPendingConsent)
            {
                return "CONSENT_BUSY";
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
                    return expired;
                }

                if (result.Data is not ElementSummary element)
                {
                    return result.ErrorCode ?? BridgeErrorCodes.InspectorError;
                }

                var target = current.Session.TargetProcess;
                var prompt = new McpWritePromptRequest(requestId, clientId, request.AttachmentId,
                    target.ProcessId, target.CreationTime, element.ElementHandle, element.Type, element.Name,
                    request.Property, request.ValueType, request.ValuePreview, request.Mode);
                if (!this.output.TryWrite(prompt.ToWireLine()))
                {
                    return BridgeErrorCodes.InspectorError;
                }

                current.PromptStartedAt = Stopwatch.GetTimestamp();
            }

            var decision = await current.Decision.Task.WaitAsync(ConsentTimeout, lifetime.Token);
            lock (this.gate)
            {
                return this.GetPendingWriteError(current, cancellationToken) ?? GetWriteDecisionError(decision);
            }
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException
                                           or UnauthorizedAccessException or InvalidOperationException)
        {
            lock (this.gate)
            {
                return this.GetPendingWriteError(current, cancellationToken)
                    ?? (exception is TimeoutException ? BridgeErrorCodes.Timeout : BridgeErrorCodes.InspectorError);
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
                current.Decision.TrySetResult(decision);
            }
        }
    }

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

        public TaskCompletionSource<McpWriteDecision> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
