namespace Snoop.Bridge.Probe.Tests;

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NUnit.Framework;
using Snoop.Bridge.Contracts;

[TestFixture]
public sealed class VisualTreeProbeTests
{
    [Test]
    public async Task ReadFromAnotherThreadTraversesTheOwnersVisualTreeInPreorder()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(CreateVisualTree);
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));

        var result = await Finish(probe.ReadAsync(Frame(attachment, depth: 2)));

        Assert.That(result.IsSuccess, Is.True, result.ErrorCode);
        Assert.That(result.RequestId, Is.EqualTo("read-1"));
        Assert.That(result.AttachmentId, Is.EqualTo(attachment));
        var page = result.Page!;
        var items = page.Items;
        Assert.That(items.Select(node => node.Name), Is.EqualTo(new[] { "Root", "First", "Leaf", "Second" }));
        Assert.That(items.Select(node => node.Type),
            Is.EqualTo(new[] { typeof(Grid).FullName, typeof(StackPanel).FullName, typeof(Border).FullName, typeof(Border).FullName }));
        Assert.That(items.Select(node => node.ChildCount), Is.EqualTo(new[] { 2, 1, 0, 0 }));
        Assert.That(items.Select(node => node.ParentHandle), Is.EqualTo(new[] { null, items[0].Handle, items[1].Handle, items[0].Handle }));
        Assert.That(page.CapturedUtc.Offset, Is.EqualTo(TimeSpan.Zero));
        Assert.That(page.NextCursor, Is.Null);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task DepthZeroDoesNotExpandChildrenAndHandlesCanScopeTheNextRead()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(CreateVisualTree);
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));

        var shallow = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 0))));
        var onlyNode = shallow.Items.Single();
        Assert.That(onlyNode.Name, Is.EqualTo("Root"));
        Assert.That(onlyNode.ParentHandle, Is.Null);
        Assert.That(onlyNode.ChildCount, Is.EqualTo(2));
        Assert.That(onlyNode.HasMoreChildren, Is.True);
        Assert.That(shallow.NextCursor, Is.Null);

        var initial = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 1))));
        Assert.That(initial.Items.Select(node => node.Name), Is.EqualTo(new[] { "Root", "First", "Second" }));
        Assert.That(initial.Items[0].Handle, Is.EqualTo(onlyNode.Handle));
        var firstHandle = initial.Items[1].Handle;
        var scoped = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 1, root: firstHandle))));
        Assert.That(scoped.Items.Select(node => node.Name), Is.EqualTo(new[] { "First", "Leaf" }));
        Assert.That(scoped.Items[0].Handle, Is.EqualTo(firstHandle));
        Assert.That(scoped.Items[0].ParentHandle, Is.Null);
        Assert.That(scoped.Items[1].ParentHandle, Is.EqualTo(firstHandle));
        GC.KeepAlive(root);
    }

    [Test]
    public async Task CursorResumesPreorderAndIsConsumedOnlyForItsOwnSuccessfulContinuation()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(CreateVisualTree);
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));

        var first = Page(await Finish(probe.ReadAsync(Frame(attachment, pageSize: 2))));
        Assert.That(first.Items.Select(node => node.Name), Is.EqualTo(new[] { "Root", "First" }));
        Assert.That(first.Partial, Is.True);
        Assert.That(first.NextCursor, Is.Not.Null.And.Not.Empty);
        var branch = first.Items[1].Handle;
        var changedDepth = await Finish(probe.ReadAsync(Frame(attachment, depth: 1, cursor: first.NextCursor)));
        AssertFailure(changedDepth, BridgeErrorCodes.StaleHandle);
        var changedRoot = await Finish(probe.ReadAsync(Frame(attachment, root: branch, cursor: first.NextCursor)));
        AssertFailure(changedRoot, BridgeErrorCodes.StaleHandle);

        var second = Page(await Finish(probe.ReadAsync(Frame(attachment, pageSize: 1, cursor: first.NextCursor))));
        Assert.That(second.Items.Single().Name, Is.EqualTo("Leaf"));
        Assert.That(second.Items.Single().ParentHandle, Is.EqualTo(branch));
        Assert.That(second.NextCursor, Is.Not.Null.And.Not.Empty);
        AssertFailure(await Finish(probe.ReadAsync(Frame(attachment, cursor: first.NextCursor))), BridgeErrorCodes.StaleHandle);

        var third = Page(await Finish(probe.ReadAsync(Frame(attachment, cursor: second.NextCursor))));
        Assert.That(third.Items.Single().Name, Is.EqualTo("Second"));
        Assert.That(third.Items.Single().ParentHandle, Is.EqualTo(first.Items[0].Handle));
        Assert.That(third.NextCursor, Is.Null);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task WideFixtureNeverReturnsMoreThanTheContractAllowsInOnePage()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(() =>
        {
            var wide = new Grid();
            for (var index = 0; index < IpcRequestCodec.MaxTreePageSize + 1; index++)
            {
                wide.Children.Add(new Border());
            }

            return wide;
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));

        var first = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 1))));
        Assert.That(first.Items.Count, Is.EqualTo(IpcRequestCodec.MaxTreePageSize));
        Assert.That(first.Items[0].ChildCount, Is.EqualTo(IpcRequestCodec.MaxTreePageSize + 1));
        Assert.That(first.NextCursor, Is.Not.Null.And.Not.Empty);
        var rest = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 1, cursor: first.NextCursor))));
        Assert.That(rest.Items.Count, Is.EqualTo(2));
        Assert.That(rest.Items.Select(node => node.Handle).Intersect(first.Items.Select(node => node.Handle)), Is.Empty);
        Assert.That(rest.NextCursor, Is.Null);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task HandlesCannotCrossAttachmentsOrReopenDetachedBranches()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var otherAttachment = Guid.NewGuid();
        var root = target.Invoke(CreateVisualTree);
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        using var otherProbe = target.Invoke(() => new VisualTreeProbe(otherAttachment, root));

        var page = Page(await Finish(probe.ReadAsync(Frame(attachment, pageSize: 2))));
        var branch = page.Items[1].Handle;
        var wrongAttachment = await Finish(otherProbe.ReadAsync(Frame(attachment, root: branch)));
        AssertFailure(wrongAttachment, BridgeErrorCodes.StaleHandle);
        Assert.That(wrongAttachment.AttachmentId, Is.EqualTo(Guid.Empty));
        Assert.That(wrongAttachment.RequestId, Is.Null);
        AssertFailure(await Finish(otherProbe.ReadAsync(Frame(otherAttachment, root: branch))), BridgeErrorCodes.StaleHandle);
        AssertFailure(await Finish(otherProbe.ReadAsync(Frame(otherAttachment, cursor: page.NextCursor))), BridgeErrorCodes.StaleHandle);

        var detached = target.Invoke(() => root.Children[0]);
        target.Invoke(() => root.Children.RemoveAt(0));
        AssertFailure(await Finish(probe.ReadAsync(Frame(attachment, root: branch))), BridgeErrorCodes.StaleHandle);
        AssertFailure(await Finish(probe.ReadAsync(Frame(attachment, cursor: page.NextCursor))), BridgeErrorCodes.StaleHandle);
        GC.KeepAlive(detached);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task ReportedChildMustActuallyBelongToTheVisualSubtree()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(() => new DetachedChildVisual());
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));

        AssertFailure(await Finish(probe.ReadAsync(Frame(attachment, depth: 1))), BridgeErrorCodes.StaleHandle);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task QueuedReadCanBeCancelledAndConcurrentReadsAreRateLimited()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(CreateVisualTree);
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        using var cancellation = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocker = BlockDispatcher(target, entered, release);
        try
        {
            Assert.That(entered.Wait(DispatcherThread.WaitLimit), Is.True, "The target dispatcher did not enter its blocker.");
            var pending = probe.ReadAsync(Frame(attachment), cancellation.Token);
            Assert.That(pending.IsCompleted, Is.False);
            AssertFailure(await Finish(probe.ReadAsync(Frame(attachment))), BridgeErrorCodes.RateLimited);

            cancellation.Cancel();
            AssertFailure(await Finish(pending), BridgeErrorCodes.Cancelled);
            Assert.That(blocker.IsCompleted, Is.False, "Cancellation must finish without unblocking the owner dispatcher.");
        }
        finally
        {
            release.Set();
            await blocker;
        }

        Assert.That((await ReadAfterSlotReleased(probe, Frame(attachment))).IsSuccess, Is.True);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task QueuedReadReportsCancellationWhileAnAbortHookIsStillRunning()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(CreateVisualTree);
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        using var cancellation = new CancellationTokenSource();
        using var dispatcherEntered = new ManualResetEventSlim();
        using var releaseDispatcher = new ManualResetEventSlim();
        using var abortEntered = new ManualResetEventSlim();
        using var releaseAbort = new ManualResetEventSlim();
        var blocker = BlockDispatcher(target, dispatcherEntered, releaseDispatcher);
        var hooks = target.Dispatcher.Hooks;
        DispatcherHookEventHandler holdAbort = (_, args) =>
        {
            if (args.Operation.Priority == DispatcherPriority.Background)
            {
                abortEntered.Set();
                if (!releaseAbort.Wait(DispatcherThread.WaitLimit + TimeSpan.FromSeconds(2)))
                {
                    throw new TimeoutException("The test did not release its dispatcher abort hook.");
                }
            }
        };

        Task? cancelTask = null;
        hooks.OperationAborted += holdAbort;
        try
        {
            Assert.That(dispatcherEntered.Wait(DispatcherThread.WaitLimit), Is.True, "The target dispatcher did not enter its blocker.");
            var pending = probe.ReadAsync(Frame(attachment), cancellation.Token);
            Assert.That(pending.IsCompleted, Is.False);
            cancelTask = Task.Run(cancellation.Cancel);
            Assert.That(abortEntered.Wait(DispatcherThread.WaitLimit), Is.True, "The queued read did not enter the dispatcher abort hook.");

            AssertFailure(await Finish(pending), BridgeErrorCodes.Cancelled);
        }
        finally
        {
            releaseAbort.Set();
            releaseDispatcher.Set();
            hooks.OperationAborted -= holdAbort;
            if (cancelTask is not null)
            {
                await cancelTask;
            }

            await blocker;
        }

        Assert.That((await ReadAfterSlotReleased(probe, Frame(attachment))).IsSuccess, Is.True);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task RunningReadReportsCancellationWhileKeepingTheSlotUntilTheOwnerUnwinds()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(() => new BlockingVisual(entered, release));
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        using var cancellation = new CancellationTokenSource();
        var running = probe.ReadAsync(Frame(attachment), cancellation.Token);
        try
        {
            Assert.That(entered.Wait(DispatcherThread.WaitLimit), Is.True, "The read did not enter WPF visual traversal.");
            Assert.That(running.IsCompleted, Is.False);

            cancellation.Cancel();
            AssertFailure(await Finish(running), BridgeErrorCodes.Cancelled);
            AssertFailure(await Finish(probe.ReadAsync(Frame(attachment))), BridgeErrorCodes.RateLimited);
        }
        finally
        {
            release.Set();
            target.Invoke(() => { });
        }

        Assert.That((await ReadAfterSlotReleased(probe, Frame(attachment))).IsSuccess, Is.True);
        GC.KeepAlive(root);
    }

    [TestCase(1)]
    [TestCase(20)]
    public async Task QueuedReadExpiresAtTheEarlierDeadlineOrProbeLimit(int callerDeadlineSeconds)
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(CreateVisualTree);
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocker = BlockDispatcher(target, entered, release);
        try
        {
            Assert.That(entered.Wait(DispatcherThread.WaitLimit), Is.True, "The target dispatcher did not enter its blocker.");
            var pending = probe.ReadAsync(Frame(attachment, deadline: DateTimeOffset.UtcNow.AddSeconds(callerDeadlineSeconds)));
            Assert.That(pending.IsCompleted, Is.False);
            AssertFailure(await Finish(pending), BridgeErrorCodes.Timeout);
            Assert.That(blocker.IsCompleted, Is.False, "An expired request must finish without unblocking the owner dispatcher.");
        }
        finally
        {
            release.Set();
            await blocker;
        }

        Assert.That((await ReadAfterSlotReleased(probe, Frame(attachment))).IsSuccess, Is.True);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task ClosedProbeAndStoppedDispatcherReturnDifferentLifecycleErrors()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(CreateVisualTree);
        using var disposedProbe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        using var activeProbe = target.Invoke(() => new VisualTreeProbe(attachment, root));

        disposedProbe.Dispose();
        AssertFailure(await Finish(disposedProbe.ReadAsync(Frame(attachment))), BridgeErrorCodes.TargetNotAttached);
        target.Stop();
        AssertFailure(await Finish(activeProbe.ReadAsync(Frame(attachment))), BridgeErrorCodes.TargetExited);
        GC.KeepAlive(root);
    }

    private static Grid CreateVisualTree()
    {
        var first = new StackPanel { Name = "First" };
        first.Children.Add(new Border { Name = "Leaf" });
        var root = new Grid { Name = "Root" };
        root.Children.Add(first);
        root.Children.Add(new Border { Name = "Second" });
        return root;
    }

    private static byte[] Frame(Guid attachment, int depth = 2, int pageSize = 250, string? root = null, string? cursor = null,
        DateTimeOffset? deadline = null)
        => IpcRequestCodec.Encode(new VisualTreeReadRequest("read-1", attachment, deadline ?? DateTimeOffset.UtcNow.AddSeconds(20),
            depth, pageSize, root, cursor));

    private static VisualTreePage Page(VisualTreeReadResult result)
    {
        Assert.That(result.IsSuccess, Is.True, result.ErrorCode);
        Assert.That(result.Page, Is.Not.Null);
        return result.Page!;
    }

    private static void AssertFailure(VisualTreeReadResult result, string error)
    {
        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.Page, Is.Null);
        Assert.That(result.ErrorCode, Is.EqualTo(error));
    }

    private static Task BlockDispatcher(DispatcherThread target, ManualResetEventSlim entered, ManualResetEventSlim release)
        => target.Dispatcher.InvokeAsync(() =>
        {
            entered.Set();
            if (!release.Wait(DispatcherThread.WaitLimit + TimeSpan.FromSeconds(2)))
            {
                throw new TimeoutException("The test did not release its dispatcher blocker.");
            }
        }, DispatcherPriority.Send).Task;

    private static async Task<T> Finish<T>(Task<T> operation)
    {
        Assert.That(await Task.WhenAny(operation, Task.Delay(DispatcherThread.WaitLimit)), Is.SameAs(operation),
            "The probe did not finish in the test time budget.");
        return await operation;
    }

    private static async Task<VisualTreeReadResult> ReadAfterSlotReleased(VisualTreeProbe probe, byte[] frame)
    {
        var wait = Stopwatch.StartNew();
        do
        {
            var result = await Finish(probe.ReadAsync(frame));
            if (result.ErrorCode != BridgeErrorCodes.RateLimited)
            {
                return result;
            }

            await Task.Delay(20);
        }
        while (wait.Elapsed < DispatcherThread.WaitLimit);

        throw new AssertionException("The probe did not release the slot after the dispatcher operation ended.");
    }

    private sealed class DetachedChildVisual : FrameworkElement
    {
        private readonly Border detached = new();

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index)
            => index == 0 ? this.detached : throw new ArgumentOutOfRangeException(nameof(index));
    }

    private sealed class BlockingVisual : FrameworkElement
    {
        private readonly ManualResetEventSlim entered;
        private readonly ManualResetEventSlim release;

        public BlockingVisual(ManualResetEventSlim entered, ManualResetEventSlim release)
        {
            this.entered = entered;
            this.release = release;
        }

        protected override int VisualChildrenCount
        {
            get
            {
                this.entered.Set();
                if (!this.release.Wait(DispatcherThread.WaitLimit + TimeSpan.FromSeconds(2)))
                {
                    throw new TimeoutException("The test did not release its visual getter.");
                }

                return 0;
            }
        }
    }
}
