namespace Snoop.Bridge.Probe;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Snoop.Bridge.Contracts;

internal sealed class VisualTreeReader
{
    private const int MaxCursors = 16;
    private const int MaxScopeParentLinks = 256;
    // A tree read can issue handles for descendants below its permitted subtree root depth.
    private const int MaxIssuedHandleParentLinks = MaxScopeParentLinks + IpcRequestCodec.MaxTreeDepth;
    private const int MaxTextLength = 256;
    private const int PreparationSeconds = 40;
    private static readonly string[] InspectCapabilities = { "visual_tree" };

    private readonly WeakReference<DependencyObject> attachedRoot;
    private readonly VisualHandleTable handles = new();
    private readonly Dictionary<string, Cursor> cursors = new(StringComparer.Ordinal);
    private readonly List<string> cursorOrder = new(MaxCursors);
    private PreparedButtonContent? preparedButtonContent;
    private PreparedElementAction? preparedElementAction;

    public VisualTreeReader(DependencyObject root)
    {
        this.attachedRoot = new WeakReference<DependencyObject>(root);
    }

    public VisualTreeReadResult Read(VisualTreeReadRequest request, CancellationToken cancellationToken, DateTimeOffset stopBy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.attachedRoot.TryGetTarget(out var root))
        {
            return Fail(BridgeErrorCodes.TargetExited);
        }

        root.VerifyAccess();
        if (root is not (Visual or Visual3D))
        {
            return Fail(BridgeErrorCodes.InvalidValue);
        }

        var scopeRoot = request.Root is null ? root : this.handles.Resolve(request.Root);
        if (scopeRoot is null || FindScopePathLength(scopeRoot, root, cancellationToken) == 0)
        {
            return Fail(BridgeErrorCodes.StaleHandle);
        }

        var frontier = new List<Frame>(request.Depth + 1);
        var depthPruned = false;
        if (request.Cursor is not null)
        {
            if (!this.cursors.TryGetValue(request.Cursor, out var cursor)
                || !string.Equals(cursor.Root, request.Root, StringComparison.Ordinal)
                || cursor.Depth != request.Depth
                || !IsCurrent(cursor, scopeRoot, cancellationToken))
            {
                return Fail(BridgeErrorCodes.StaleHandle);
            }

            frontier.AddRange(cursor.Frontier);
            depthPruned = cursor.DepthPruned;
        }

        var rows = new List<NodeDraft>(request.PageSize);
        var createdHandles = new List<DependencyObject>();
        var committed = false;
        try
        {
            if (request.Cursor is null && !CollectNode(scopeRoot, null, 0))
            {
                return Fail(BridgeErrorCodes.RateLimited);
            }

            while (FindNextParent(frontier, request.Depth) is { } parent)
            {
                if (rows.Count == request.PageSize)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!parent.Target.TryGetTarget(out var target)
                    || VisualTreeHelper.GetChildrenCount(target) != parent.ChildCount)
                {
                    return Fail(BridgeErrorCodes.StaleHandle);
                }

                var child = VisualTreeHelper.GetChild(target, parent.NextChildIndex);
                if (!ReferenceEquals(VisualTreeHelper.GetParent(child), target))
                {
                    return Fail(BridgeErrorCodes.StaleHandle);
                }

                frontier[frontier.Count - 1] = parent.Advance(child);
                if (!CollectNode(child, parent.Handle, parent.Depth + 1))
                {
                    return Fail(BridgeErrorCodes.RateLimited);
                }
            }

