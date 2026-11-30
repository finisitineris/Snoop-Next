namespace Snoop;

using System;
using System.Diagnostics;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

internal sealed class McpAttachConsent
{
    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromSeconds(McpAttachRequest.ConsentTimeoutSeconds);
    private readonly object gate = new();
    private readonly McpClientRegistry clients;
    private readonly McpControlWriter output;
    private Pending? pending;
    private bool stopped;

    public McpAttachConsent(McpClientRegistry clients, McpControlWriter output)
    {
        this.clients = clients;
        this.output = output;
    }

    public async Task<McpAttachOutcome> RequestAsync(McpAttachRequest request, ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        Pending current;
        lock (this.gate)
        {
            if (this.stopped || cancellationToken.IsCancellationRequested)
            {
                return McpAttachOutcome.Cancelled;
            }

            if (!this.clients.IsCurrent(principal))
            {
                return McpAttachOutcome.ClientDisconnected;
            }

            if (this.pending is not null)
            {
                return McpAttachOutcome.Busy;
            }

            if (!this.output.TryWrite(request.ToWireLine()))
            {
                return McpAttachOutcome.Unavailable;
            }

            current = new Pending(request.RequestId, principal, cancellationToken);
            this.pending = current;
        }

        try
        {
            return await current.Completion.Task.WaitAsync(ConsentTimeout, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return McpAttachOutcome.Cancelled;
        }
        catch (TimeoutException)
        {
            return McpAttachOutcome.TimedOut;
        }
        finally
        {
            lock (this.gate)
            {
                if (!current.DecisionReceived)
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
            if (this.pending is { } current && current.RequestId == requestId
                && !current.CancellationToken.IsCancellationRequested
                && Stopwatch.GetElapsedTime(current.StartedAt) < ConsentTimeout)
            {
                var decision = this.clients.IsCurrent(current.Principal) ? outcome : McpAttachOutcome.ClientDisconnected;
                if (current.Completion.TrySetResult(decision))
                {
                    current.DecisionReceived = true;
                }
            }
        }
    }

    public McpAttachOutcome ConfirmApproval(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            if (this.stopped || cancellationToken.IsCancellationRequested)
            {
                return McpAttachOutcome.Cancelled;
            }

            return this.clients.IsCurrent(principal) ? McpAttachOutcome.Approved : McpAttachOutcome.ClientDisconnected;
        }
    }

    public void Revoke(ClaimsPrincipal principal)
    {
        lock (this.gate)
        {
            if (this.pending is { } current && ReferenceEquals(current.Principal, principal))
            {
                current.Completion.TrySetResult(McpAttachOutcome.ClientDisconnected);
            }
        }
    }

    public void Stop()
    {
        lock (this.gate)
        {
            this.stopped = true;
            this.pending?.Completion.TrySetResult(McpAttachOutcome.Cancelled);
        }
    }

    private sealed class Pending
    {
        public Pending(Guid requestId, ClaimsPrincipal principal, CancellationToken cancellationToken)
        {
            this.RequestId = requestId;
            this.Principal = principal;
            this.CancellationToken = cancellationToken;
        }

        public Guid RequestId { get; }

        public ClaimsPrincipal Principal { get; }

        public CancellationToken CancellationToken { get; }

        public long StartedAt { get; } = Stopwatch.GetTimestamp();

        public TaskCompletionSource<McpAttachOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool DecisionReceived { get; set; }
    }
}
