namespace Snoop.Bridge.Probe;

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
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

    public Task<VisualTreeReadResult> ReadAsync(byte[]? frame, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref this.disposed))
        {
            return Task.FromResult(VisualTreeReadResult.Failure(null, Guid.Empty, BridgeErrorCodes.TargetNotAttached));
        }

        var now = DateTimeOffset.UtcNow;
        if (!IpcRequestCodec.TryDecode(frame, this.attachmentId, now, out var request, out var decodeError) || request is null)
        {
            return Task.FromResult(VisualTreeReadResult.Failure(null, Guid.Empty, decodeError ?? BridgeErrorCodes.InvalidValue));
        }

        return this.RunReadAsync(now, request.DeadlineUtc,
            (token, stopBy) => this.reader.Read(request, token, stopBy),
            code => VisualTreeReadResult.Failure(request.RequestId, request.AttachmentId, code), cancellationToken);
    }

    public Task<ElementInspectResult> InspectAsync(byte[]? frame, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref this.disposed))
        {
            return Task.FromResult(ElementInspectResult.Failure(null, Guid.Empty, BridgeErrorCodes.TargetNotAttached));
        }

        var now = DateTimeOffset.UtcNow;
        if (!ElementInspectRequestCodec.TryDecode(frame, this.attachmentId, now, out var request, out var decodeError) || request is null)
        {
            return Task.FromResult(ElementInspectResult.Failure(null, Guid.Empty, decodeError ?? BridgeErrorCodes.InvalidValue));
        }

        return this.RunReadAsync(now, request.DeadlineUtc,
            (token, stopBy) => this.reader.Inspect(request, token, stopBy),
            code => ElementInspectResult.Failure(request.RequestId, request.AttachmentId, code), cancellationToken);
    }

    public Task<PropertiesReadResult> ReadPropertiesAsync(byte[]? frame, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref this.disposed))
        {
            return Task.FromResult(PropertiesReadResult.Failure(null, Guid.Empty, BridgeErrorCodes.TargetNotAttached));
        }

        var now = DateTimeOffset.UtcNow;
        if (!PropertiesReadRequestCodec.TryDecode(frame, this.attachmentId, now, out var request, out var decodeError) || request is null)
        {
            return Task.FromResult(PropertiesReadResult.Failure(null, Guid.Empty, decodeError ?? BridgeErrorCodes.InvalidValue));
        }

        return this.RunReadAsync(now, request.DeadlineUtc,
            (token, stopBy) => this.reader.ReadProperties(request, token, stopBy),
            code => PropertiesReadResult.Failure(request.RequestId, request.AttachmentId, code), cancellationToken);
    }

    public Task<ButtonContentResult> ChangeButtonContentAsync(
        byte[]? frame,
        Func<bool> canRecordEdit,
        Func<Button, string, string, CancellationToken, DateTimeOffset, bool> applyEdit,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref this.disposed))
        {
            return Task.FromResult(ButtonContentResult.Failure(null, Guid.Empty, BridgeErrorCodes.TargetNotAttached));
        }

        var now = DateTimeOffset.UtcNow;
        if (!ButtonContentRequestCodec.TryDecode(frame, this.attachmentId, now, out var request, out var decodeError) || request is null)
        {
            return Task.FromResult(ButtonContentResult.Failure(null, Guid.Empty, decodeError ?? BridgeErrorCodes.InvalidValue));
        }

        return this.RunReadAsync(now, request.DeadlineUtc,
            (token, stopBy) => this.reader.ChangeButtonContent(request, canRecordEdit, applyEdit, token, stopBy),
            code => ButtonContentResult.Failure(request.RequestId, request.AttachmentId, code), cancellationToken);
    }

    public Task<ElementActionResult> InvokeElementAsync(byte[]? frame, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref this.disposed))
        {
            return Task.FromResult(ElementActionResult.Failure(null, Guid.Empty, BridgeErrorCodes.TargetNotAttached));
        }

        var now = DateTimeOffset.UtcNow;
        if (!ElementActionRequestCodec.TryDecode(frame, this.attachmentId, now, out var request, out var decodeError)
            || request is null)
        {
            return Task.FromResult(ElementActionResult.Failure(null, Guid.Empty, decodeError ?? BridgeErrorCodes.InvalidValue));
        }

        return this.RunReadAsync(now, request.DeadlineUtc,
            (token, stopBy) => this.reader.InvokeElement(request, token, stopBy),
            code => ElementActionResult.Failure(request.RequestId, request.AttachmentId, code), cancellationToken);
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

    private async Task<TResult> RunReadAsync<TResult>(
        DateTimeOffset now,
        DateTimeOffset deadline,
        Func<CancellationToken, DateTimeOffset, TResult> readOnDispatcher,
        Func<string, TResult> failure,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource read;
        lock (this.gate)
        {
            if (this.disposed || this.IsTargetDispatcherClosed || cancellationToken.IsCancellationRequested)
            {
                return failure(this.InterruptionCode(cancellationToken));
            }

            if (this.cancelActiveRead is not null)
            {
                return failure(BridgeErrorCodes.RateLimited);
            }

            read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CancellationToken.None);
            this.cancelActiveRead = read.Cancel;
        }

        var latest = now + MaximumReadTime;
        var stopBy = deadline < latest ? deadline : latest;
        var remaining = stopBy - DateTimeOffset.UtcNow;
        var response = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = read.Token.Register(() => response.TrySetResult(failure(this.InterruptionCode(cancellationToken))));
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
        _ = Task.Run(() => this.CompleteReadAsync(readOnDispatcher, failure, read, cancellationToken, stopBy, response));
        return await response.Task.ConfigureAwait(false);
    }

    private async Task CompleteReadAsync<TResult>(
        Func<CancellationToken, DateTimeOffset, TResult> readOnDispatcher,
        Func<string, TResult> failure,
        CancellationTokenSource read,
        CancellationToken caller,
        DateTimeOffset stopBy,
        TaskCompletionSource<TResult> response)
    {
        var token = read.Token;
        TResult result;
        var cancelFailedPost = false;
        try
        {
            var operation = this.dispatcher.InvokeAsync(
                () =>
                {
                    token.ThrowIfCancellationRequested();
                    return DateTimeOffset.UtcNow >= stopBy
                        ? failure(BridgeErrorCodes.Timeout)
                        : readOnDispatcher(token, stopBy);
                },
                DispatcherPriority.Background);
            result = await AwaitOperationAsync(operation, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || this.IsTargetDispatcherClosed)
        {
            result = failure(this.InterruptionCode(caller));
        }
        catch (Exception)
        {
            // Target-controlled WPF code can throw during traversal. Keep its details inside the target.
            result = failure(BridgeErrorCodes.InspectorError);
            cancelFailedPost = true;
        }

        lock (this.gate)
        {
            response.TrySetResult(this.disposed ? failure(this.InterruptionCode(caller)) : result);
            if (cancelFailedPost)
            {
                // A throwing dispatcher hook can leave an enqueued callback behind.
                read.Cancel();
            }

            this.cancelActiveRead = null;
        }

        read.Dispose();
    }

    private static async Task<TResult> AwaitOperationAsync<TResult>(DispatcherOperation<TResult> operation, CancellationToken token)
    {
        var abortRecovery = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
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

    private string InterruptionCode(CancellationToken caller)
    {
        if (Volatile.Read(ref this.disposed))
        {
            return BridgeErrorCodes.TargetNotAttached;
        }

        if (this.IsTargetDispatcherClosed)
        {
            return BridgeErrorCodes.TargetExited;
        }

        return caller.IsCancellationRequested ? BridgeErrorCodes.Cancelled : BridgeErrorCodes.Timeout;
    }
}
