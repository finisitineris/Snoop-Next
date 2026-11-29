namespace Snoop.Bridge.Probe;

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Snoop.Bridge.Contracts;

public sealed class VisualTreeProbe : IDisposable
{
    private static readonly TimeSpan MaximumReadTime = TimeSpan.FromSeconds(2);

    private readonly Guid attachmentId;
    private readonly Dispatcher dispatcher;
    private readonly VisualTreeReader reader;
    private readonly object gate = new();
    private Action? cancelActiveRead;
    private bool disposed;

    public VisualTreeProbe(Guid attachmentId, DependencyObject root)
    {
        if (attachmentId == Guid.Empty)
        {
            throw new ArgumentException("An attachment ID is required.", nameof(attachmentId));
        }

        if (root is null)
        {
            throw new ArgumentNullException(nameof(root));
        }

        if (root is not (Visual or Visual3D))
        {
            throw new ArgumentException("The attachment root must be a WPF visual.", nameof(root));
        }

        this.attachmentId = attachmentId;
        this.dispatcher = root.Dispatcher;
        this.dispatcher.VerifyAccess();
        this.reader = new VisualTreeReader(root);
    }

    public async Task<VisualTreeReadResult> ReadAsync(byte[]? frame, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref this.disposed))
        {
            return VisualTreeReadResult.Failure(null, Guid.Empty, BridgeErrorCodes.TargetNotAttached);
        }

        var now = DateTimeOffset.UtcNow;
        if (!IpcRequestCodec.TryDecode(frame, this.attachmentId, now, out var request, out var decodeError) || request is null)
        {
            return VisualTreeReadResult.Failure(null, Guid.Empty, decodeError ?? BridgeErrorCodes.InvalidValue);
        }

        CancellationTokenSource read;
        lock (this.gate)
        {
            if (this.disposed || this.IsTargetDispatcherClosed || cancellationToken.IsCancellationRequested)
            {
                return this.Interrupted(request, cancellationToken);
            }

            if (this.cancelActiveRead is not null)
            {
                return Failed(request, BridgeErrorCodes.RateLimited);
            }

            read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CancellationToken.None);
            this.cancelActiveRead = read.Cancel;
        }

        var latest = now + MaximumReadTime;
        var stopBy = request.DeadlineUtc < latest ? request.DeadlineUtc : latest;
        var remaining = stopBy - DateTimeOffset.UtcNow;
        var response = new TaskCompletionSource<VisualTreeReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = read.Token.Register(() => response.TrySetResult(this.Interrupted(request, cancellationToken)));
        if (remaining <= TimeSpan.Zero)
        {
            read.Cancel();
        }
        else
        {
            read.CancelAfter(remaining);
        }

        // A caller can stop waiting even if a custom WPF visual is still inside a dispatcher callback.
        // The callback retains the slot until it actually exits.
        _ = Task.Run(() => this.CompleteReadAsync(request, read, cancellationToken, stopBy, response));
        return await response.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (this.gate)
        {
            if (this.disposed)
            {
                return;
            }

            Volatile.Write(ref this.disposed, true);
            this.cancelActiveRead?.Invoke();
        }
    }

    private bool IsTargetDispatcherClosed => this.dispatcher.HasShutdownStarted || this.dispatcher.HasShutdownFinished;

    private async Task CompleteReadAsync(
        VisualTreeReadRequest request,
        CancellationTokenSource read,
        CancellationToken caller,
        DateTimeOffset stopBy,
        TaskCompletionSource<VisualTreeReadResult> response)
    {
        var token = read.Token;
        VisualTreeReadResult result;
        var cancelFailedPost = false;
        try
        {
            var operation = this.dispatcher.InvokeAsync(
                () => this.ReadOnDispatcher(request, token, stopBy),
                DispatcherPriority.Background);
            result = await AwaitOperationAsync(operation, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || this.IsTargetDispatcherClosed)
        {
            result = this.Interrupted(request, caller);
        }
        catch (Exception)
        {
            // Target-controlled WPF code can throw during traversal. Keep its details inside the target.
            result = Failed(request, BridgeErrorCodes.InspectorError);
            cancelFailedPost = true;
        }

        lock (this.gate)
        {
            response.TrySetResult(this.disposed ? this.Interrupted(request, caller) : result);
            if (cancelFailedPost)
            {
                // A throwing dispatcher hook can leave an enqueued callback behind.
                read.Cancel();
            }

            this.cancelActiveRead = null;
        }

        read.Dispose();
    }

    private static async Task<VisualTreeReadResult> AwaitOperationAsync(
        DispatcherOperation<VisualTreeReadResult> operation, CancellationToken token)
    {
        var abortRecovery = new TaskCompletionSource<VisualTreeReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Dispatcher hooks run synchronously on abort. Keep them off the caller's cancellation path.
        using var registration = token.Register(() => _ = Task.Run(() =>
        {
            try
            {
                operation.Abort();
            }
            catch (Exception)
            {
                if (operation.Status == DispatcherOperationStatus.Aborted)
                {
                    abortRecovery.TrySetCanceled();
                }
            }
        }));

        var completed = await Task.WhenAny(operation.Task, abortRecovery.Task).ConfigureAwait(false);
        return await completed.ConfigureAwait(false);
    }

    private VisualTreeReadResult ReadOnDispatcher(
        VisualTreeReadRequest request, CancellationToken cancellationToken, DateTimeOffset stopBy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (DateTimeOffset.UtcNow >= stopBy)
        {
            return Failed(request, BridgeErrorCodes.Timeout);
        }

        return this.reader.Read(request, cancellationToken, stopBy);
    }

    private VisualTreeReadResult Interrupted(VisualTreeReadRequest request, CancellationToken caller)
    {
        if (Volatile.Read(ref this.disposed))
        {
            return Failed(request, BridgeErrorCodes.TargetNotAttached);
        }

        if (this.IsTargetDispatcherClosed)
        {
            return Failed(request, BridgeErrorCodes.TargetExited);
        }

        return Failed(request, caller.IsCancellationRequested ? BridgeErrorCodes.Cancelled : BridgeErrorCodes.Timeout);
    }

    private static VisualTreeReadResult Failed(VisualTreeReadRequest request, string code)
        => VisualTreeReadResult.Failure(request.RequestId, request.AttachmentId, code);
}
