namespace Snoop.Bridge.Contracts;

using System;

public sealed class ElementInspectRequest
{
    public ElementInspectRequest(string requestId, Guid attachmentId, DateTimeOffset deadlineUtc, string elementHandle)
    {
        this.RequestId = requestId;
        this.AttachmentId = attachmentId;
        this.DeadlineUtc = deadlineUtc.ToUniversalTime();
        this.ElementHandle = elementHandle;
    }

    public string RequestId { get; }

    public Guid AttachmentId { get; }

    public DateTimeOffset DeadlineUtc { get; }

    public string ElementHandle { get; }
}
