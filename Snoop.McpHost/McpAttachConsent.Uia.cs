namespace Snoop;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;

internal sealed partial class McpAttachConsent
{
    private const int UiaReplayCapacity = 128;
    private UiaTarget? uiaTarget;
    private UiaSession? activeUiaSession;
    private PendingUiaWrite? pendingUiaWrite;

    public void EnableUiaTarget(UiaTarget target) => this.uiaTarget = target;

    public async Task<McpProbeReadResult> ListUiaWindowsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        if (!this.clients.IsCurrent(principal) || this.uiaTarget is not { } target)
        {
            return WriteFailure(BridgeErrorCodes.TargetNotAttached);
        }

        var reply = await target.DiscoverAsync(cancellationToken);
        if (!this.clients.IsCurrent(principal))
        {
            return WriteFailure(BridgeErrorCodes.TargetNotAttached);
        }

        if (reply.Windows is not { } windows)
        {
            return UiaFailure(reply);
        }

        return new McpProbeReadResult(new
        {
            backend = "uia",
            windows = windows.Where(window => target.SelectedWindow is null || target.SelectedWindow == window.WindowHandle).Select(window => new
            {
                processId = target.ProcessId,
                processCreationTime = Decimal(target.CreationTime),
                windowHandle = Decimal(window.WindowHandle),
                window.Title,
                window.ClassName,
            }).ToArray(),
        }, ErrorCode: null);
    }

    public async Task<McpProbeReadResult> RequestUiaAttachAsync(Guid requestId, Guid clientId, ClaimsPrincipal principal,
        int processId, long creationTime, long windowHandle, CancellationToken cancellationToken)
    {
        if (this.uiaTarget is not { } target || target.ProcessId != processId || target.CreationTime != creationTime)
        {
            return WriteFailure(BridgeErrorCodes.TargetNotAttached);
        }

        if (target.SelectedWindow is { } selected && selected != windowHandle)
        {
            return WriteFailure("WINDOW_NOT_FOUND");
        }

        lock (this.gate)
        {
            if (this.GetUiaAvailabilityError(principal, target, cancellationToken) is { } unavailable)
            {
                return WriteFailure(unavailable);
            }
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, target.Lifetime);
        var discovery = await target.DiscoverAsync(lifetime.Token);
        if (discovery.Windows is not { } windows)
        {
            return UiaFailure(discovery);
        }

        if (!Array.Exists(windows, window => window.WindowHandle == windowHandle))
        {
            return WriteFailure("WINDOW_NOT_FOUND");
        }

        Pending current;
        var request = new McpAttachRequest(requestId, clientId, processId, creationTime);
        lock (this.gate)
        {
            if (this.GetUiaAvailabilityError(principal, target, lifetime.Token) is { } unavailable)
            {
                return WriteFailure(unavailable);
            }

            if (this.HasPendingConsent)
            {
                return WriteFailure("CONSENT_BUSY");
            }

            var prompt = string.Join("\t", "UIA_ATTACH_PROMPT1", requestId.ToString("N"), clientId.ToString("N"),
                Decimal(processId), Decimal(creationTime), Decimal(windowHandle));
            if (!this.output.TryWrite(prompt))
            {
                return WriteFailure(BridgeErrorCodes.InspectorError);
            }

            current = new Pending(request, principal, lifetime);
            this.pending = current;
        }

        UiaWorkerProcess? worker = null;
        try
        {
            var decision = await current.Decision.Task.WaitAsync(ConsentTimeout, lifetime.Token);
            if (decision != McpAttachOutcome.Approved)
            {
                return WriteFailure(GetUiaAttachDecisionError(decision));
            }

            lifetime.Token.ThrowIfCancellationRequested();
            worker = target.StartWorker();
            var reply = await worker.ExchangeAsync(new("open", WindowHandle: windowHandle), lifetime.Token);
            McpProbeSession? retiredProbe;
            UiaSession? retiredUia;
            UiaSession session;
            lock (this.gate)
            {
                if (this.GetUiaAvailabilityError(principal, target, lifetime.Token) is { } unavailable)
                {
                    return WriteFailure(unavailable);
                }

                if (reply.Element is not { } root)
                {
                    return UiaFailure(reply);
                }

                session = new UiaSession(principal, Guid.NewGuid(), target, windowHandle, worker);
                retiredProbe = this.activeSession;
                retiredUia = this.activeUiaSession;
                this.activeSession = null;
                this.activeUiaSession = session;
                this.TryClearWriteGrant();
                current.Committed = true;
                worker = null;
            }

            retiredProbe?.Dispose();
            retiredUia?.Dispose();
            var capabilities = target.AllowsActions
                ? new[] { McpUiaTools.TreeName, McpUiaTools.InspectName, McpUiaTools.ActionName }
                : new[] { McpUiaTools.TreeName, McpUiaTools.InspectName };
            return new McpProbeReadResult(new McpUiaAttachmentData(session.AttachmentId, processId, Decimal(creationTime),
                Decimal(windowHandle), reply.Element.ElementId, capabilities),
                ErrorCode: null);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception
                                           or OperationCanceledException or TimeoutException)
        {
            lock (this.gate)
            {
                return WriteFailure(this.GetUiaAvailabilityError(principal, target, lifetime.Token)
                    ?? (exception is TimeoutException ? BridgeErrorCodes.Timeout : BridgeErrorCodes.InspectorError));
            }
        }
        finally
        {
            worker?.Dispose();
            lock (this.gate)
            {
                if (!current.DecisionReceived || (current.Decision.Task.Result == McpAttachOutcome.Approved && !current.Committed))
                {
                    this.output.TryWrite(McpAttachRequest.FormatCancel(requestId));
                }

                this.pending = null;
            }
        }
    }

    public async Task<McpProbeReadResult> ReadUiaAsync(ClaimsPrincipal principal, Guid attachmentId, UiaWorkerRequest request,
        CancellationToken cancellationToken)
    {
        if (this.uiaTarget is not { } target)
        {
            return WriteFailure(BridgeErrorCodes.TargetNotAttached);
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, target.Lifetime);
        UiaSession session;
        Task<UiaWorkerReply> read;
        lock (this.gate)
        {
            if (this.FindUiaUnderGate(principal, attachmentId) is not { } current)
            {
                return WriteFailure(BridgeErrorCodes.TargetNotAttached);
            }

            session = current;
            if (this.GetUiaAvailabilityError(principal, session.Target, lifetime.Token) is { } unavailable)
            {
                return WriteFailure(unavailable);
            }

            if (this.pendingUiaWrite is not null)
            {
                return WriteFailure(BridgeErrorCodes.RateLimited);
            }

            // Reserve the Worker before a write can start its approval preflight.
            read = session.Worker.ExchangeAsync(request, lifetime.Token);
        }

        var reply = await read;
        lock (this.gate)
        {
            if (!ReferenceEquals(this.FindUiaUnderGate(principal, attachmentId), session))
            {
                return WriteFailure(BridgeErrorCodes.TargetNotAttached);
            }

            if (this.GetUiaAvailabilityError(principal, session.Target, lifetime.Token) is { } unavailable)
            {
                return WriteFailure(unavailable);
            }
        }

        if (reply.Element is { } element)
        {
            return new McpProbeReadResult(DescribeUiaElement(element, target.AllowsActions), ErrorCode: null);
        }

        return reply.Nodes is { } nodes
            ? new McpProbeReadResult(new { nodes = nodes.Select(node => DescribeUiaElement(node, includeValues: false)).ToArray(), reply.NextCursor }, ErrorCode: null)
            : UiaFailure(reply);
    }

    public async Task<McpProbeReadResult> RequestUiaWriteAsync(Guid requestId, Guid clientId, ClaimsPrincipal principal, Guid attachmentId,
        string elementHandle, string action, string callerRequestId, string? value, CancellationToken cancellationToken)
    {
        if (this.uiaTarget is not { } target)
        {
            return WriteFailure(BridgeErrorCodes.TargetNotAttached);
        }

        if (!target.AllowsActions)
        {
            return WriteFailure("PERMISSION_DENIED");
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, target.Lifetime);
        var request = new UiaAction(elementHandle, action, callerRequestId, value);
        PendingUiaWrite current;
        lock (this.gate)
        {
            if (this.GetUiaAvailabilityError(principal, target, cancellationToken) is { } unavailable)
            {
                return WriteFailure(unavailable);
            }

            if (!this.writeRequestsEnabled)
            {
                return WriteFailure("PERMISSION_DENIED");
            }

            if (this.FindUiaUnderGate(principal, attachmentId) is not { } session)
            {
                return WriteFailure(BridgeErrorCodes.TargetNotAttached);
            }

            if (this.HasPendingConsent)
            {
                return WriteFailure("CONSENT_BUSY");
            }

            if (session.Replays.TryGetValue(callerRequestId, out var replay))
            {
                return replay.Request == request ? replay.Reply : WriteFailure(BridgeErrorCodes.InvalidValue);
            }

            if (session.Replays.Count >= UiaReplayCapacity)
            {
                return WriteFailure(BridgeErrorCodes.RateLimited);
            }

            current = new PendingUiaWrite(requestId, session, lifetime);
            this.pendingUiaWrite = current;
        }

        try
        {
            var preflight = await current.Session.Worker.ExchangeAsync(
                new("prepare", ElementId: elementHandle, Value: value, Action: action), lifetime.Token);
            lock (this.gate)
            {
                if (this.GetPendingUiaWriteError(current) is { } expired)
                {
                    return WriteFailure(expired);
                }

                if (preflight.Element is not { } element || preflight.PreparationToken is not { Length: > 0 })
                {
                    return UiaFailure(preflight);
                }

                var preview = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    element.Name,
                    element.AutomationId,
                    element.ControlType,
                    before = action == "set_value" ? element.Value : action == "toggle" ? element.ToggleState : null,
                    beforeTruncated = action == "set_value" && element.ValueTruncated,
                    proposedValue = value,
                }, JsonSerializerOptions.Web);
                var prompt = string.Join("\t", "UIA_ACTION_PROMPT1", requestId.ToString("N"), clientId.ToString("N"),
                    attachmentId.ToString("N"), Decimal(target.ProcessId), Decimal(target.CreationTime),
                    Decimal(current.Session.WindowHandle), elementHandle, action, Convert.ToBase64String(preview));
                if (!this.output.TryWrite(prompt))
                {
                    return WriteFailure(BridgeErrorCodes.InspectorError);
                }

                current.PromptStartedAt = Stopwatch.GetTimestamp();
            }

            var decision = await current.Decision.Task.WaitAsync(ConsentTimeout, lifetime.Token);
            Task<UiaWorkerReply> dispatch;
            lock (this.gate)
            {
                if (this.GetPendingUiaWriteError(current) is { } expired)
                {
                    return WriteFailure(expired);
                }

                if (decision != McpWriteDecision.ApprovedOnce)
                {
                    return WriteFailure(GetWriteDecisionError(decision));
                }

                // Reserve the request ID before sending. Losing the response never permits a second dispatch.
                current.Session.Replays.Add(callerRequestId, new UiaReplay(request, WriteFailure("ACTION_OUTCOME_UNKNOWN")));
                dispatch = current.Session.Worker.ExchangeAsync(
                    new(action, ElementId: elementHandle, Value: value, PreparationToken: preflight.PreparationToken),
                    lifetime.Token, mutation: true);
            }

            var result = await dispatch;
            var reply = result.Error is null
                ? new McpProbeReadResult(new { action, dispatched = true }, ErrorCode: null) : UiaFailure(result);
            lock (this.gate)
            {
                current.Session.Replays[callerRequestId] = new UiaReplay(request, reply);
                return ReferenceEquals(this.FindUiaUnderGate(principal, attachmentId), current.Session)
                    ? reply : WriteFailure("ACTION_OUTCOME_UNKNOWN");
            }
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            lock (this.gate)
            {
                return WriteFailure(this.GetPendingUiaWriteError(current)
                    ?? (exception is TimeoutException ? BridgeErrorCodes.Timeout : BridgeErrorCodes.Cancelled));
            }
        }
        finally
        {
            lock (this.gate)
            {
                if (current.PromptStartedAt is not null && !current.Decision.Task.IsCompletedSuccessfully)
                {
                    this.output.TryWrite(McpWriteControl.FormatCancel(requestId));
                }

                this.pendingUiaWrite = null;
            }
        }
    }

    private static object DescribeUiaElement(UiaWorkerElement element, bool includeValues) => new
    {
        elementHandle = element.ElementId,
        parentHandle = element.ParentId,
        element.Depth,
        element.Name,
        element.AutomationId,
        element.ClassName,
        element.ControlType,
        element.FrameworkId,
        element.IsEnabled,
        element.IsOffscreen,
        element.IsPassword,
        element.Patterns,
        Value = includeValues ? element.Value : null,
        ValueTruncated = includeValues && element.Value is not null ? element.ValueTruncated : (bool?)null,
        IsReadOnly = includeValues ? element.IsReadOnly : null,
        ToggleState = includeValues ? element.ToggleState : null,
    };

    private static string Decimal(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static McpProbeReadResult UiaFailure(UiaWorkerReply reply) => WriteFailure(reply.Error switch
    {
        "INVALID_ARGUMENT" => BridgeErrorCodes.InvalidValue,
        "UNSUPPORTED" => BridgeErrorCodes.NotSupported,
        "RESOURCE_LIMIT" => BridgeErrorCodes.RateLimited,
        "OUTCOME_UNKNOWN" => "ACTION_OUTCOME_UNKNOWN",
        "PROVIDER_ERROR" or null => BridgeErrorCodes.InspectorError,
        _ => reply.Error,
    });

    private static string GetUiaAttachDecisionError(McpAttachOutcome outcome) => outcome switch
    {
        McpAttachOutcome.Denied => "PERMISSION_DENIED",
        McpAttachOutcome.Busy => "CONSENT_BUSY",
        McpAttachOutcome.TargetExited => BridgeErrorCodes.TargetExited,
        McpAttachOutcome.Cancelled => BridgeErrorCodes.Cancelled,
        _ => BridgeErrorCodes.InspectorError,
    };

    private string? GetUiaAvailabilityError(ClaimsPrincipal principal, UiaTarget target, CancellationToken cancellationToken)
        => target.HasExited ? BridgeErrorCodes.TargetExited
            : this.GetWriteAvailabilityError(principal, cancellationToken);

    private UiaSession? FindUiaUnderGate(ClaimsPrincipal principal, Guid id)
        => this.activeUiaSession is { } session && session.AttachmentId == id
            && ReferenceEquals(session.Principal, principal) && !this.stopped && this.clients.IsCurrent(principal) ? session : null;

    private string? GetPendingUiaWriteError(PendingUiaWrite write)
        => this.GetUiaAvailabilityError(write.Session.Principal, write.Session.Target, write.Lifetime.Token)
            ?? (!ReferenceEquals(this.activeUiaSession, write.Session) ? BridgeErrorCodes.TargetNotAttached
                : !this.writeRequestsEnabled ? BridgeErrorCodes.Cancelled : null);

    private sealed record UiaAction(string ElementHandle, string Action, string RequestId, string? Value);

    private sealed record UiaReplay(UiaAction Request, McpProbeReadResult Reply);

    private sealed class UiaSession : IDisposable
    {
        private readonly CancellationTokenRegistration targetExit;

        public UiaSession(ClaimsPrincipal principal, Guid attachmentId, UiaTarget target, long windowHandle, UiaWorkerProcess worker)
        {
            this.Principal = principal;
            this.AttachmentId = attachmentId;
            this.Target = target;
            this.WindowHandle = windowHandle;
            this.Worker = worker;
            this.targetExit = target.Lifetime.Register(worker.Dispose);
        }

        public ClaimsPrincipal Principal { get; }

        public Guid AttachmentId { get; }

        public UiaTarget Target { get; }

        public long WindowHandle { get; }

        public UiaWorkerProcess Worker { get; }

        public Dictionary<string, UiaReplay> Replays { get; } = new(StringComparer.Ordinal);

        public void Dispose()
        {
            this.targetExit.Dispose();
            this.Worker.Dispose();
        }
    }

    private sealed record PendingUiaWrite(Guid RequestId, UiaSession Session, CancellationTokenSource Lifetime)
    {
        public TaskCompletionSource<McpWriteDecision> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long? PromptStartedAt { get; set; }
    }
}
