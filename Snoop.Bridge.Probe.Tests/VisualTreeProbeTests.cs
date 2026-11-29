namespace Snoop.Bridge.Probe.Tests;

using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using NUnit.Framework;
using Snoop.Bridge.Contracts;

[TestFixture]
public sealed class VisualTreeProbeTests
{
    [Test]
    public async Task ButtonContentPreflightDoesNotWriteAndApplyRecordsAReversibleEditOnTheOwner()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var (root, button) = target.Invoke(() =>
        {
            var container = new Grid();
            var element = new Button { Name = "SaveButton", Content = "Save" };
            container.Children.Add(element);
            return (container, element);
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        var handle = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 1)))).Items.Single(node => node.Name == "SaveButton").Handle;
        Action? undo = null;
        var frame = ContentFrame(attachment, handle, "Done", "Save");
        var unprepared = await Finish(probe.ChangeButtonContentAsync(frame, () => true, Apply));
        Assert.That(unprepared.ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));
        var preflight = await Finish(probe.ChangeButtonContentAsync(ContentFrame(attachment, handle, "Done"), () => true, Apply));
        var prepared = preflight.Change;
        Assert.That(preflight.ErrorCode, Is.Null);
        Assert.That(prepared?.Before, Is.EqualTo("Save"));
        Assert.That(prepared?.After, Is.EqualTo("Save"));
        Assert.That(prepared?.CanUndo, Is.False);
        Assert.That(undo, Is.Null);
        Assert.That(target.Invoke(() => button.Content), Is.EqualTo("Save"));

        var foreignId = await Finish(probe.ChangeButtonContentAsync(
            ContentFrame(attachment, handle, "Done", "Save", requestId: "edit-2"), () => true, Apply));
        Assert.That(foreignId.ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));
        var otherContent = await Finish(probe.ChangeButtonContentAsync(
            ContentFrame(attachment, handle, "Other", "Save"), () => true, Apply));
        Assert.That(otherContent.ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));

        var applied = await Finish(probe.ChangeButtonContentAsync(frame, () => true, Apply));
        Assert.That(applied.ErrorCode, Is.Null);
        Assert.That(applied.Change?.After, Is.EqualTo("Done"));
        Assert.That(applied.Change?.CanUndo, Is.True);
        Assert.That(target.Invoke(() => button.Content), Is.EqualTo("Done"));
        Assert.That(undo, Is.Not.Null);
        target.Invoke(undo!);
        Assert.That(target.Invoke(() => button.Content), Is.EqualTo("Save"));
        var replay = await Finish(probe.ChangeButtonContentAsync(frame, () => true, Apply));
        Assert.That(replay.ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));
        Assert.That(target.Invoke(() => button.Content), Is.EqualTo("Save"));

        bool Apply(Button element, string before, string after, CancellationToken token, DateTimeOffset deadline)
        {
            Assert.That(element, Is.SameAs(button));
            Assert.That(element.Dispatcher.CheckAccess(), Is.True);
            Assert.That(token.IsCancellationRequested, Is.False);
            Assert.That(deadline, Is.GreaterThan(DateTimeOffset.UtcNow));
            element.SetValue(ContentControl.ContentProperty, after);
            undo = () => element.SetValue(ContentControl.ContentProperty, before);
            return true;
        }
    }

    [Test]
    public async Task ButtonContentApplyRefusesDivergenceBindingAndAnUnavailableHistory()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var button = target.Invoke(() => new Button { Content = "Save" });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, button));
        var handle = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 0)))).Items.Single().Handle;
        var applyCount = 0;
        var frame = ContentFrame(attachment, handle, "Done", "Save");
        var preparation = ContentFrame(attachment, handle, "Done");
        Assert.That((await Finish(probe.ChangeButtonContentAsync(preparation, () => true, Apply))).ErrorCode, Is.Null);
        var unavailable = await Finish(probe.ChangeButtonContentAsync(frame, () => false, Apply));
        Assert.That(unavailable.ErrorCode, Is.EqualTo(BridgeErrorCodes.ReadOnlyProperty));

        Assert.That((await Finish(probe.ChangeButtonContentAsync(preparation, () => true, Apply))).ErrorCode, Is.Null);
        target.Invoke(() => button.Content = "App changed this");
        var diverged = await Finish(probe.ChangeButtonContentAsync(frame, () => true, Apply));
        Assert.That(diverged.ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));
        Assert.That(target.Invoke(() => button.Content), Is.EqualTo("App changed this"));

        target.Invoke(() => button.Content = "Save");
        Assert.That((await Finish(probe.ChangeButtonContentAsync(preparation, () => true, Apply))).ErrorCode, Is.Null);
        target.Invoke(() => BindingOperations.SetBinding(button, ContentControl.ContentProperty, new Binding { Source = "Save" }));
        var bound = await Finish(probe.ChangeButtonContentAsync(frame, () => true, Apply));
        Assert.That(bound.ErrorCode, Is.EqualTo(BridgeErrorCodes.ReadOnlyProperty));
        Assert.That(target.Invoke(() => BindingOperations.IsDataBound(button, ContentControl.ContentProperty)), Is.True);
        Assert.That(target.Invoke(() => button.Content), Is.EqualTo("Save"));
        Assert.That(applyCount, Is.Zero);

        bool Apply(Button element, string before, string after, CancellationToken token, DateTimeOffset deadline)
        {
            applyCount++;
            return true;
        }
    }

    [Test]
    public async Task ButtonContentApplyRefusesAHandleThatHasLeftTheApprovedTree()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var (root, button) = target.Invoke(() =>
        {
            var container = new Grid();
            var element = new Button { Name = "SaveButton", Content = "Save" };
            container.Children.Add(element);
            return (container, element);
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        var handle = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 1)))).Items.Single(node => node.Name == "SaveButton").Handle;
        var prepared = await Finish(probe.ChangeButtonContentAsync(ContentFrame(attachment, handle, "Done"), () => true, Apply));
        Assert.That(prepared.ErrorCode, Is.Null);
        target.Invoke(() => root.Children.Remove(button));

        var result = await Finish(probe.ChangeButtonContentAsync(ContentFrame(attachment, handle, "Done", "Save"), () => true, Apply));
        Assert.That(result.ErrorCode, Is.EqualTo(BridgeErrorCodes.StaleHandle));
        Assert.That(target.Invoke(() => button.Content), Is.EqualTo("Save"));

        static bool Apply(Button element, string before, string after, CancellationToken token, DateTimeOffset deadline)
            => throw new InvalidOperationException("A stale handle reached the edit callback.");
    }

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
    public async Task InspectReturnsOnlyTheApprovedPathAndRootRelativeLayout()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var fixture = target.Invoke(() =>
        {
            var outside = new Canvas { Name = "Outside" };
            var root = new Canvas { Name = "Approved", Width = 150, Height = 100 };
            var leaf = new Border { Name = "Leaf", Width = 13, Height = 17 };
            Canvas.SetLeft(root, 200);
            Canvas.SetTop(root, 40);
            Canvas.SetLeft(leaf, 7);
            Canvas.SetTop(leaf, 11);
            outside.Children.Add(root);
            root.Children.Add(leaf);
            outside.Measure(new Size(500, 500));
            outside.Arrange(new Rect(0, 0, 500, 500));
            return (Outside: outside, Root: root, Leaf: leaf);
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, fixture.Root));
        var page = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 1))));
        var handle = page.Items.Single(node => node.Name == "Leaf").Handle;

        var result = await Finish(probe.InspectAsync(InspectFrame(attachment, handle)));

        Assert.That(result.IsSuccess, Is.True, result.ErrorCode);
        Assert.That(result.RequestId, Is.EqualTo("inspect-1"));
        Assert.That(result.AttachmentId, Is.EqualTo(attachment));
        var summary = result.Summary!;
        Assert.That(summary.ElementHandle, Is.EqualTo(handle));
        Assert.That(summary.Type, Is.EqualTo(typeof(Border).FullName));
        Assert.That(summary.Name, Is.EqualTo("Leaf"));
        Assert.That(summary.Path.Select(segment => segment.Name), Is.EqualTo(new[] { "Approved", "Leaf" }));
        Assert.That(summary.Path.Select(segment => segment.Type), Is.EqualTo(new[] { typeof(Canvas).FullName, typeof(Border).FullName }));
        Assert.That(summary.PathPartial, Is.False);
        Assert.That(summary.Capabilities, Is.EqualTo(new[] { "visual_tree" }));
        Assert.That(summary.Bounds, Is.Not.Null);
        var bounds = summary.Bounds!;
        Assert.That(new[] { bounds.X, bounds.Y, bounds.Width, bounds.Height }, Is.EqualTo(new[] { 7d, 11d, 13d, 17d }));

        target.Invoke(() =>
        {
            fixture.Root.Children.Remove(fixture.Leaf);
            fixture.Outside.Children.Add(fixture.Leaf);
        });
        var detached = await Finish(probe.InspectAsync(InspectFrame(attachment, handle)));
        Assert.That(detached.ErrorCode, Is.EqualTo(BridgeErrorCodes.StaleHandle));
        Assert.That(detached.RequestId, Is.EqualTo("inspect-1"));
        Assert.That(detached.AttachmentId, Is.EqualTo(attachment));
        Assert.That(detached.Summary, Is.Null);
        Assert.That((await Finish(probe.InspectAsync(InspectFrame(attachment, "unknown")))).ErrorCode,
            Is.EqualTo(BridgeErrorCodes.StaleHandle));

        var otherAttachment = Guid.NewGuid();
        using var otherProbe = target.Invoke(() => new VisualTreeProbe(otherAttachment, fixture.Outside));
        Assert.That((await Finish(otherProbe.InspectAsync(InspectFrame(otherAttachment, handle)))).ErrorCode,
            Is.EqualTo(BridgeErrorCodes.StaleHandle));
        GC.KeepAlive(fixture);
    }

    [Test]
    public async Task DeepInspectionReturnsTheNearestBoundedPathInRootToLeafOrder()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(() =>
        {
            var outer = new Border { Name = "Root" };
            var current = outer;
            for (var level = 1; level <= 66; level++)
            {
                var next = new Border { Name = "Layer" + level };
                current.Child = next;
                current = next;
            }

            return outer;
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));

        string? handle = null;
        for (var depth = 0; depth < 66; depth += 6)
        {
            var page = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 6, root: handle))));
            handle = page.Items.Last().Handle;
        }

        var result = await Finish(probe.InspectAsync(InspectFrame(attachment, handle!)));
        Assert.That(result.IsSuccess, Is.True, result.ErrorCode);
        Assert.That(result.Summary!.Name, Is.EqualTo("Layer66"));
        Assert.That(result.Summary.PathPartial, Is.True);
        Assert.That(result.Summary.Path.Select(segment => segment.Name), Is.EqualTo(Enumerable.Range(3, 64).Select(level => "Layer" + level)));
        GC.KeepAlive(root);
    }

    [Test]
    public async Task ElementReadsAcceptEveryHandleIssuedAtTheSubtreeDepthLimit()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(() =>
        {
            var outer = new ContainerVisual();
            var current = outer;
            for (var level = 1; level <= 262; level++)
            {
                var next = new ContainerVisual();
                current.Children.Add(next);
                current = next;
            }

            return outer;
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));

        string? scopeHandle = null;
        for (var level = 0; level < 256;)
        {
            var depth = Math.Min(6, 256 - level);
            var step = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: depth, root: scopeHandle))));
            Assert.That(step.Items.Count, Is.EqualTo(depth + 1));
            scopeHandle = step.Items.Last().Handle;
            level += depth;
        }

        var edge = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 6, root: scopeHandle))));
        Assert.That(edge.Items.Count, Is.EqualTo(7));
        for (var index = 0; index < edge.Items.Count; index++)
        {
            var handle = edge.Items[index].Handle;
            var inspected = await Finish(probe.InspectAsync(InspectFrame(attachment, handle)));
            Assert.That(inspected.IsSuccess, Is.True, $"Depth {256 + index}: {inspected.ErrorCode}");
            Assert.That(inspected.Summary!.ElementHandle, Is.EqualTo(handle));
            Assert.That(inspected.Summary.Path, Has.Count.EqualTo(64));
            Assert.That(inspected.Summary.PathPartial, Is.True);
            Assert.That(inspected.Summary.Capabilities, Is.EqualTo(index == 0 ? new[] { "visual_tree" } : Array.Empty<string>()));
        }

        AssertFailure(await Finish(probe.ReadAsync(Frame(attachment, depth: 0, root: edge.Items[1].Handle))),
            BridgeErrorCodes.StaleHandle);
        var properties = PropertiesPage(await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, edge.Items.Last().Handle))));
        Assert.That(properties.ElementHandle, Is.EqualTo(edge.Items.Last().Handle));
        Assert.That(properties.Items, Is.Empty, "ContainerVisual has none of the supported WPF element properties.");
        Assert.That(properties.Partial, Is.False);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task PropertyReadUsesOrdinalFilteringAndReturnsOnlyTheBoundedAllowlist()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(() => new Border { Height = 21 });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        var handle = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 0)))).Items.Single().Handle;

        var result = await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, handle, "hEiGhT", pageSize: 2)));

        Assert.That(result.RequestId, Is.EqualTo("properties-1"));
        Assert.That(result.AttachmentId, Is.EqualTo(attachment));
        var page = PropertiesPage(result);
        Assert.That(page.ElementHandle, Is.EqualTo(handle));
        Assert.That(page.Partial, Is.True);
        Assert.That(page.Items.Select(item => item.Name), Is.EqualTo(new[] { "ActualHeight", "Height" }));
        Assert.That(page.Items[0].Value, Is.EqualTo(0d));
        Assert.That(page.Items[0].IsWritable, Is.False);
        Assert.That(page.Items[1].Value, Is.EqualTo(21d));
        Assert.That(page.Items[1].ValueSource, Is.EqualTo("Local"));
        Assert.That(page.Items[1].IsWritable, Is.True);

        var complete = PropertiesPage(await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, handle, "HEIGHT"))));
        Assert.That(complete.Partial, Is.False);
        Assert.That(complete.Items.Select(item => item.Name), Is.EqualTo(new[] { "ActualHeight", "Height", "MaxHeight", "MinHeight" }));
        Assert.That(complete.Items[2].Value, Is.Null, "WPF's infinite default is represented as null.");
        Assert.That(complete.Items[2].ValueSource, Is.EqualTo("Default"));

        var all = PropertiesPage(await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, handle, pageSize: 32))));
        Assert.That(all.Items.Select(item => item.Name), Is.EqualTo(new[]
        {
            "ActualHeight", "ActualWidth", "ClipToBounds", "FlowDirection", "Height", "HorizontalAlignment",
            "IsEnabled", "IsHitTestVisible", "IsVisible", "MaxHeight", "MaxWidth", "MinHeight", "MinWidth",
            "Opacity", "SnapsToDevicePixels", "UseLayoutRounding", "VerticalAlignment", "Visibility", "Width",
        }));
        Assert.That(all.Partial, Is.False);
        Assert.That(all.Items.Single(item => item.Name == "HorizontalAlignment").Value, Is.EqualTo("Stretch"));
        Assert.That(all.Items.Single(item => item.Name == "ClipToBounds").Value, Is.EqualTo(false));
        GC.KeepAlive(root);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PropertyReadReportsBindingMetadataWithoutReadingTheSourceAgain(bool useStyle)
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var source = new PropertyBindingSource();
        var root = target.Invoke(() =>
        {
            var border = new BindingTestBorder();
            var binding = new Binding(nameof(PropertyBindingSource.PrivateWidth)) { Source = source, Mode = BindingMode.OneWay };
            if (useStyle)
            {
                var style = new Style(typeof(Border));
                style.Setters.Add(new Setter(FrameworkElement.WidthProperty, binding));
                border.Style = style;
            }
            else
            {
                BindingOperations.SetBinding(border, FrameworkElement.WidthProperty, binding);
            }

            Assert.That(border.GetValue(FrameworkElement.WidthProperty), Is.EqualTo(31d));
            return border;
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        var handle = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 0)))).Items.Single().Handle;
        var reads = target.Invoke(() => source.ReadCount);

        var result = await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, handle, "Width")));

        var width = PropertiesPage(result).Items.Single(item => item.Name == "Width");
        Assert.That(width.Value, Is.EqualTo(31d));
        Assert.That(width.IsDataBound, Is.True);
        Assert.That(width.ValueSource, Is.EqualTo(useStyle ? "Style" : "Local"));
        Assert.That(target.Invoke(() => source.ReadCount), Is.EqualTo(reads));
        var wire = Encoding.UTF8.GetString(PropertiesReadResponseCodec.Encode(result));
        Assert.That(wire, Does.Not.Contain(nameof(PropertyBindingSource.PrivateWidth)));
        Assert.That(wire, Does.Not.Contain(nameof(PropertyBindingSource)));

        var excluded = PropertiesPage(await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, handle, "Password"))));
        Assert.That(excluded.Items, Is.Empty);
        Assert.That(excluded.Partial, Is.False);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task PropertyReadPreservesMetadataAndWithholdsDynamicResourcesAndAnimations()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(() =>
        {
            var border = new Border();
            border.Resources["PrivateSize"] = 42d;
            border.SetResourceReference(FrameworkElement.WidthProperty, "PrivateSize");
            var animation = new DoubleAnimation(0.4, 0.4, TimeSpan.FromMinutes(1));
            var clock = (AnimationClock)animation.CreateClock(hasControllableRoot: true);
            border.ApplyAnimationClock(UIElement.OpacityProperty, clock);
            clock.Controller!.SeekAlignedToLastTick(TimeSpan.FromSeconds(1), TimeSeekOrigin.BeginTime);
            Assert.That(border.Width, Is.EqualTo(42d));
            Assert.That(DependencyPropertyHelper.GetValueSource(border, UIElement.OpacityProperty).IsAnimated, Is.True);
            return border;
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        var handle = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 0)))).Items.Single().Handle;

        var result = await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, handle, "Width")));

        var width = PropertiesPage(result).Items.Single(item => item.Name == "Width");
        Assert.That(width.Value, Is.Null);
        Assert.That(width.IsDataBound, Is.False);
        Assert.That(width.ValueSource, Is.EqualTo("Local"));
        Assert.That(Encoding.UTF8.GetString(PropertiesReadResponseCodec.Encode(result)), Does.Not.Contain("PrivateSize"));
        var opacity = PropertiesPage(await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, handle, "Opacity"))))
            .Items.Single();
        Assert.That(opacity.Value, Is.Null);
        Assert.That(opacity.IsWritable, Is.True);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task PropertyReadRespectsTheBuiltInOwnersOfSharedThreeDimensionalProperties()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(() =>
        {
            var viewport = new Viewport3D();
            viewport.Children.Add(new ModelUIElement3D
            {
                IsEnabled = false,
                IsHitTestVisible = false,
                Visibility = Visibility.Hidden,
            });
            viewport.Children.Add(new ModelVisual3D());
            return viewport;
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        var tree = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 2))));
        var modelHandle = tree.Items.Single(node => node.Type == typeof(ModelUIElement3D).FullName).Handle;
        var nonUiHandle = tree.Items.Single(node => node.Type == typeof(ModelVisual3D).FullName).Handle;

        var model = PropertiesPage(await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, modelHandle))));
        Assert.That(model.Items.Select(item => item.Name),
            Is.EqualTo(new[] { "IsEnabled", "IsHitTestVisible", "IsVisible", "Visibility" }));
        Assert.That(model.Items.Select(item => item.Value), Is.EqualTo(new object[] { false, false, false, "Hidden" }));
        Assert.That(model.Items.Select(item => item.IsWritable), Is.EqualTo(new[] { true, true, false, true }));
        Assert.That(model.Partial, Is.False);

        var nonUi = PropertiesPage(await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, nonUiHandle))));
        Assert.That(nonUi.Items, Is.Empty);
        Assert.That(nonUi.Partial, Is.False);
        GC.KeepAlive(root);
    }

    [Test]
    public async Task PropertyReadRevalidatesAHandleAgainstTheApprovedVisualSubtree()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var fixture = target.Invoke(() =>
        {
            var outside = new Grid();
            var approved = new Grid();
            var leaf = new Border { Width = 18 };
            outside.Children.Add(approved);
            approved.Children.Add(leaf);
            return (Outside: outside, Approved: approved, Leaf: leaf);
        });
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, fixture.Approved));
        var handle = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 1)))).Items.Last().Handle;
        var otherAttachment = Guid.NewGuid();
        using var otherProbe = target.Invoke(() => new VisualTreeProbe(otherAttachment, fixture.Outside));

        Assert.That((await Finish(otherProbe.ReadPropertiesAsync(PropertiesFrame(otherAttachment, handle)))).ErrorCode,
            Is.EqualTo(BridgeErrorCodes.StaleHandle));

        target.Invoke(() =>
        {
            fixture.Approved.Children.Remove(fixture.Leaf);
            fixture.Outside.Children.Add(fixture.Leaf);
        });
        var moved = await Finish(probe.ReadPropertiesAsync(PropertiesFrame(attachment, handle)));
        Assert.That(moved.ErrorCode, Is.EqualTo(BridgeErrorCodes.StaleHandle));
        Assert.That(moved.RequestId, Is.EqualTo("properties-1"));
        Assert.That(moved.AttachmentId, Is.EqualTo(attachment));
        Assert.That(moved.Page, Is.Null);
        GC.KeepAlive(fixture);
    }

    [Test]
    public async Task CancelledInspectionSharesAndReleasesTheSameDispatcherSlotAsTreeReads()
    {
        using var target = new DispatcherThread();
        var attachment = Guid.NewGuid();
        var root = target.Invoke(CreateVisualTree);
        using var probe = target.Invoke(() => new VisualTreeProbe(attachment, root));
        var handle = Page(await Finish(probe.ReadAsync(Frame(attachment, depth: 0)))).Items.Single().Handle;
        using var cancellation = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocker = BlockDispatcher(target, entered, release);
        try
        {
            Assert.That(entered.Wait(DispatcherThread.WaitLimit), Is.True);
            var pending = probe.InspectAsync(InspectFrame(attachment, handle), cancellation.Token);
            Assert.That(pending.IsCompleted, Is.False);
            AssertFailure(await Finish(probe.ReadAsync(Frame(attachment))), BridgeErrorCodes.RateLimited);

            cancellation.Cancel();
            var cancelled = await Finish(pending);
            Assert.That(cancelled.ErrorCode, Is.EqualTo(BridgeErrorCodes.Cancelled));
            Assert.That(cancelled.RequestId, Is.EqualTo("inspect-1"));
            Assert.That(cancelled.Summary, Is.Null);
            Assert.That(blocker.IsCompleted, Is.False);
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

    private static byte[] InspectFrame(Guid attachment, string handle)
        => ElementInspectRequestCodec.Encode(new ElementInspectRequest("inspect-1", attachment, DateTimeOffset.UtcNow.AddSeconds(20), handle));

    private static byte[] ContentFrame(Guid attachment, string handle, string newContent, string? expectedBefore = null, string requestId = "edit-1")
        => ButtonContentRequestCodec.Encode(new ButtonContentRequest(requestId, attachment, DateTimeOffset.UtcNow.AddSeconds(5),
            handle, newContent, expectedBefore));

    private static byte[] PropertiesFrame(Guid attachment, string handle, string? filter = null, int pageSize = 16)
        => PropertiesReadRequestCodec.Encode(new PropertiesReadRequest("properties-1", attachment,
            DateTimeOffset.UtcNow.AddSeconds(20), handle, filter, pageSize));

    private static PropertiesReadPage PropertiesPage(PropertiesReadResult result)
    {
        Assert.That(result.Page, Is.Not.Null, result.ErrorCode);
        return result.Page!;
    }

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

    private sealed class BindingTestBorder : Border
    {
        public new double Width => throw new InvalidOperationException("A CLR property wrapper must never be called by the probe.");

        public string Password => throw new InvalidOperationException("An arbitrary CLR property must never be called by the probe.");
    }

    private sealed class PropertyBindingSource
    {
        public int ReadCount { get; private set; }

        public double PrivateWidth
        {
            get
            {
                this.ReadCount++;
                return 31;
            }
        }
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