            var nextCursor = frontier.Count > 0 ? Guid.NewGuid().ToString("N") : null;
            var result = VisualTreeReadResult.Success(request.RequestId, request.AttachmentId,
                new VisualTreePage(CreatePageItems(rows), nextCursor, DateTimeOffset.UtcNow, depthPruned || nextCursor is not null));
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= stopBy)
            {
                return Fail(BridgeErrorCodes.Timeout);
            }

            if (request.Cursor is not null)
            {
                this.RemoveCursor(request.Cursor);
            }

            if (nextCursor is not null)
            {
                this.SaveCursor(nextCursor, new Cursor(request.Root, request.Depth, depthPruned, frontier));
            }

            committed = true;
            return result;
        }
        finally
        {
            if (!committed)
            {
                this.handles.Revoke(createdHandles);
            }
        }

        VisualTreeReadResult Fail(string errorCode)
            => VisualTreeReadResult.Failure(request.RequestId, request.AttachmentId, errorCode);

        bool CollectNode(DependencyObject target, string? parentHandle, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handle = this.handles.GetOrCreate(target, createdHandles, cancellationToken);
            if (handle is null)
            {
                return false;
            }

            var childCount = VisualTreeHelper.GetChildrenCount(target);
            var (type, name) = DescribeVisual(target);
            rows.Add(new NodeDraft(handle, parentHandle, type, name, childCount));
            depthPruned |= depth == request.Depth && childCount > 0;
            frontier.Add(new Frame(new WeakReference<DependencyObject>(target), handle, depth, childCount));
            return true;
        }
    }

    public ElementInspectResult Inspect(ElementInspectRequest request, CancellationToken cancellationToken, DateTimeOffset stopBy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.attachedRoot.TryGetTarget(out var root))
        {
            return Fail(BridgeErrorCodes.TargetExited);
        }

        var path = new List<DependencyObject>(ElementInspectResponseCodec.MaxPathSegments);
        var target = this.ResolveScopedElement(root, request.ElementHandle, cancellationToken, out var pathLength, path);
        if (target is null)
        {
            return Fail(BridgeErrorCodes.StaleHandle);
        }

        var segments = new ElementPathSegment[path.Count];
        for (var index = 0; index < segments.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (type, name) = DescribeVisual(path[path.Count - 1 - index]);
            segments[index] = new ElementPathSegment(type, name);
        }

        var leaf = segments[segments.Length - 1];
        var bounds = ReadRootRelativeBounds(target, root);
        cancellationToken.ThrowIfCancellationRequested();
        if (DateTimeOffset.UtcNow >= stopBy)
        {
            return Fail(BridgeErrorCodes.Timeout);
        }

        var capabilities = pathLength - 1 <= MaxScopeParentLinks ? InspectCapabilities : Array.Empty<string>();
        return ElementInspectResult.Success(request.RequestId, request.AttachmentId,
            new ElementSummary(request.ElementHandle, leaf.Type, leaf.Name, segments, pathLength > segments.Length, bounds, capabilities));

        ElementInspectResult Fail(string errorCode)
            => ElementInspectResult.Failure(request.RequestId, request.AttachmentId, errorCode);
    }

    public PropertiesReadResult ReadProperties(PropertiesReadRequest request, CancellationToken cancellationToken, DateTimeOffset stopBy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.attachedRoot.TryGetTarget(out var root))
        {
            return Fail(BridgeErrorCodes.TargetExited);
        }

        var target = this.ResolveScopedElement(root, request.ElementHandle, cancellationToken, out _);
        if (target is null)
        {
            return Fail(BridgeErrorCodes.StaleHandle);
        }

        var page = VisualPropertyReader.Read(target, request, cancellationToken);
        // WPF value resolution can be reentrant. Refuse a page if the visual moved out of scope.
        var isStillInScope = FindScopePathLength(target, root, cancellationToken, MaxIssuedHandleParentLinks) != 0;
        cancellationToken.ThrowIfCancellationRequested();
        if (DateTimeOffset.UtcNow >= stopBy)
        {
            return Fail(BridgeErrorCodes.Timeout);
        }

        if (!isStillInScope)
        {
            return Fail(BridgeErrorCodes.StaleHandle);
        }

        return PropertiesReadResult.Success(request.RequestId, request.AttachmentId, page);

        PropertiesReadResult Fail(string errorCode)
            => PropertiesReadResult.Failure(request.RequestId, request.AttachmentId, errorCode);
    }

    public ButtonContentResult ChangeButtonContent(
        ButtonContentRequest request,
        Func<bool> canRecordEdit,
        Func<Button, string, string, CancellationToken, DateTimeOffset, bool> applyEdit,
        CancellationToken cancellationToken,
        DateTimeOffset stopBy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.ExpectedBefore is null)
        {
            // The attached Host coordinates one pending approval for this Probe at a time.
            this.preparedButtonContent = null;
        }
        else if (!this.TryConsumeButtonContentPreparation(request))
        {
            return Fail(BridgeErrorCodes.TargetChanged);
        }

        if (!this.attachedRoot.TryGetTarget(out var root))
        {
            return Fail(BridgeErrorCodes.TargetExited);
        }

        var target = this.ResolveScopedElement(root, request.ElementHandle, cancellationToken, out _);
        if (target is null)
        {
            return Fail(BridgeErrorCodes.StaleHandle);
        }

        if (target is not Button button || button.GetType() != typeof(Button)
            || !canRecordEdit() || ReadLocalButtonContent(button) is not { } before)
        {
            return Fail(BridgeErrorCodes.ReadOnlyProperty);
        }

        if (request.ExpectedBefore is { } expected && !string.Equals(before, expected, StringComparison.Ordinal))
        {
            return Fail(BridgeErrorCodes.TargetChanged);
        }

        if (string.Equals(before, request.NewContent, StringComparison.Ordinal))
        {
            return Fail(BridgeErrorCodes.InvalidValue);
        }

        var inScope = FindScopePathLength(button, root, cancellationToken, MaxIssuedHandleParentLinks) != 0;
        cancellationToken.ThrowIfCancellationRequested();
        if (DateTimeOffset.UtcNow >= stopBy)
        {
            return Fail(BridgeErrorCodes.Timeout);
        }

        if (!inScope)
        {
            return Fail(BridgeErrorCodes.StaleHandle);
        }

        if (request.ExpectedBefore is null)
        {
            this.preparedButtonContent = new PreparedButtonContent(request.RequestId, request.ElementHandle, request.NewContent, before);
            return ButtonContentResult.Success(request.RequestId, request.AttachmentId,
                new ButtonContentChange(request.ElementHandle, before, before, canUndo: false));
        }

        if (!applyEdit(button, before, request.NewContent, cancellationToken, stopBy))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Fail(DateTimeOffset.UtcNow >= stopBy ? BridgeErrorCodes.Timeout : BridgeErrorCodes.InspectorError);
        }

        return ButtonContentResult.Success(request.RequestId, request.AttachmentId,
            new ButtonContentChange(request.ElementHandle, before, request.NewContent, canUndo: true));

        ButtonContentResult Fail(string errorCode)
            => ButtonContentResult.Failure(request.RequestId, request.AttachmentId, errorCode);
    }

    public ElementActionResult InvokeElement(ElementActionRequest request, CancellationToken cancellationToken, DateTimeOffset stopBy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.PrepareOnly)
        {
            this.preparedElementAction = null;
        }
        else if (!this.TryConsumeElementActionPreparation(request))
        {
            return Fail(BridgeErrorCodes.TargetChanged);
        }

        if (!this.attachedRoot.TryGetTarget(out var root))
        {
            return Fail(BridgeErrorCodes.TargetExited);
        }

        var target = this.ResolveScopedElement(root, request.ElementHandle, cancellationToken, out _);
        if (target is null)
        {
            return Fail(BridgeErrorCodes.StaleHandle);
        }

        if (target is not Button button || button.GetType() != typeof(Button)
            || !button.IsLoaded || !button.IsVisible || !button.IsEnabled
            || !HasScrollViewerInScope(button, root, cancellationToken))
        {
            return Fail(BridgeErrorCodes.NotSupported);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (DateTimeOffset.UtcNow >= stopBy)
        {
            return Fail(BridgeErrorCodes.Timeout);
        }

        if (request.PrepareOnly)
        {
            this.preparedElementAction = new PreparedElementAction(request.RequestId, request.ElementHandle);
        }
        else
        {
            button.BringIntoView();
        }

        return ElementActionResult.Success(request.RequestId, request.AttachmentId, request.ElementHandle,
            dispatched: !request.PrepareOnly);

        ElementActionResult Fail(string errorCode)
            => ElementActionResult.Failure(request.RequestId, request.AttachmentId, errorCode);
    }

    private bool TryConsumeElementActionPreparation(ElementActionRequest request)
    {
        if (this.preparedElementAction is not { } prepared)
        {
            return false;
        }

        if (Stopwatch.GetTimestamp() - prepared.CreatedAt >= PreparationSeconds * Stopwatch.Frequency)
        {
            this.preparedElementAction = null;
            return false;
        }

        if (prepared.RequestId != request.RequestId || prepared.ElementHandle != request.ElementHandle)
        {
            return false;
        }

        this.preparedElementAction = null;
        return true;
    }

    private static bool HasScrollViewerInScope(Button button, DependencyObject root, CancellationToken cancellationToken)
    {
        DependencyObject? current = button;
        for (var steps = 0; current is not null && steps <= MaxIssuedHandleParentLinks; steps++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current is ScrollViewer)
            {
                return true;
            }

            if (ReferenceEquals(current, root) || steps == MaxIssuedHandleParentLinks)
            {
                break;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private bool TryConsumeButtonContentPreparation(ButtonContentRequest request)
    {
        if (this.preparedButtonContent is not { } prepared)
        {
            return false;
        }

        if (Stopwatch.GetTimestamp() - prepared.CreatedAt >= PreparationSeconds * Stopwatch.Frequency)
        {
            this.preparedButtonContent = null;
            return false;
        }

        if (prepared.RequestId != request.RequestId || prepared.ElementHandle != request.ElementHandle
            || prepared.NewContent != request.NewContent || prepared.Before != request.ExpectedBefore)
        {
            return false;
        }

        this.preparedButtonContent = null;
        return true;
    }

    private static string? ReadLocalButtonContent(Button button)
    {
        var property = ContentControl.ContentProperty;
        var source = DependencyPropertyHelper.GetValueSource(button, property);
        if (button.IsSealed || source.BaseValueSource != BaseValueSource.Local || source.IsExpression
            || source.IsAnimated || source.IsCoerced || source.IsCurrent || BindingOperations.IsDataBound(button, property))
        {
            return null;
        }

        return button.ReadLocalValue(property) is string { Length: <= ButtonContentRequestCodec.MaximumContentLength } content
            ? content : null;
    }

    private DependencyObject? ResolveScopedElement(DependencyObject root, string handle, CancellationToken cancellationToken,
        out int pathLength, List<DependencyObject>? nearestVisuals = null)
    {
        root.VerifyAccess();
        var target = this.handles.Resolve(handle);
        pathLength = target is null ? 0
            : FindScopePathLength(target, root, cancellationToken, MaxIssuedHandleParentLinks, nearestVisuals);
        return pathLength == 0 ? null : target;
    }

    private static int FindScopePathLength(DependencyObject target, DependencyObject root, CancellationToken cancellationToken,
        int maxParentLinks = MaxScopeParentLinks, List<DependencyObject>? nearestVisuals = null)
    {
        DependencyObject? current = target;
        for (var steps = 0; current is not null && steps <= maxParentLinks; steps++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (nearestVisuals is { Count: < ElementInspectResponseCodec.MaxPathSegments })
            {
                nearestVisuals.Add(current);
            }

            if (ReferenceEquals(current, root))
            {
                return steps + 1;
            }

            if (steps < maxParentLinks)
            {
                current = VisualTreeHelper.GetParent(current);
            }
        }

        return 0;
    }

    private static (string Type, string? Name) DescribeVisual(DependencyObject visual)
    {
        var type = visual.GetType();
        var name = (visual as FrameworkElement)?.Name;
        return (LimitText(type.FullName ?? type.Name), name is null or "" ? null : LimitText(name));
    }

    private static ElementBounds? ReadRootRelativeBounds(DependencyObject target, DependencyObject root)
    {
        if (target is not UIElement { IsArrangeValid: true } element || root is not Visual ancestor)
        {
            return null;
        }

        try
        {
            var bounds = new Rect(element.RenderSize);
            if (!ReferenceEquals(element, ancestor))
            {
                bounds = element.TransformToAncestor(ancestor).TransformBounds(bounds);
            }

            return !bounds.IsEmpty && IsFinite(bounds.X) && IsFinite(bounds.Y)
                   && IsFinite(bounds.Width) && IsFinite(bounds.Height)
                   && bounds.Width >= 0 && bounds.Height >= 0
                ? new ElementBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height)
                : null;
        }
        catch (InvalidOperationException)
        {
            // Some visual ancestry, such as a non-planar 3D projection, has no 2D layout transform.
            return null;
        }
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static bool IsCurrent(Cursor cursor, DependencyObject scopeRoot, CancellationToken cancellationToken)
    {
        DependencyObject? expected = scopeRoot;
        foreach (var frame in cursor.Frontier)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!frame.Target.TryGetTarget(out var target) || !ReferenceEquals(target, expected)
                || VisualTreeHelper.GetChildrenCount(target) != frame.ChildCount)
            {
                return false;
            }

            expected = null;
            if (frame.NextChildIndex != 0 &&
                (frame.LastChild is null
                 || !frame.LastChild.TryGetTarget(out expected)
                 || !ReferenceEquals(VisualTreeHelper.GetChild(target, frame.NextChildIndex - 1), expected)
                 || !ReferenceEquals(VisualTreeHelper.GetParent(expected), target)))
            {
                return false;
            }
        }

        return true;
    }

    private static Frame? FindNextParent(List<Frame> frontier, int maxDepth)
    {
        // At most one frame per level. Removing exhausted frames cannot scale with sibling count.
        while (frontier.Count > 0)
        {
            var index = frontier.Count - 1;
            var frame = frontier[index];
            if (frame.Depth < maxDepth && frame.NextChildIndex < frame.ChildCount)
            {
                return frame;
            }

            frontier.RemoveAt(index);
        }

        return null;
    }

    private static IEnumerable<VisualTreeNode> CreatePageItems(List<NodeDraft> rows)
    {
        var childCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.ParentHandle is not null)
            {
                childCounts.TryGetValue(row.ParentHandle, out var count);
                childCounts[row.ParentHandle] = count + 1;
            }
        }

        foreach (var row in rows)
        {
            childCounts.TryGetValue(row.Handle, out var capturedChildren);
            yield return new VisualTreeNode(row.Handle, row.ParentHandle, row.Type, row.Name,
                row.ChildCount, capturedChildren < row.ChildCount);
        }
    }

    private static string LimitText(string text)
    {
        if (text.Length <= MaxTextLength)
        {
            return text;
        }

        var count = char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
        return text.Substring(0, count);
    }

    private void SaveCursor(string id, Cursor cursor)
    {
        if (this.cursorOrder.Count == MaxCursors)
        {
            this.RemoveCursor(this.cursorOrder[0]);
        }

        this.cursors.Add(id, cursor);
        this.cursorOrder.Add(id);
    }

    private void RemoveCursor(string id)
    {
        this.cursors.Remove(id);
        this.cursorOrder.Remove(id);
    }

    private sealed class Frame
    {
        public Frame(WeakReference<DependencyObject> target, string handle, int depth, int childCount,
            int nextChildIndex = 0, WeakReference<DependencyObject>? lastChild = null)
        {
            this.Target = target;
            this.Handle = handle;
            this.Depth = depth;
            this.ChildCount = childCount;
            this.NextChildIndex = nextChildIndex;
            this.LastChild = lastChild;
        }

        public WeakReference<DependencyObject> Target { get; }

        public string Handle { get; }

        public int Depth { get; }

        public int ChildCount { get; }

        public int NextChildIndex { get; }

        public WeakReference<DependencyObject>? LastChild { get; }

        public Frame Advance(DependencyObject child)
            => new(this.Target, this.Handle, this.Depth, this.ChildCount, this.NextChildIndex + 1,
                new WeakReference<DependencyObject>(child));
    }

    private sealed class Cursor
    {
        public Cursor(string? root, int depth, bool depthPruned, List<Frame> frontier)
        {
            this.Root = root;
            this.Depth = depth;
            this.DepthPruned = depthPruned;
            this.Frontier = frontier;
        }

        public string? Root { get; }

        public int Depth { get; }

        public bool DepthPruned { get; }

        public IReadOnlyList<Frame> Frontier { get; }
    }

    private sealed class PreparedElementAction
    {
        public PreparedElementAction(string requestId, string elementHandle)
        {
            this.RequestId = requestId;
            this.ElementHandle = elementHandle;
        }

        public string RequestId { get; }

        public string ElementHandle { get; }

        public long CreatedAt { get; } = Stopwatch.GetTimestamp();
    }

    private sealed class PreparedButtonContent
    {
        public PreparedButtonContent(string requestId, string elementHandle, string newContent, string before)
        {
            this.RequestId = requestId;
            this.ElementHandle = elementHandle;
            this.NewContent = newContent;
            this.Before = before;
        }

        public string RequestId { get; }

        public string ElementHandle { get; }

        public string NewContent { get; }

        public string Before { get; }

        public long CreatedAt { get; } = Stopwatch.GetTimestamp();
    }

    private readonly struct NodeDraft
    {
        public NodeDraft(string handle, string? parentHandle, string type, string? name, int childCount)
        {
            this.Handle = handle;
            this.ParentHandle = parentHandle;
            this.Type = type;
            this.Name = name;
            this.ChildCount = childCount;
        }

        public string Handle { get; }

        public string? ParentHandle { get; }

        public string Type { get; }

        public string? Name { get; }

        public int ChildCount { get; }
    }
}
