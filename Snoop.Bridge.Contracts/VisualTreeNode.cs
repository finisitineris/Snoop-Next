namespace Snoop.Bridge.Contracts;

public sealed class VisualTreeNode
{
    public VisualTreeNode(string handle, string? parentHandle, string type, string? name, int childCount, bool hasMoreChildren)
    {
        this.Handle = handle;
        this.ParentHandle = parentHandle;
        this.Type = type;
        this.Name = name;
        this.ChildCount = childCount;
        this.HasMoreChildren = hasMoreChildren;
    }

    public string Handle { get; }

    public string? ParentHandle { get; }

    public string Type { get; }

    public string? Name { get; }

    public int ChildCount { get; }

    public bool HasMoreChildren { get; }
}
