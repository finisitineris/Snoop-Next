namespace Snoop;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Snoop.Infrastructure;
using Snoop.Views;

public partial class AppChooser
{
    private const int DwmWindowAttributeCloaked = 14;

    private McpHostController? mcpHostController;
    private McpDashboard? mcpDashboard;
    private McpAttachConsentDialog? mcpAttachDialog;

    private void HandleOpenMcpDashboard(object sender, RoutedEventArgs e)
    {
        if (this.mcpDashboard is { } dashboard)
        {
            if (dashboard.WindowState == WindowState.Minimized)
            {
                dashboard.WindowState = WindowState.Normal;
            }

            dashboard.Activate();
            return;
        }

        if (this.mcpHostController is null)
        {
            this.mcpHostController = new McpHostController();
            this.mcpHostController.AttachConsentChanged += this.HandleMcpAttachConsentChanged;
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

        foreach (var handle in NativeMethods.GetRootWindowsOfProcess(pending.ProcessId))
        {
            var window = WindowInfo.GetWindowInfo(handle);
            using var process = OpenMcpAttachTarget(window, pending);
            if (process is null)
            {
                continue;
            }

            var path = ReadMcpTargetImagePath(process);
            var name = path is null ? ReadMcpTargetName(pending.ProcessId) : Path.GetFileName(path);
            if (name is null || name.Length == 0)
            {
                await controller.CompleteAttachConsentAsync(pending, McpAttachOutcome.Unavailable);
                return;
            }

            var dialog = new McpAttachConsentDialog(pending, window, name, path) { Owner = this };
            this.mcpAttachDialog = dialog;
            dialog.Closed += this.HandleMcpAttachDialogClosed;
            dialog.Show();
            return;
        }

        await controller.CompleteAttachConsentAsync(pending, McpAttachOutcome.TargetExited);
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
            using var process = OpenMcpAttachTarget(dialog.Target, dialog.Request);
            outcome = process is null ? McpAttachOutcome.TargetExited : McpAttachOutcome.Approved;
        }

        await controller.CompleteAttachConsentAsync(dialog.Request, outcome);
    }

    private static NativeMethods.ProcessHandle? OpenMcpAttachTarget(WindowInfo window, McpAttachRequest request)
    {
        if (window.OwningProcessId != request.ProcessId || window.ProcessCreationTime != request.ProcessCreationTime)
        {
            return null;
        }

        var process = NativeMethods.OpenVerifiedWindowProcess(window.HWnd, request.ProcessId, request.ProcessCreationTime);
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
