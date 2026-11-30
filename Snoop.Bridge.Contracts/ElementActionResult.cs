namespace Snoop.Bridge.Contracts;

using System;

public sealed class ElementActionResult
{
    private ElementActionResult(string? requestId, Guid attachmentId, string? elementHandle, bool dispatched, string? errorCode)
    {
        this.RequestId = requestId;
        this.AttachmentId = attachmentId;
        this.ElementHandle = elementHandle;
        this.Dispatched = dispatched;
        this.ErrorCode = errorCode;
    }

    public string? RequestId { get; }

    public Guid AttachmentId { get; }

    public string? ElementHandle { get; }

    public bool Dispatched { get; }

    public string? ErrorCode { get; }

    public static ElementActionResult Success(string requestId, Guid attachmentId, string elementHandle, bool dispatched)
        => new(requestId ?? throw new ArgumentNullException(nameof(requestId)), attachmentId,
            elementHandle ?? throw new ArgumentNullException(nameof(elementHandle)), dispatched, errorCode: null);

    public static ElementActionResult Failure(string? requestId, Guid attachmentId, string errorCode)
        => new(requestId, attachmentId, elementHandle: null, dispatched: false,
            errorCode ?? throw new ArgumentNullException(nameof(errorCode)));
}
