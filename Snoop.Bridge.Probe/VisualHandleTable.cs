namespace Snoop.Bridge.Probe;

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;

internal sealed class VisualHandleTable
{
    private const int MaxHandles = 4096;
    private readonly ConditionalWeakTable<DependencyObject, Handle> handlesByTarget = new();
    private readonly Dictionary<string, WeakReference<DependencyObject>> targetsByHandle = new(StringComparer.Ordinal);

    public DependencyObject? Resolve(string handle)
        => this.targetsByHandle.TryGetValue(handle, out var reference) && reference.TryGetTarget(out var target)
            ? target
            : null;

    public string? GetOrCreate(DependencyObject target, List<DependencyObject> created, CancellationToken cancellationToken)
    {
        if (this.handlesByTarget.TryGetValue(target, out var existing))
        {
            return existing.Id;
        }

        if (this.targetsByHandle.Count == MaxHandles)
        {
            this.PruneCollectedTargets(cancellationToken);
            if (this.targetsByHandle.Count == MaxHandles)
            {
                return null;
            }
        }

        var id = Guid.NewGuid().ToString("N");
        var handle = new Handle(id);
        this.targetsByHandle.Add(id, new WeakReference<DependencyObject>(target));
        this.handlesByTarget.Add(target, handle);
        created.Add(target);
        return id;
    }

    public void Revoke(IEnumerable<DependencyObject> created)
    {
        foreach (var target in created)
        {
            if (this.handlesByTarget.TryGetValue(target, out var handle))
            {
                this.targetsByHandle.Remove(handle.Id);
                this.handlesByTarget.Remove(target);
            }
        }
    }

    private void PruneCollectedTargets(CancellationToken cancellationToken)
    {
        var collected = new List<string>();
        foreach (var item in this.targetsByHandle)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!item.Value.TryGetTarget(out _))
            {
                collected.Add(item.Key);
            }
        }

        foreach (var id in collected)
        {
            this.targetsByHandle.Remove(id);
        }
    }

    private sealed class Handle
    {
        public Handle(string id)
        {
            this.Id = id;
        }

        public string Id { get; }
    }
}
