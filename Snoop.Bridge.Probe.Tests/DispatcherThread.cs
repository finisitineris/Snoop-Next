namespace Snoop.Bridge.Probe.Tests;

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

internal sealed class DispatcherThread : IDisposable
{
    public static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(8);

    private readonly Thread thread;

    public DispatcherThread()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        this.thread.SetApartmentState(ApartmentState.STA);
        this.thread.Start();
        if (!ready.Task.Wait(WaitLimit))
        {
            throw new TimeoutException("The test dispatcher did not start.");
        }

        this.Dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    public Dispatcher Dispatcher { get; }

    public T Invoke<T>(Func<T> action)
        => this.Dispatcher.Invoke(action, DispatcherPriority.Send, CancellationToken.None, WaitLimit);

    public void Invoke(Action action)
        => this.Dispatcher.Invoke(action, DispatcherPriority.Send, CancellationToken.None, WaitLimit);

    public void Dispose() => this.Stop();

    public void Stop()
    {
        if (!this.Dispatcher.HasShutdownStarted)
        {
            this.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        }

        if (!this.thread.Join(WaitLimit))
        {
            throw new TimeoutException("The test dispatcher did not shut down.");
        }
    }
}
