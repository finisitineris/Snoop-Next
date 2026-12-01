namespace Snoop;

using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Snoop.Infrastructure;
using Snoop.Views;

public partial class AppChooser
{
    private McpWriteConsentDialog? mcpWriteDialog;

    private bool CanShowMcpWriteDialog => !this.isClosed && this.IsVisible && this.WindowState != WindowState.Minimized;

    private async void HandleMcpWriteConsentChanged(object? sender, EventArgs e)
    {
        if (sender is not McpHostController controller)
        {
            return;
        }

        var request = controller.PendingWrite;
        if (this.mcpWriteDialog is { } previous && previous.Request.RequestId == request?.RequestId)
        {
            return;
        }

        this.CloseMcpWriteDialog();
        if (request is null)
        {
            return;
        }

        if (!this.CanShowMcpWriteDialog)
        {
            await controller.CompleteWriteConsentAsync(request, McpWriteDecision.Unavailable);
            return;
        }

        var target = controller.FindWriteTarget(request);
        using var process = OpenMcpWriteTarget(request, target);
        if (process is null)
        {
            await controller.CompleteWriteConsentAsync(request, McpWriteDecision.TargetExited);
            return;
        }

        var path = ReadMcpTargetImagePath(process);
        var name = path is null ? ReadMcpTargetName(request.ProcessId) : Path.GetFileName(path);
        if (name is null || name.Length == 0)
        {
            await controller.CompleteWriteConsentAsync(request, McpWriteDecision.Unavailable);
            return;
        }

        var dialog = new McpWriteConsentDialog(request, name, target) { Owner = this };
        this.mcpWriteDialog = dialog;
        dialog.Closed += this.HandleMcpWriteDialogClosed;
        dialog.Show();
    }

    private void CloseMcpWriteDialog()
    {
        if (this.mcpWriteDialog is { } dialog)
        {
            this.mcpWriteDialog = null;
            dialog.Closed -= this.HandleMcpWriteDialogClosed;
            dialog.Close();
        }
    }

    private async void HandleMcpWriteDialogClosed(object? sender, EventArgs e)
    {
        if (sender is not McpWriteConsentDialog dialog || !ReferenceEquals(this.mcpWriteDialog, dialog))
        {
            return;
        }

        this.mcpWriteDialog = null;
        dialog.Closed -= this.HandleMcpWriteDialogClosed;
        if (this.mcpHostController is { } controller)
        {
            var request = dialog.Request;
            var decision = dialog.Decision;
            if (decision is McpWriteDecision.ApprovedOnce or McpWriteDecision.ApprovedSession)
            {
                var target = controller.FindWriteTarget(request);
                using var process = this.CanShowMcpWriteDialog ? OpenMcpWriteTarget(request, target) : null;
                if (process is null)
                {
                    decision = McpWriteDecision.TargetExited;
                }
            }

            await controller.CompleteWriteConsentAsync(request, decision);
        }
    }

    private static NativeMethods.ProcessHandle? OpenMcpWriteTarget(McpWritePromptRequest request, WindowInfo? target)
        => target is null ? null
            : request.WindowHandle is null ? OpenMcpAttachTarget(target, request.ProcessId, request.ProcessCreationTime)
            : McpHostController.OpenUiaTarget(target);

    private async void HandleMcpWriteOwnerStateChanged(object? sender, EventArgs e)
        => await this.CancelMcpWriteWhenOwnerUnavailableAsync();

    private async void HandleMcpWriteOwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        => await this.CancelMcpWriteWhenOwnerUnavailableAsync();

    private async Task CancelMcpWriteWhenOwnerUnavailableAsync()
    {
        if (this.CanShowMcpWriteDialog || this.mcpHostController is not { } controller)
        {
            return;
        }

        if (controller.PendingWrite is { } write)
        {
            await controller.CompleteWriteConsentAsync(write, McpWriteDecision.Unavailable);
        }

        if (controller.PendingAttach is { WindowHandle: not null } attach)
        {
            await controller.CompleteAttachConsentAsync(attach, McpAttachOutcome.Unavailable);
        }
    }
}
