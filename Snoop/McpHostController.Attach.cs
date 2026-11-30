namespace Snoop;

using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

internal sealed partial class McpHostController
{
    private ApprovedAttach? approvedAttach;
    private ApprovedAttach? activeAttach;

    public event Action<WindowInfo>? AttachmentReady;

    public Func<WindowInfo, McpAttachRequest, Guid, int, long, CancellationToken, Task<McpAttachOutcome>>? LaunchApprovedTarget
    {
        private get;
        set;
    }

    private async void HandleAttachLaunchRequested(McpAuditReader reader, Guid requestId, Guid attachmentId)
    {
        if (!ReferenceEquals(this.auditReader, reader) || this.State != McpHostState.Running || this.host is not { } current)
        {
            return;
        }

        if (this.approvedAttach is not { } approved || approved.Request.RequestId != requestId
            || !this.clients.Contains(approved.Request.ClientId))
        {
            await this.TryWriteControlAsync(current, McpAttachRequest.FormatLaunched(requestId, McpAttachOutcome.Cancelled));
            return;
        }

        if (approved.Started)
        {
            return;
        }

        approved.Started = true;
        approved.AttachmentId = attachmentId;
        using var cancellation = new CancellationTokenSource();
        approved.Cancellation = cancellation;
        var outcome = McpAttachOutcome.Unavailable;
        try
        {
            if (this.LaunchApprovedTarget is { } launch)
            {
                outcome = await launch(approved.Target, approved.Request, attachmentId,
                    current.Id, current.StartTime.ToUniversalTime().ToFileTimeUtc(), cancellation.Token);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            // An exited Host or unusable target cannot authorize starting a Probe.
        }
        finally
        {
            approved.Cancellation = null;
        }

        if (ReferenceEquals(this.approvedAttach, approved) && !cancellation.IsCancellationRequested)
        {
            approved.Launched = outcome == McpAttachOutcome.Launched;
            var sent = await this.TryWriteControlAsync(current, McpAttachRequest.FormatLaunched(requestId, outcome));
            if ((!approved.Launched || !sent) && ReferenceEquals(this.approvedAttach, approved))
            {
                this.ClearApprovedAttach();
            }
        }
    }

    private void HandleAttachmentReady(McpAuditReader reader, Guid requestId)
    {
        if (ReferenceEquals(this.auditReader, reader) && this.State == McpHostState.Running
            && this.approvedAttach is { Launched: true } approved && approved.Request.RequestId == requestId
            && this.clients.Contains(approved.Request.ClientId))
        {
            this.approvedAttach = null;
            this.activeAttach = approved;
            this.SetPendingWrite(null);
            this.SetActiveWriteGrant(null);
            this.AttachmentReady?.Invoke(approved.Target);
        }
    }

    private void ClearApprovedAttach()
    {
        var approved = this.approvedAttach;
        this.approvedAttach = null;
        approved?.Cancellation?.Cancel();
    }

    private sealed class ApprovedAttach
    {
        public ApprovedAttach(McpAttachRequest request, WindowInfo target)
        {
            this.Request = request;
            this.Target = target;
        }

        public McpAttachRequest Request { get; }

        public WindowInfo Target { get; }

        public Guid AttachmentId { get; set; }

        public bool Started { get; set; }

        public bool Launched { get; set; }

        public CancellationTokenSource? Cancellation { get; set; }
    }
}
