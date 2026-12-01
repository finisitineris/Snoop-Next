namespace Snoop;

using System;
using System.Diagnostics;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;

internal abstract record McpWriteRequest(Guid AttachmentId, string ElementHandle, string CallerRequestId);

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

    private bool HasPendingConsent => this.pending is not null || this.pendingWrite is not null || this.pendingUiaWrite is not null;

    public bool TrySetWriteRequestsMode(Guid commandId, bool enabled)
    {
        lock (this.gate)
        {
            enabled = enabled && this.uiaTarget is not { AllowsActions: false };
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
                    this.TryClearWriteGrant();
                    this.pendingWrite?.Lifetime.Cancel();
                    this.pendingUiaWrite?.Lifetime.Cancel();
                }
            }

            return true;
        }
    }

    public async Task<McpProbeReadResult> RequestWriteAsync(
        Guid requestId, Guid clientId, ClaimsPrincipal principal, McpWriteRequest request, CancellationToken cancellationToken)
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

            current = new PendingWrite(requestId, session, lifetime)
            {
                AutomaticGrant = request is McpPropertyWriteRequest propertyWrite
                    ? this.FindAutomaticWriteGrant(session, propertyWrite) : null,
            };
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
            if (request is McpScrollIntoViewRequest)
            {
                if (element.Type != "System.Windows.Controls.Button")
                {
                    return WriteFailure(BridgeErrorCodes.NotSupported);
                }

                var preflight = new ElementActionRequest(requestId.ToString("N"), request.AttachmentId,
                    DateTimeOffset.UtcNow.AddSeconds(5), request.ElementHandle, prepareOnly: true);
                var preview = await current.Session.ExchangeElementActionAsync(preflight, lifetime.Token);
                if (preview.Data is not ElementActionResult)
                {
                    lock (this.gate)
                    {
                        return WriteFailure(this.GetPendingWriteError(current, cancellationToken)
                            ?? preview.ErrorCode ?? BridgeErrorCodes.InspectorError);
                    }
                }
            }
            else if (request is McpPropertyWriteRequest property && element.Type == "System.Windows.Controls.Button"
                && IsButtonContentWrite(property) && property.StringValue is { } newContent)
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

                current.ApprovalPolicy = request is McpScrollIntoViewRequest ? WriteApprovalPolicy.Once
                    : expectedBefore is not null ? WriteApprovalPolicy.OnceOrSession : WriteApprovalPolicy.None;
                if (current.ApprovalPolicy != WriteApprovalPolicy.None && !current.Session.HasWriteReplaySpace)
                {
                    return WriteFailure(BridgeErrorCodes.RateLimited);
                }

                if (current.AutomaticGrant is not null && expectedBefore is not null)
                {
                    current.Decision.SetResult(McpWriteDecision.ApprovedOnce);
                }
                else
                {
                    current.AutomaticGrant = null;
                    var target = current.Session.TargetProcess;
                    var prompt = request switch
                    {
                        McpPropertyWriteRequest propertyPrompt => new McpWritePromptRequest(requestId, clientId, request.AttachmentId,
                            target.ProcessId, target.CreationTime, element.ElementHandle, element.Type, element.Name,
                            propertyPrompt.Property, propertyPrompt.ValueType, propertyPrompt.ValuePreview, propertyPrompt.Mode,
                            expectedBefore is null ? null : SetPropertyTool.FormatStringPreview(expectedBefore)),
                        McpScrollIntoViewRequest => McpWritePromptRequest.CreateScrollIntoView(requestId, clientId, request.AttachmentId,
                            target.ProcessId, target.CreationTime, element.ElementHandle, element.Type, element.Name),
                        _ => throw new InvalidOperationException("The write request type is unsupported."),
                    };
                    if (!this.output.TryWrite(prompt.ToWireLine()))
                    {
                        return WriteFailure(BridgeErrorCodes.InspectorError);
                    }

                    current.PromptStartedAt = Stopwatch.GetTimestamp();
                }
            }

            var decision = await current.Decision.Task.WaitAsync(ConsentTimeout, lifetime.Token);
            Task<McpProbeReadResult> applying;
            lock (this.gate)
            {
                if (this.GetPendingWriteError(current, cancellationToken) is { } expired)
                {
                    return WriteFailure(expired);
                }

                if (!current.AcceptsApproval(decision))
                {
                    return WriteFailure(GetWriteDecisionError(decision));
                }

                var applyTimeout = TimeSpan.FromSeconds(5);
                if (current.AutomaticGrant is { } grant)
                {
                    var remaining = grant.Remaining;
                    if (remaining <= TimeSpan.Zero)
                    {
                        this.TryClearWriteGrant();
                        return WriteFailure(BridgeErrorCodes.Cancelled);
                    }

                    if (remaining < applyTimeout)
                    {
                        applyTimeout = remaining;
                    }
                }

                // Consume this approval before dispatch. A lost reply cannot permit a second mutation.
                current.ApplyStarted = true;
                current.Session.RememberWriteReply(request, WriteFailure(BridgeErrorCodes.InspectorError));
                var deadline = DateTimeOffset.UtcNow.Add(applyTimeout);
                applying = request switch
                {
                    McpPropertyWriteRequest { StringValue: { } value } when expectedBefore is { } before
                        => current.Session.ExchangeButtonContentAsync(new ButtonContentRequest(requestId.ToString("N"),
                            request.AttachmentId, deadline, request.ElementHandle, value, before), lifetime.Token),
                    McpScrollIntoViewRequest
                        => current.Session.ExchangeElementActionAsync(new ElementActionRequest(requestId.ToString("N"),
                            request.AttachmentId, deadline, request.ElementHandle, prepareOnly: false), lifetime.Token),
                    _ => throw new InvalidOperationException("The approved write request has no prepared operation."),
                };
            }

            var reply = await applying;
            if (reply.ErrorCode is BridgeErrorCodes.Timeout or BridgeErrorCodes.Cancelled)
            {
                reply = WriteFailure(BridgeErrorCodes.InspectorError);
            }

            lock (this.gate)
            {
                current.Session.RememberWriteReply(request, reply);
                if (!ReferenceEquals(this.FindProbeUnderGate(principal, request.AttachmentId), current.Session))
                {
                    return WriteFailure(BridgeErrorCodes.InspectorError);
                }

                if (request is McpPropertyWriteRequest && decision == McpWriteDecision.ApprovedSession && reply.Data is ButtonContentChange
                    && current.SessionGrantRevocationVersion == this.writeGrantRevocationVersion
                    && this.writeRequestsEnabled && !lifetime.IsCancellationRequested)
                {
                    this.ActivateWriteGrant(current.Session, clientId, request.ElementHandle);
                }

                return reply;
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
            if (this.pendingUiaWrite is { PromptStartedAt: { } uiaStartedAt } uia && uia.RequestId == requestId
                && Stopwatch.GetElapsedTime(uiaStartedAt) < ConsentTimeout && this.GetPendingUiaWriteError(uia) is null)
            {
                uia.Decision.TrySetResult(decision == McpWriteDecision.ApprovedSession ? McpWriteDecision.Denied : decision);
            }

            if (this.pendingWrite is { PromptStartedAt: { } startedAt } current && current.RequestId == requestId
                && Stopwatch.GetElapsedTime(startedAt) < ConsentTimeout
                && this.GetPendingWriteError(current, CancellationToken.None) is null)
            {
                if ((decision is McpWriteDecision.ApprovedOnce or McpWriteDecision.ApprovedSession)
                    && !current.AcceptsApproval(decision))
                {
                    decision = McpWriteDecision.Denied;
                }

                if (current.Decision.TrySetResult(decision) && decision == McpWriteDecision.ApprovedSession)
                {
                    current.SessionGrantRevocationVersion = this.writeGrantRevocationVersion;
                }
            }
        }
    }

    private static McpProbeReadResult WriteFailure(string errorCode) => new(Data: null, errorCode);

    private static bool IsButtonContentWrite(McpPropertyWriteRequest request)
        => request.Property == "Content" && request.Mode == "preserve_binding" && request.ValueType == "string"
            && request.StringValue is not null;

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

        if (write.AutomaticGrant is { } grant && !ReferenceEquals(this.GetActiveWriteGrant(), grant))
        {
            return BridgeErrorCodes.Cancelled;
        }

        return write.Lifetime.IsCancellationRequested || !this.writeRequestsEnabled ? BridgeErrorCodes.Cancelled : null;
    }

    private enum WriteApprovalPolicy
    {
        None,
        Once,
        OnceOrSession,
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

        public WriteApprovalPolicy ApprovalPolicy { get; set; }

        public WriteGrant? AutomaticGrant { get; set; }

        public long? SessionGrantRevocationVersion { get; set; }

        public bool ApplyStarted { get; set; }

        public TaskCompletionSource<McpWriteDecision> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool AcceptsApproval(McpWriteDecision decision)
            => decision switch
            {
                McpWriteDecision.ApprovedOnce => this.ApprovalPolicy != WriteApprovalPolicy.None,
                McpWriteDecision.ApprovedSession => this.ApprovalPolicy == WriteApprovalPolicy.OnceOrSession,
                _ => false,
            };
    }
}
