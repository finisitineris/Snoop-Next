namespace Snoop;

using System;
using Snoop.Infrastructure;

internal sealed partial class McpHostController
{
    public bool IsUiaScope { get; private set; }

    public WindowInfo? UiaWindow { get; private set; }

    public void SelectScope(bool isUia, WindowInfo? window)
    {
        this.dispatcher.VerifyAccess();
        if (this.host is not null || this.State is not (McpHostState.Stopped or McpHostState.Failed))
        {
            return;
        }

        using var verified = window is { IsUiaTarget: true } && isUia ? OpenUiaTarget(window) : null;
        this.IsUiaScope = isUia;
        this.UiaWindow = verified is null ? null : window;
        this.Changed?.Invoke(this, EventArgs.Empty);
    }

    public WindowInfo? FindUiaTarget(int processId, long creationTime, long windowHandle)
        => this.UiaWindow is { } target && target.OwningProcessId == processId
           && target.ProcessCreationTime == creationTime && target.HWnd.ToInt64() == windowHandle
            ? target
            : null;

    internal static NativeMethods.ProcessHandle? OpenUiaTarget(WindowInfo target)
    {
        var process = NativeMethods.OpenVerifiedWindowProcess(target.HWnd, target.OwningProcessId, target.ProcessCreationTime);
        if (process is not null && !AppChooser.IsVisibleDesktopWindow(target.HWnd))
        {
            process.Dispose();
            return null;
        }

        return process;
    }

    private bool IsValidRequestScope(int processId, long creationTime, long? windowHandle)
        => windowHandle is { } hwnd
            ? this.FindUiaTarget(processId, creationTime, hwnd) is not null
            : !this.IsUiaScope;
}
