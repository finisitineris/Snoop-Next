namespace Snoop.Bridge.Probe.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using NUnit.Framework;
using Snoop.Bridge.Contracts;

[TestFixture]
public sealed class ElementActionProbeTests
{
    [Test]
    public async Task OnlyThePreparedButtonRequestDispatchesOnceOnItsDispatcher()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var (window, root, button, other) = target.Invoke(() =>
        {
            var first = new Button { Name = "FirstButton", Content = "First" };
            var second = new Button { Name = "SecondButton", Content = "Second" };
            var panel = new StackPanel();
            panel.Children.Add(new Border { Height = 350 });
            panel.Children.Add(first);
            panel.Children.Add(second);
            var scroll = new ScrollViewer { Content = panel };
            var wpfWindow = new Window { Content = scroll, Width = 240, Height = 160, ShowActivated = false, ShowInTaskbar = false };
            wpfWindow.Show();
            wpfWindow.UpdateLayout();
            return (wpfWindow, scroll, first, second);
        });

        try
        {
            using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
            var tree = await Finish(probe.ReadAsync(IpcRequestCodec.Encode(
                new VisualTreeReadRequest("tree-1", attachment, DateTimeOffset.UtcNow.AddSeconds(5), depth: 6, pageSize: 250))));
            var nodes = tree.Page!.Items;
            var handle = nodes.Single(node => node.Name == "FirstButton").Handle;
            var otherHandle = nodes.Single(node => node.Name == "SecondButton").Handle;
            var viewRequests = 0;
            var clicks = 0;
            RequestBringIntoViewEventHandler record = (_, _) =>
            {
                Assert.That(target.Dispatcher.CheckAccess(), Is.True);
                viewRequests++;
            };
            target.Invoke(() =>
            {
                button.RequestBringIntoView += record;
                other.RequestBringIntoView += record;
                button.Click += (_, _) => clicks++;
            });

            Assert.That((await Act(handle, false)).ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));
            var prepared = await Act(handle, true);
            Assert.That(prepared.ErrorCode, Is.Null);
            Assert.That(prepared.Dispatched, Is.False);
            Assert.That(target.Invoke(() => viewRequests), Is.Zero);
            Assert.That((await Act(handle, false, "action-2")).ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));
            Assert.That((await Act(otherHandle, false)).ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));
            Assert.That(target.Invoke(() => viewRequests), Is.Zero);

            var applied = await Act(handle, false);
            Assert.That(applied.ErrorCode, Is.Null);
            Assert.That(applied.ElementHandle, Is.EqualTo(handle));
            Assert.That(applied.Dispatched, Is.True);
            Assert.That((await Act(handle, false)).ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));
            Assert.That(target.Invoke(() => viewRequests), Is.EqualTo(1));

            Assert.That((await Act(handle, true, "action-3")).ErrorCode, Is.Null);
            target.Invoke(() => button.IsEnabled = false);
            Assert.That((await Act(handle, false, "action-3")).ErrorCode, Is.EqualTo(BridgeErrorCodes.NotSupported));
            target.Invoke(() => button.IsEnabled = true);
            Assert.That((await Act(handle, false, "action-3")).ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));

            using var isolatedProbe = target.Invoke(() => new VisualTreeProbe(attachment, button));
            var isolatedTree = await Finish(isolatedProbe.ReadAsync(IpcRequestCodec.Encode(
                new VisualTreeReadRequest("tree-2", attachment, DateTimeOffset.UtcNow.AddSeconds(5), depth: 0, pageSize: 1))));
            var isolatedHandle = isolatedTree.Page!.Items.Single().Handle;
            var outsideScope = await Finish(isolatedProbe.InvokeElementAsync(ElementActionRequestCodec.Encode(
                new ElementActionRequest("action-4", attachment, DateTimeOffset.UtcNow.AddSeconds(5), isolatedHandle, prepareOnly: true))));
            Assert.That(outsideScope.ErrorCode, Is.EqualTo(BridgeErrorCodes.NotSupported));
            Assert.That(target.Invoke(() => viewRequests), Is.EqualTo(1));
            Assert.That(target.Invoke(() => clicks), Is.Zero);

            Task<ElementActionResult> Act(string requestedHandle, bool prepareOnly, string requestId = "action-1")
                => Finish(probe.InvokeElementAsync(ElementActionRequestCodec.Encode(new ElementActionRequest(
                    requestId, attachment, DateTimeOffset.UtcNow.AddSeconds(5), requestedHandle, prepareOnly))));
        }
        finally
        {
            target.Invoke(window.Close);
        }
    }

    private static async Task<T> Finish<T>(Task<T> operation)
    {
        if (await Task.WhenAny(operation, Task.Delay(DispatcherThread.WaitLimit)) != operation)
        {
            throw new TimeoutException("The probe test did not complete.");
        }

        return await operation;
    }
}
