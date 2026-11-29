namespace Snoop.Bridge.Contracts;

using System;

public sealed class PropertiesReadRequest
{
    public PropertiesReadRequest(string requestId, Guid attachmentId, DateTimeOffset deadlineUtc, string elementHandle,
        string? filter = null, int pageSize = PropertiesReadRequestCodec.DefaultPageSize)
    {
        this.RequestId = requestId;
        this.AttachmentId = attachmentId;
        this.DeadlineUtc = deadlineUtc.ToUniversalTime();
        this.ElementHandle = elementHandle;
        this.Filter = filter;
        this.PageSize = pageSize;
    }

    public string RequestId { get; }

    public Guid AttachmentId { get; }

    public DateTimeOffset DeadlineUtc { get; }

    public string ElementHandle { get; }

    public string? Filter { get; }

    public int PageSize { get; }
}
