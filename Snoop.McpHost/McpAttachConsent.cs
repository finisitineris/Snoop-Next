namespace Snoop;

using System;
using System.Diagnostics;
using System.IO;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Transport;

internal sealed record McpAttachmentResult(
    McpAttachOutcome Outcome, Guid? AttachmentId = null, DiscoveryCandidate? Target = null,
    bool SupportsElementInspection = false, bool SupportsPropertyReads = false);

internal sealed partial class McpAttachConsent
{
    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromSeconds(McpAttachRequest.ConsentTimeoutSeconds);
    private static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(20);
    private readonly object gate = new();
    private readonly McpClientRegistry clients;
    private readonly McpControlWriter output;
    private Pending? pending;
    private McpProbeSession? activeSession;
    private bool stopped;

    public McpAttachConsent(McpClientRegistry clients, McpControlWriter output)
    {
        this.clients = clients;
        this.output = output;
    }

    public async Task<McpAttachmentResult> RequestAsync(
        McpAttachRequest request, ClaimsPrincipal principal,
        Func<CancellationToken, DiscoveryCandidate?> findTarget, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Pending current;
        lock (this.gate)
        {
            var availability = this.CheckAvailability(principal, cancellationToken);
            if (availability != McpAttachOutcome.Approved)
            {
                return new(availability);
            }

            if (this.HasPendingConsent)
            {
                return new(McpAttachOutcome.Busy);
            }

            if (!this.output.TryWrite(request.ToWireLine()))
            {
                return new(McpAttachOutcome.Unavailable);
            }

            current = new Pending(request, principal, lifetime);
            this.pending = current;
        }

        try
        {
            var decision = await current.Decision.Task.WaitAsync(ConsentTimeout, lifetime.Token);
            if (decision != McpAttachOutcome.Approved)
            {
                return new(decision);
            }

            var target = findTarget(lifetime.Token);
            if (target is null)
            {
                return new(McpAttachOutcome.TargetExited);
            }

            return await this.LaunchAsync(current, target, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            lock (this.gate)
            {
                return new(this.CheckAvailability(principal, cancellationToken));
            }
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException)
        {
            lock (this.gate)
            {
                var availability = this.CheckAvailability(principal, cancellationToken);
                if (availability != McpAttachOutcome.Approved)
                {
                    return new(availability);
                }
            }

            if (current.LaunchRequested && findTarget(cancellationToken) is null)
            {
                return new(McpAttachOutcome.TargetExited);
            }

            return new(exception is TimeoutException or OperationCanceledException
                ? McpAttachOutcome.TimedOut : McpAttachOutcome.Unavailable);
        }
        finally
        {
            lock (this.gate)
            {
                var approved = current.Decision.Task.IsCompletedSuccessfully
                               && current.Decision.Task.Result == McpAttachOutcome.Approved;
                if (!current.DecisionReceived || (approved && !current.Committed))
                {
                    this.output.TryWrite(McpAttachRequest.FormatCancel(request.RequestId));
                }

                this.pending = null;
            }
        }
    }

    public void Complete(Guid requestId, McpAttachOutcome outcome)
    {
        lock (this.gate)
        {
            if (this.pending is { } current && current.Request.RequestId == requestId
                && !current.Lifetime.IsCancellationRequested
                && Stopwatch.GetElapsedTime(current.StartedAt) < ConsentTimeout
                && current.Decision.TrySetResult(outcome))
            {
                current.DecisionReceived = true;
            }
        }
    }

    public void CompleteLaunch(Guid requestId, McpAttachOutcome outcome)
    {
        lock (this.gate)
        {
            if (this.pending is { LaunchRequested: true } current && current.Request.RequestId == requestId)
            {
                current.Launch.TrySetResult(outcome);
            }
        }
    }

    public McpProbeSession? FindProbe(ClaimsPrincipal principal, Guid attachmentId)
    {
        lock (this.gate)
        {
            return this.FindProbeUnderGate(principal, attachmentId);
        }
    }

    public void Revoke(ClaimsPrincipal principal)
    {
        McpProbeSession? retired = null;
        UiaSession? retiredUia = null;
        lock (this.gate)
        {
            if (this.pending is { } current && ReferenceEquals(current.Principal, principal))
            {
                current.Lifetime.Cancel();
            }

            if (this.pendingWrite is { } write && ReferenceEquals(write.Session.Principal, principal))
            {
                write.Lifetime.Cancel();
            }

            if (this.pendingUiaWrite is { } uiaWrite && ReferenceEquals(uiaWrite.Session.Principal, principal))
            {
                uiaWrite.Lifetime.Cancel();
            }

            if (this.activeUiaSession is { } uia && ReferenceEquals(uia.Principal, principal))
            {
                retiredUia = uia;
                this.activeUiaSession = null;
            }

            if (this.activeSession is { } session && ReferenceEquals(session.Principal, principal))
            {
                retired = session;
                this.activeSession = null;
                this.TryClearWriteGrant();
            }
        }

        retired?.Dispose();
        retiredUia?.Dispose();
    }

    public void Stop()
    {
        McpProbeSession? retired;
        UiaSession? retiredUia;
        lock (this.gate)
        {
            this.stopped = true;
            this.pending?.Lifetime.Cancel();
            this.pendingWrite?.Lifetime.Cancel();
            this.pendingUiaWrite?.Lifetime.Cancel();
            retiredUia = this.activeUiaSession;
            this.activeUiaSession = null;
            retired = this.activeSession;
            this.activeSession = null;
            this.TryClearWriteGrant();
        }

        retired?.Dispose();
        retiredUia?.Dispose();
    }

    private async Task<McpAttachmentResult> LaunchAsync(Pending current, DiscoveryCandidate target, CancellationToken cancellationToken)
    {
        var attachmentId = Guid.NewGuid();
        var identity = new BridgeProcessIdentity(current.Request.ProcessId, current.Request.ProcessCreationTime);
        using var bootstrap = new BridgeBootstrapServer(attachmentId, identity);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LaunchTimeout);
        var key = RandomNumberGenerator.GetBytes(32);
        var connection = bootstrap.AcceptAsync(key, timeout.Token);
        McpProbeSession? session = null;
        try
        {
            lock (this.gate)
            {
                var availability = this.CheckAvailability(current.Principal, cancellationToken);
                if (availability != McpAttachOutcome.Approved)
                {
                    return new(availability);
                }

                current.LaunchRequested = this.output.TryWrite(McpAttachRequest.FormatLaunch(current.Request.RequestId, attachmentId));
                if (!current.LaunchRequested)
                {
                    return new(McpAttachOutcome.Unavailable);
                }
            }

            var launch = current.Launch.Task.WaitAsync(timeout.Token);
            if (await Task.WhenAny(connection, launch) == connection && !connection.IsCompletedSuccessfully)
            {
                await connection;
            }

            var launched = await launch;
            if (launched != McpAttachOutcome.Launched)
            {
                return new(launched);
            }

            session = new McpProbeSession(current.Principal, attachmentId, identity, key, await connection);
            if (!await session.VerifyReadyAsync(timeout.Token))
            {
                return new(McpAttachOutcome.Unavailable);
            }

            McpProbeSession? retired;
            UiaSession? retiredUia;
            lock (this.gate)
            {
                var availability = this.CheckAvailability(current.Principal, cancellationToken);
                if (availability != McpAttachOutcome.Approved)
                {
                    return new(availability);
                }

                if (session.ConnectionClosed.IsCompleted)
                {
                    return new(McpAttachOutcome.TargetExited);
                }

                timeout.Token.ThrowIfCancellationRequested();
                if (!this.output.TryWrite(McpAttachRequest.FormatReady(current.Request.RequestId)))
                {
                    return new(McpAttachOutcome.Unavailable);
                }

                retired = this.activeSession;
                retiredUia = this.activeUiaSession;
                this.activeUiaSession = null;
                this.activeSession = session;
                this.TryClearWriteGrant();
                current.Committed = true;
            }

            retired?.Dispose();
            retiredUia?.Dispose();
            _ = this.ObserveSessionAsync(session);
            return new(McpAttachOutcome.Attached, attachmentId, target, session.SupportsElementInspection, session.SupportsPropertyReads);
        }
        finally
        {
            timeout.Cancel();
            if (!current.Committed && session is not null)
            {
                session.Dispose();
                _ = this.ObserveSessionAsync(session);
            }
            else if (!current.Committed)
            {
                CryptographicOperations.ZeroMemory(key);
                try
                {
                    (await connection).Dispose();
                }
                catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException or ObjectDisposedException)
                {
                    // A failed or abandoned bootstrap never transfers ownership of its lease.
                }
            }
        }
    }

    private McpAttachOutcome CheckAvailability(ClaimsPrincipal principal, CancellationToken cancellationToken)
        => this.stopped || cancellationToken.IsCancellationRequested
            ? McpAttachOutcome.Cancelled
            : this.clients.IsCurrent(principal) ? McpAttachOutcome.Approved : McpAttachOutcome.ClientDisconnected;

    private McpProbeSession? FindProbeUnderGate(ClaimsPrincipal principal, Guid attachmentId)
        => this.activeSession is { } session && session.AttachmentId == attachmentId
           && ReferenceEquals(session.Principal, principal) && !session.ConnectionClosed.IsCompleted
           && !this.stopped && this.clients.IsCurrent(principal)
            ? session
            : null;

    private async Task ObserveSessionAsync(McpProbeSession session)
    {
        try
        {
            await session.ConnectionClosed;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // An interrupted lease has the same lifetime semantics as EOF.
        }
        finally
        {
            lock (this.gate)
            {
                if (ReferenceEquals(this.activeSession, session))
                {
                    this.activeSession = null;
                    this.TryClearWriteGrant();
                }

                if (this.pendingWrite is { } write && ReferenceEquals(write.Session, session))
                {
                    write.Lifetime.Cancel();
                }
            }

            session.Dispose();
        }
    }

    private sealed class Pending
    {
        public Pending(McpAttachRequest request, ClaimsPrincipal principal, CancellationTokenSource lifetime)
        {
            this.Request = request;
            this.Principal = principal;
            this.Lifetime = lifetime;
        }

        public McpAttachRequest Request { get; }

        public ClaimsPrincipal Principal { get; }

        public CancellationTokenSource Lifetime { get; }

        public long StartedAt { get; } = Stopwatch.GetTimestamp();

        public TaskCompletionSource<McpAttachOutcome> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<McpAttachOutcome> Launch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool DecisionReceived { get; set; }

        public bool LaunchRequested { get; set; }

        public bool Committed { get; set; }
    }
}
