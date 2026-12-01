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
    private WindowInfo? pendingUnavailableTarget;
    private bool pendingTargetProcessExited;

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
        var watchedWindow = this.observedTarget?.Window ?? this.pendingUnavailableTarget;
        if (ReferenceEquals(window, watchedWindow))
        {
            return;
        }

        this.StopObservingTarget();
        this.pendingUnavailableTarget = null;
        if (window is null || this.isClosed)
        {
            return;
        }

        this.SetValue(HasTargetExitNoticePropertyKey, false);
        this.SetValue(HasUiaWindowUnavailableNoticePropertyKey, false);
        var processId = window.OwningProcessId;
        if (processId <= 0)
        {
            this.InvalidateSelectedTarget(window, processExited: false);
            return;
        }

        if (!IsSelectedWindowAvailable(window))
        {
            this.CheckUnavailableTarget(window, processId, windowUnavailable: true);
            return;
        }

        if (window.ProcessCreationTime == 0)
        {
            return;
        }

        var process = NativeMethods.OpenProcess(
            NativeMethods.ProcessAccessFlags.QueryLimitedInformation | NativeMethods.ProcessAccessFlags.Synchronize, false, processId);
        var windowUnavailable = !IsSelectedWindowAvailable(window);
        if (process.IsInvalid || windowUnavailable)
        {
            var processExited = !process.IsInvalid
                && NativeMethods.WaitForSingleObject(process, 0) == NativeMethods.WaitResult.WAIT_OBJECT_0;
            process.Dispose();
            if (processExited)
            {
                this.InvalidateSelectedTarget(window, processExited: true);
            }
            else
            {
                this.CheckUnavailableTarget(window, processId, windowUnavailable);
            }

            return;
        }

        var currentCreationTime = NativeMethods.GetProcessCreationFileTime(process);
        if (currentCreationTime != window.ProcessCreationTime)
        {
            process.Dispose();
            if (currentCreationTime != 0)
            {
                this.InvalidateSelectedTarget(window, processExited: false);
            }

            return;
        }

        this.observedTarget = new TargetObservation(window, process);
        this.targetExitTimer.Start();
    }

    private void CheckUnavailableTarget(WindowInfo window, int processId, bool windowUnavailable)
    {
        var processExited = false;
        try
        {
            using var process = Process.GetProcessById(processId);
            processExited = process.HasExited;
        }
        catch (ArgumentException)
        {
            processExited = true;
        }
        catch (Win32Exception ex)
        {
            LogHelper.WriteWarning(ex);
        }

        if (windowUnavailable || processExited)
        {
            this.InvalidateSelectedTarget(window, processExited);
        }
    }

    private void HandleTargetExitTick(object? sender, EventArgs e)
        => this.ReconcileSelectedTarget();

    private WindowInfo? ReconcileSelectedTarget()
    {
        if (this.pendingUnavailableTarget is { } unavailableTarget)
        {
            return this.InvalidateSelectedTarget(unavailableTarget, this.pendingTargetProcessExited);
        }

        if (this.observedTarget is not { } target)
        {
            return null;
        }

        var wait = NativeMethods.WaitForSingleObject(target.Process, 0);
        if (wait == NativeMethods.WaitResult.WAIT_TIMEOUT)
        {
            if (target.Window.IsUiaTarget && !IsUiaWindowAvailable(target.Window))
            {
                this.StopObservingTarget();
                return this.InvalidateSelectedTarget(target.Window, processExited: false);
            }

            return null;
        }

        this.StopObservingTarget();
        return wait == NativeMethods.WaitResult.WAIT_OBJECT_0
            ? this.InvalidateSelectedTarget(target.Window, processExited: true)
            : null;
    }

    private WindowInfo? InvalidateSelectedTarget(WindowInfo target, bool processExited)
    {
        this.pendingUnavailableTarget = null;
        if (!ReferenceEquals(this.WindowInfos.CurrentItem, target))
        {
            return null;
        }

        if (this.IsAttaching)
        {
            this.pendingUnavailableTarget = target;
            this.pendingTargetProcessExited = processExited;
            return null;
        }

        this.WindowInfos.MoveCurrentToPosition(-1);
        this.SetValue(HasTargetExitNoticePropertyKey, processExited);
        this.SetValue(HasUiaWindowUnavailableNoticePropertyKey, target.IsUiaTarget && !processExited);
        WindowInfo.ClearCachedWindowHandleInfo();
        this.Refresh(selectSingleTarget: false);
        CommandManager.InvalidateRequerySuggested();
        return processExited || target.IsUiaTarget ? target : null;
    }

    private static bool IsSelectedWindowAvailable(WindowInfo window)
        => window.IsUiaTarget
            ? IsUiaWindowAvailable(window)
            : NativeMethods.IsWindowOwnedByProcess(window.HWnd, window.OwningProcessId);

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
