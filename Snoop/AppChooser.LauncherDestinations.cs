namespace Snoop;

using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Snoop.Data;
using Snoop.Infrastructure;

public partial class AppChooser
{
    private LauncherEventRegistration? launcherMcpDashboardEvent;
    private LauncherEventRegistration? launcherSettingsEvent;
    private int launcherSettingsPending;

    private void RegisterLauncherDestinations(Guid token)
    {
        this.launcherMcpDashboardEvent = LauncherEventRegistration.TryRegister(
            TransientSettingsData.GetLauncherMcpDashboardEventName(token), this.QueueLauncherMcpDashboard);
        this.launcherSettingsEvent = LauncherEventRegistration.TryRegister(
            TransientSettingsData.GetLauncherSettingsEventName(token), this.QueueLauncherSettings);
    }

    private void QueueLauncherMcpDashboard(object? state, bool timedOut)
    {
        if (!this.Dispatcher.HasShutdownStarted)
        {
            _ = this.Dispatcher.InvokeAsync(() => this.OpenLauncherDestination(this.OpenMcpDashboard), DispatcherPriority.Normal);
        }
    }

    private void QueueLauncherSettings(object? state, bool timedOut)
    {
        if (this.Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref this.launcherSettingsPending, 1) != 0)
        {
            return;
        }

        _ = this.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                this.OpenLauncherDestination(() => SettingsCommand.Execute(null, this));
            }
            finally
            {
                Volatile.Write(ref this.launcherSettingsPending, 0);
            }
        }, DispatcherPriority.Normal);
    }

    private void OpenLauncherDestination(Action open)
    {
        if (!this.Dispatcher.HasShutdownStarted && this.CanStartAttach)
        {
            this.RestoreLauncherWindow();
            open();
        }
    }

    private void RestoreLauncherWindow()
    {
        if (this.WindowState == WindowState.Minimized)
        {
            this.WindowState = WindowState.Normal;
        }

        if (!this.IsVisible)
        {
            this.Show();
        }

        this.Activate();
    }

    private sealed class LauncherEventRegistration : IDisposable
    {
        private readonly EventWaitHandle signal;
        private readonly RegisteredWaitHandle wait;

        private LauncherEventRegistration(EventWaitHandle signal, RegisteredWaitHandle wait)
        {
            this.signal = signal;
            this.wait = wait;
        }

        public static LauncherEventRegistration? TryRegister(string eventName, WaitOrTimerCallback callback)
        {
            EventWaitHandle? signal = null;
            try
            {
                signal = new EventWaitHandle(false, EventResetMode.AutoReset, eventName, out var createdNew);
                if (createdNew)
                {
                    var wait = ThreadPool.RegisterWaitForSingleObject(signal, callback, null, Timeout.Infinite, executeOnlyOnce: false);
                    return new LauncherEventRegistration(signal, wait);
                }

                signal.Dispose();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
            {
                signal?.Dispose();
                LogHelper.WriteWarning(exception);
            }

            return null;
        }

        public void Dispose()
        {
            this.wait.Unregister(null);
            this.signal.Dispose();
        }
    }
}
