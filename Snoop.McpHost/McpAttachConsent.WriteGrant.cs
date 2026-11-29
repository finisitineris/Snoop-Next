namespace Snoop;

using System;
using System.Diagnostics;
using System.Threading;

internal sealed partial class McpAttachConsent
{
    private static readonly TimeSpan WriteGrantLifetime = TimeSpan.FromMinutes(McpWriteControl.GrantLifetimeMinutes);
    private WriteGrant? activeWriteGrant;
    private long writeGrantRevocationVersion;

    public bool TryRevokeWriteGrant(Guid commandId, Guid grantId)
    {
        lock (this.gate)
        {
            if (this.activeWriteGrant?.Notice.GrantId == grantId)
            {
                // A session approval received before this command can finish its one write,
                // but it cannot leave a replacement grant after the user revokes.
                this.writeGrantRevocationVersion++;
                if (!this.TryClearWriteGrant())
                {
                    return false;
                }
            }

            return this.output.TryWrite(McpClientRegistry.FormatControlReply(commandId, McpClientResult.WriteGrantRevoked));
        }
    }

    private WriteGrant? FindAutomaticWriteGrant(McpProbeSession session, McpPropertyWriteRequest request)
        => IsButtonContentWrite(request) && this.GetActiveWriteGrant() is { } grant
            && ReferenceEquals(session, grant.Session) && request.ElementHandle == grant.Notice.ElementHandle
            ? grant : null;

    private WriteGrant? GetActiveWriteGrant()
    {
        if (this.activeWriteGrant is { } grant && grant.Remaining <= TimeSpan.Zero)
        {
            this.TryClearWriteGrant();
        }

        return this.activeWriteGrant;
    }

    private void ActivateWriteGrant(McpProbeSession session, Guid clientId, string elementHandle)
    {
        if (!this.TryClearWriteGrant())
        {
            return;
        }

        var notice = new McpWriteGrant(Guid.NewGuid(), clientId, session.AttachmentId, elementHandle,
            DateTime.UtcNow.Add(WriteGrantLifetime));
        if (this.output.TryWrite(notice.ToWireLine()))
        {
            var grant = new WriteGrant(session, notice);
            this.activeWriteGrant = grant;
            grant.Expiry = new Timer(_ => this.ExpireWriteGrant(grant), null, WriteGrantLifetime, Timeout.InfiniteTimeSpan);
        }
    }

    private void ExpireWriteGrant(WriteGrant grant)
    {
        lock (this.gate)
        {
            if (ReferenceEquals(this.activeWriteGrant, grant))
            {
                var remaining = grant.Remaining;
                if (remaining > TimeSpan.Zero)
                {
                    grant.Expiry?.Change(remaining, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    this.TryClearWriteGrant();
                }
            }
        }
    }

    private bool TryClearWriteGrant()
    {
        if (this.activeWriteGrant is not { } grant)
        {
            return true;
        }

        this.activeWriteGrant = null;
        grant.Expiry?.Dispose();
        if (this.pendingWrite is { } pending && ReferenceEquals(pending.AutomaticGrant, grant))
        {
            pending.Lifetime.Cancel();
        }

        return this.output.TryWrite(McpWriteControl.FormatGrantCleared(grant.Notice.GrantId));
    }

    private sealed class WriteGrant
    {
        private readonly long startedAt = Stopwatch.GetTimestamp();

        public WriteGrant(McpProbeSession session, McpWriteGrant notice)
        {
            this.Session = session;
            this.Notice = notice;
        }

        public McpProbeSession Session { get; }

        public McpWriteGrant Notice { get; }

        public Timer? Expiry { get; set; }

        public TimeSpan Remaining => WriteGrantLifetime - Stopwatch.GetElapsedTime(this.startedAt);
    }
}
