namespace Snoop.Bridge.Contracts;

using System;

public sealed class ElementActionRequest
{
    public ElementActionRequest(string requestId, Guid attachmentId, DateTimeOffset deadlineUtc, string elementHandle, bool prepareOnly)
    {
        this.RequestId = requestId;
        this.AttachmentId = attachmentId;
        this.DeadlineUtc = deadlineUtc.ToUniversalTime();
        this.ElementHandle = elementHandle;
        this.PrepareOnly = prepareOnly;
    }

    public string RequestId { get; }

    public Guid AttachmentId { get; }

    public DateTimeOffset DeadlineUtc { get; }

    public string ElementHandle { get; }

    public bool PrepareOnly { get; }
}
