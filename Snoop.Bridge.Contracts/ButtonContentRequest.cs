namespace Snoop.Bridge.Contracts;

using System;

public sealed class ButtonContentRequest
{
    public ButtonContentRequest(
        string requestId, Guid attachmentId, DateTimeOffset deadlineUtc, string elementHandle, string newContent, string? expectedBefore = null)
    {
        this.RequestId = requestId;
        this.AttachmentId = attachmentId;
        this.DeadlineUtc = deadlineUtc.ToUniversalTime();
        this.ElementHandle = elementHandle;
        this.NewContent = newContent;
        this.ExpectedBefore = expectedBefore;
    }

    public string RequestId { get; }

    public Guid AttachmentId { get; }

    public DateTimeOffset DeadlineUtc { get; }

    public string ElementHandle { get; }

    public string NewContent { get; }

    public string? ExpectedBefore { get; }
}
