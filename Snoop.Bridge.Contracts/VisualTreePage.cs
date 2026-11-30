namespace Snoop.Bridge.Contracts;

using System;
using System.Collections.Generic;
using System.Linq;

public sealed class VisualTreePage
{
    public VisualTreePage(IEnumerable<VisualTreeNode> items, string? nextCursor, DateTimeOffset capturedUtc, bool partial)
    {
        this.Items = Array.AsReadOnly(items.ToArray());
        this.NextCursor = nextCursor;
        this.CapturedUtc = capturedUtc.ToUniversalTime();
        this.Partial = partial;
    }

    public IReadOnlyList<VisualTreeNode> Items { get; }

    public string? NextCursor { get; }

    public DateTimeOffset CapturedUtc { get; }

    public bool Partial { get; }
}
