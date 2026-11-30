namespace Snoop.Bridge.Contracts;

using System;

public sealed class VisualTreeReadRequest
{
    public VisualTreeReadRequest(
        string requestId,
        Guid attachmentId,
        DateTimeOffset deadlineUtc,
        int depth,
        int pageSize,
        string? root = null,
        string? cursor = null)
    {
        this.RequestId = requestId;
        this.AttachmentId = attachmentId;
        this.DeadlineUtc = deadlineUtc.ToUniversalTime();
        this.Depth = depth;
        this.PageSize = pageSize;
        this.Root = root;
        this.Cursor = cursor;
    }

    public string RequestId { get; }

    public Guid AttachmentId { get; }

    public DateTimeOffset DeadlineUtc { get; }

    public int Depth { get; }

    public int PageSize { get; }

    public string? Root { get; }

    public string? Cursor { get; }
}
