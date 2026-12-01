namespace Snoop;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Snoop.Data;
using Snoop.Infrastructure;
using Snoop.Views;

public partial class AppChooser
{
    private const int DwmWindowAttributeCloaked = 14;

    private McpHostController? mcpHostController;
    private McpDashboard? mcpDashboard;
    private McpAttachConsentDialog? mcpAttachDialog;
    private Task<AttachResult>? mcpAttachWorker;
    private bool waitingForMcpAttach;

    private void HandleOpenMcpDashboard(object sender, RoutedEventArgs e)
        => this.OpenMcpDashboard();

    private void OpenMcpDashboard()
    {
        if (this.mcpHostController is null)
        {
            this.mcpHostController = new McpHostController { LaunchApprovedTarget = this.LaunchApprovedMcpTargetAsync };
            this.mcpHostController.AttachConsentChanged += this.HandleMcpAttachConsentChanged;
            this.mcpHostController.WriteConsentChanged += this.HandleMcpWriteConsentChanged;
            this.StateChanged += this.HandleMcpWriteOwnerStateChanged;
            this.IsVisibleChanged += this.HandleMcpWriteOwnerVisibilityChanged;
            this.mcpHostController.AttachmentReady += this.SelectMcpAttachedTarget;
        }

        this.mcpHostController.SelectScope(this.IsUiaTargetMode, this.WindowInfos.CurrentItem as WindowInfo);
        if (this.mcpDashboard is { } dashboard)
        {
            if (dashboard.WindowState == WindowState.Minimized)
            {
                dashboard.WindowState = WindowState.Normal;
            }

            dashboard.Activate();
            return;
        }

        dashboard = new McpDashboard(this.mcpHostController) { Owner = this };
        this.mcpDashboard = dashboard;
        dashboard.Closed += (_, _) => this.mcpDashboard = null;
        dashboard.Show();
    }

    private async void HandleMcpAttachConsentChanged(object? sender, EventArgs e)
    {
        if (sender is not McpHostController controller)
        {
            return;
        }

        var request = controller.PendingAttach;
        if (this.mcpAttachDialog is { } previous && previous.Request.RequestId == request?.RequestId)
        {
            return;
        }

        this.CloseMcpAttachDialog();
        if (request is not { } pending)
        {
            return;
        }

        if (this.isClosed || !this.IsVisible || this.WindowState == WindowState.Minimized)
        {
            await controller.CompleteAttachConsentAsync(pending, McpAttachOutcome.Unavailable);
            return;
        }

        if (pending.WindowHandle is { } hwnd)
        {
            var target = controller.FindUiaTarget(pending.ProcessId, pending.ProcessCreationTime, hwnd);
            if (target is null)
            {
                await controller.CompleteAttachConsentAsync(pending, McpAttachOutcome.TargetExited);
                return;
            }

            using var process = McpHostController.OpenUiaTarget(target);
            if (process is null || !this.TryShowMcpAttachDialog(pending, target, process))
            {
                await controller.CompleteAttachConsentAsync(pending,
                    process is null ? McpAttachOutcome.TargetExited : McpAttachOutcome.Unavailable);
            }

            return;
        }

        foreach (var handle in NativeMethods.GetRootWindowsOfProcess(pending.ProcessId))
        {
            var window = WindowInfo.GetWindowInfo(handle);
            using var process = OpenMcpAttachTarget(window, pending);
            if (process is null)
            {
                continue;
            }

            if (!this.TryShowMcpAttachDialog(pending, window, process))
            {
                await controller.CompleteAttachConsentAsync(pending, McpAttachOutcome.Unavailable);
            }

            return;
        }

        await controller.CompleteAttachConsentAsync(pending, McpAttachOutcome.TargetExited);
    }

    private bool TryShowMcpAttachDialog(McpAttachRequest request, WindowInfo target, NativeMethods.ProcessHandle process)
    {
        var path = ReadMcpTargetImagePath(process);
        var name = path is null ? ReadMcpTargetName(request.ProcessId) : Path.GetFileName(path);
        if (name is not { Length: > 0 })
        {
            return false;
        }

        var dialog = new McpAttachConsentDialog(request, target, name, path) { Owner = this };
        this.mcpAttachDialog = dialog;
        dialog.Closed += this.HandleMcpAttachDialogClosed;
        dialog.Show();
        return true;
    }

    private void CloseMcpAttachDialog()
    {
        if (this.mcpAttachDialog is { } dialog)
        {
            this.mcpAttachDialog = null;
            dialog.Closed -= this.HandleMcpAttachDialogClosed;
            dialog.Close();
        }
    }

    private async void HandleMcpAttachDialogClosed(object? sender, EventArgs e)
    {
        if (sender is not McpAttachConsentDialog dialog || !ReferenceEquals(this.mcpAttachDialog, dialog))
        {
            return;
        }

        this.mcpAttachDialog = null;
        dialog.Closed -= this.HandleMcpAttachDialogClosed;
        if (this.mcpHostController is not { } controller)
        {
            return;
        }

        var outcome = McpAttachOutcome.Denied;
        if (dialog.Approved)
        {
            using var process = dialog.Request.WindowHandle is null
                ? OpenMcpAttachTarget(dialog.Target, dialog.Request)
                : this.CanShowMcpWriteDialog ? McpHostController.OpenUiaTarget(dialog.Target) : null;
            outcome = process is null ? McpAttachOutcome.TargetExited : McpAttachOutcome.Approved;
        }

        await controller.CompleteAttachConsentAsync(dialog.Request, outcome, dialog.Target);
    }

