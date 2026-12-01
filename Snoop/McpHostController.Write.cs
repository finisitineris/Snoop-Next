namespace Snoop;

using System;
using System.Diagnostics;
using System.Threading.Tasks;

internal sealed partial class McpHostController
{
    private Process? enablingWriteMode;

    public event EventHandler? WriteConsentChanged;

    public bool WriteRequestsAllowed { get; private set; }

    public bool CanChangeWriteRequestMode => this.HasClientControl;

    public McpWritePromptRequest? PendingWrite { get; private set; }

    public McpWriteGrant? ActiveWriteGrant { get; private set; }

    public bool CanRevokeWriteGrant => this.HasClientControl && this.ActiveWriteGrant is not null;

    public async Task SetAllowWriteRequestsAsync(bool allow)
    {
        this.dispatcher.VerifyAccess();
        if (!this.CanChangeWriteRequestMode || this.WriteRequestsAllowed == allow
            || this.host is not { } current || this.auditReader is not { } reader)
        {
            return;
        }

        if (allow)
        {
            this.enablingWriteMode = current;
        }
        else
        {
            this.WriteRequestsAllowed = false;
            this.SetPendingWrite(null);
            this.SetActiveWriteGrant(null);
        }

        this.BeginClientOperation(current);
        try
        {
            var commandId = Guid.NewGuid();
            var expected = allow ? McpClientResult.WriteRequestsAllowed : McpClientResult.ReadOnly;
            if (await this.SendClientCommandAsync(current, reader, commandId, McpWriteControl.FormatMode(commandId, allow), expected))
            {
                this.WriteRequestsAllowed = allow;
            }
        }
        finally
        {
            if (ReferenceEquals(this.enablingWriteMode, current))
            {
                this.enablingWriteMode = null;
            }

            this.EndClientOperation(current);
        }
    }

    public async Task<bool> RevokeWriteGrantAsync(Guid grantId)
    {
        this.dispatcher.VerifyAccess();
        if (!this.CanRevokeWriteGrant || this.ActiveWriteGrant?.GrantId != grantId
            || this.host is not { } current || this.auditReader is not { } reader)
        {
            return false;
        }

        this.BeginClientOperation(current);
        try
        {
            var commandId = Guid.NewGuid();
            var command = McpWriteControl.FormatGrantRevoke(commandId, grantId);
            if (!await this.SendClientCommandAsync(current, reader, commandId, command, McpClientResult.WriteGrantRevoked))
            {
                return false;
            }

            if (this.ActiveWriteGrant?.GrantId == grantId)
            {
                this.SetActiveWriteGrant(null);
            }

            return true;
        }
        finally
        {
            this.EndClientOperation(current);
        }
    }

    public WindowInfo? FindWriteTarget(McpWritePromptRequest request)
    {
        this.dispatcher.VerifyAccess();
        if (request.WindowHandle is { } windowHandle)
        {
            return this.FindUiaTarget(request.ProcessId, request.ProcessCreationTime, windowHandle);
        }

        return this.activeAttach is { } active && active.AttachmentId == request.AttachmentId
               && active.Request.ClientId == request.ClientId && active.Request.ProcessId == request.ProcessId
               && active.Request.ProcessCreationTime == request.ProcessCreationTime
            ? active.Target
            : null;
    }

    public Task<bool> CompleteWriteConsentAsync(McpWritePromptRequest request, McpWriteDecision decision)
    {
        this.dispatcher.VerifyAccess();
        if (!ReferenceEquals(this.PendingWrite, request) || this.host is not { } current
            || this.State != McpHostState.Running || !this.clients.Contains(request.ClientId)
            || (decision == McpWriteDecision.ApprovedOnce && !request.CanApproveOnce)
            || (decision == McpWriteDecision.ApprovedSession && !request.CanApproveSession))
        {
            return Task.FromResult(false);
        }

        if (request.WindowHandle is not null && decision == McpWriteDecision.ApprovedOnce)
        {
            if (!this.WriteRequestsAllowed && !ReferenceEquals(this.enablingWriteMode, current))
            {
                decision = McpWriteDecision.Cancelled;
            }
            else
            {
                var target = this.FindWriteTarget(request);
                using var process = target is null ? null : OpenUiaTarget(target);
                if (process is null)
                {
                    decision = McpWriteDecision.TargetExited;
                }
            }
        }

        this.SetPendingWrite(null);
        return this.TryWriteControlAsync(current, McpWriteControl.FormatDecision(request.RequestId, decision));
    }

    private void SetPendingWrite(McpWritePromptRequest? request)
    {
        if (!ReferenceEquals(this.PendingWrite, request))
        {
            this.PendingWrite = request;
            this.WriteConsentChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SetActiveWriteGrant(McpWriteGrant? grant)
    {
        if (this.ActiveWriteGrant?.GrantId != grant?.GrantId)
        {
            this.ActiveWriteGrant = grant;
            this.Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void HandleWriteGrantActivated(McpAuditReader reader, McpWriteGrant grant)
    {
        if (ReferenceEquals(this.auditReader, reader) && this.host is { } current
            && this.State == McpHostState.Running && this.Error == McpHostError.None
            && (this.WriteRequestsAllowed || ReferenceEquals(this.enablingWriteMode, current))
            && this.activeAttach is { } active && active.AttachmentId == grant.AttachmentId
            && active.Request.ClientId == grant.ClientId && this.clients.Contains(grant.ClientId)
            && grant.ExpiresUtc > DateTime.UtcNow)
        {
            this.SetActiveWriteGrant(grant);
        }
    }

    private void HandleWriteGrantCleared(McpAuditReader reader, Guid grantId)
    {
        if (ReferenceEquals(this.auditReader, reader) && this.ActiveWriteGrant?.GrantId == grantId)
        {
            this.SetActiveWriteGrant(null);
        }
    }

    private async void HandleWriteRequested(McpAuditReader reader, McpWritePromptRequest request)
    {
        if (!ReferenceEquals(this.auditReader, reader) || this.host is not { } current
            || this.State != McpHostState.Running || this.Error != McpHostError.None)
        {
            return;
        }

        // The private Host can enqueue its first prompt before the mode acknowledgement resumes on the dispatcher.
        if ((!this.WriteRequestsAllowed && !ReferenceEquals(this.enablingWriteMode, current)) || !this.clients.Contains(request.ClientId))
        {
            await this.TryWriteControlAsync(current, McpWriteControl.FormatDecision(request.RequestId, McpWriteDecision.Cancelled));
        }
        else if (this.PendingWrite is not null || this.PendingAttach is not null || this.approvedAttach is not null)
        {
            await this.TryWriteControlAsync(current, McpWriteControl.FormatDecision(request.RequestId, McpWriteDecision.Busy));
        }
        else if (!this.IsValidRequestScope(request.ProcessId, request.ProcessCreationTime, request.WindowHandle)
                 || this.FindWriteTarget(request) is null)
        {
            await this.TryWriteControlAsync(current, McpWriteControl.FormatDecision(request.RequestId, McpWriteDecision.Unavailable));
        }
        else
        {
            this.SetPendingWrite(request);
        }
    }

    private void HandleWriteCancelled(McpAuditReader reader, Guid requestId)
    {
        if (ReferenceEquals(this.auditReader, reader) && this.PendingWrite?.RequestId == requestId)
        {
            this.SetPendingWrite(null);
        }
    }
}
