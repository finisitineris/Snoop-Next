namespace Snoop;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Snoop.Infrastructure;

public partial class AppChooser
{
    private static readonly DependencyPropertyKey HasTargetExitNoticePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasTargetExitNotice), typeof(bool), typeof(AppChooser), new PropertyMetadata(false));

    private readonly DispatcherTimer targetExitTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };

    private DispatcherOperation? targetObservationUpdate;
    private TargetObservation? observedTarget;
    private WindowInfo? pendingExitedTarget;

    public bool HasTargetExitNotice => (bool)this.GetValue(HasTargetExitNoticePropertyKey.DependencyProperty);

    private void HandleCurrentTargetChanged(object? sender, EventArgs e)
    {
        if (this.isClosed || this.targetObservationUpdate is not null)
        {
            return;
        }

        // Discovery and filtering can temporarily move the current row while rebuilding the view.
        this.targetObservationUpdate = this.Dispatcher.InvokeAsync(() =>
        {
            this.targetObservationUpdate = null;
            this.ObserveCurrentTarget();
        }, DispatcherPriority.Normal);
    }

    private void ObserveCurrentTarget()
    {
        var window = this.WindowInfos.CurrentItem as WindowInfo;
        var watchedWindow = this.observedTarget?.Window ?? this.pendingExitedTarget;
        if (ReferenceEquals(window, watchedWindow))
        {
            return;
        }

        this.StopObservingTarget();
        this.pendingExitedTarget = null;
        if (window is null || this.isClosed)
        {
            return;
        }

        this.SetValue(HasTargetExitNoticePropertyKey, false);
        var processId = window.OwningProcessId;
        if (processId <= 0)
        {
            return;
        }

        NativeMethods.GetWindowThreadProcessId(window.HWnd, out var ownerId);
        if (ownerId != processId)
        {
            this.CheckMissingTargetProcess(window, processId);
            return;
        }

        var process = NativeMethods.OpenProcess(NativeMethods.ProcessAccessFlags.Synchronize, false, processId);
        NativeMethods.GetWindowThreadProcessId(window.HWnd, out ownerId);
        if (process.IsInvalid || (ownerId != processId && NativeMethods.WaitForSingleObject(process, 0) != NativeMethods.WaitResult.WAIT_OBJECT_0))
        {
            process.Dispose();
            this.CheckMissingTargetProcess(window, processId);
            return;
        }

        this.observedTarget = new TargetObservation(window, process);
        this.targetExitTimer.Start();
    }

    private void CheckMissingTargetProcess(WindowInfo window, int processId)
    {
        // A window can also disappear while its process is still running.
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited)
            {
                return;
            }
        }
        catch (ArgumentException)
        {
            // The process ID is no longer present.
        }
        catch (Win32Exception ex)
        {
            LogHelper.WriteWarning(ex);
            return;
        }

        this.ApplyConfirmedTargetExit(window);
    }

    private void HandleTargetExitTick(object? sender, EventArgs e)
        => this.CheckSelectedTargetExit();

    private WindowInfo? CheckSelectedTargetExit()
    {
        if (this.pendingExitedTarget is { } exitedTarget)
        {
            return this.ApplyConfirmedTargetExit(exitedTarget);
        }

        if (this.observedTarget is not { } target)
        {
            return null;
        }

        var wait = NativeMethods.WaitForSingleObject(target.Process, 0);
        if (wait == NativeMethods.WaitResult.WAIT_TIMEOUT)
        {
            return null;
        }

        this.StopObservingTarget();
        return wait == NativeMethods.WaitResult.WAIT_OBJECT_0 ? this.ApplyConfirmedTargetExit(target.Window) : null;
    }

    private WindowInfo? ApplyConfirmedTargetExit(WindowInfo target)
    {
        this.pendingExitedTarget = null;
        if (!ReferenceEquals(this.WindowInfos.CurrentItem, target))
        {
            return null;
        }

        if (this.IsAttaching)
        {
            this.pendingExitedTarget = target;
            return null;
        }

        this.WindowInfos.MoveCurrentToPosition(-1);
        this.SetValue(HasTargetExitNoticePropertyKey, true);
        WindowInfo.ClearCachedWindowHandleInfo();
        this.Refresh(selectSingleTarget: false);
        CommandManager.InvalidateRequerySuggested();
        return target;
    }

    private void StopObservingTarget()
    {
        this.targetExitTimer.Stop();
        this.observedTarget?.Process.Dispose();
        this.observedTarget = null;
    }

    private sealed class TargetObservation
    {
        public TargetObservation(WindowInfo window, NativeMethods.ProcessHandle process)
        {
            this.Window = window;
            this.Process = process;
        }

        public WindowInfo Window { get; }

        public NativeMethods.ProcessHandle Process { get; }
    }
}