    private async Task<McpAttachOutcome> LaunchApprovedMcpTargetAsync(
        WindowInfo target, McpAttachRequest request, Guid attachmentId,
        int hostProcessId, long hostCreationTime, CancellationToken cancellationToken)
    {
        if (!this.CanStartAttach)
        {
            return McpAttachOutcome.Busy;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return McpAttachOutcome.Cancelled;
        }

        using var process = OpenMcpAttachTarget(target, request);
        if (process is null)
        {
            return McpAttachOutcome.TargetExited;
        }

        this.waitingForMcpAttach = true;
        this.BeginAttachProgress();
        try
        {
            var worker = ProcessInfo.AttachAsync(target.OwningProcessId, target.HWnd, target.ProcessCreationTime,
                SnoopStartTarget.SnoopUI, this.GetLauncherReturnToken(), attachmentId, hostProcessId, hostCreationTime, cancellationToken);
            this.mcpAttachWorker = worker;
            _ = this.ObserveMcpAttachWorkerAsync(worker);
            var interrupted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = cancellationToken.Register(() => interrupted.TrySetResult(true));
            if (await Task.WhenAny(worker, interrupted.Task) != worker || cancellationToken.IsCancellationRequested)
            {
                return McpAttachOutcome.Cancelled;
            }

            var result = await worker;
            if (result.Success)
            {
                return McpAttachOutcome.Launched;
            }

            using var stillOpen = OpenMcpAttachTarget(target, request);
            return stillOpen is null ? McpAttachOutcome.TargetExited : McpAttachOutcome.Unavailable;
        }
        finally
        {
            this.waitingForMcpAttach = false;
            if (!this.isClosed)
            {
                this.SetValue(IsAttachingPropertyKey, false);
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private async Task ObserveMcpAttachWorkerAsync(Task<AttachResult> worker)
    {
        // The worker holds the verified process and protected launch settings until the
        // helper returns, even if the waiting request or launcher is already gone.
        await worker;
        if (ReferenceEquals(this.mcpAttachWorker, worker))
        {
            this.mcpAttachWorker = null;
            if (!this.isClosed)
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private void SelectMcpAttachedTarget(WindowInfo target)
    {
        if (this.isClosed || this.IsUiaTargetMode)
        {
            return;
        }

        if (this.selectSingleTargetAfterRefresh is not null)
        {
            _ = this.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => this.SelectMcpAttachedTarget(target)));
            return;
        }

        using var process = NativeMethods.OpenVerifiedWindowProcess(target.HWnd, target.OwningProcessId, target.ProcessCreationTime);
        if (process is null)
        {
            return;
        }

        var previous = this.windowInfos.FirstOrDefault(item => item.OwningProcessId == target.OwningProcessId);
        if (previous is null)
        {
            this.windowInfos.Add(target);
        }
        else if (!ReferenceEquals(previous, target))
        {
            this.windowInfos[this.windowInfos.IndexOf(previous)] = target;
        }

        if (!this.WindowInfos.Contains(target))
        {
            this.ClearTargetFilters();
        }

        this.WindowInfos.MoveCurrentTo(target);
        CommandManager.InvalidateRequerySuggested();
    }

    private static NativeMethods.ProcessHandle? OpenMcpAttachTarget(WindowInfo window, McpAttachRequest request)
        => OpenMcpAttachTarget(window, request.ProcessId, request.ProcessCreationTime);

    private static NativeMethods.ProcessHandle? OpenMcpAttachTarget(WindowInfo window, int processId, long processCreationTime)
    {
        if (window.IsUiaTarget || window.OwningProcessId != processId || window.ProcessCreationTime != processCreationTime)
        {
            return null;
        }

        var process = NativeMethods.OpenVerifiedWindowProcess(window.HWnd, processId, processCreationTime);
        if (process is not null
            && (!NativeMethods.IsWindowVisible(window.HWnd) || !WpfWindowClass.IsMatch(window.ClassName)
                || DwmGetWindowAttribute(window.HWnd, DwmWindowAttributeCloaked, out var cloaked, sizeof(int)) < 0
                || cloaked != 0))
        {
            process.Dispose();
            return null;
        }

        return process;
    }

    private static string? ReadMcpTargetImagePath(NativeMethods.ProcessHandle process)
    {
        var buffer = new StringBuilder(32768);
        var length = buffer.Capacity;
        return QueryFullProcessImageNameW(process, 0, buffer, ref length) && length > 0
            ? buffer.ToString()
            : null;
    }

    private static string? ReadMcpTargetName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        NativeMethods.ProcessHandle process, uint flags, StringBuilder executablePath, ref int length);
}
