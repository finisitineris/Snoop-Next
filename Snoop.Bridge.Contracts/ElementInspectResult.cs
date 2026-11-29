namespace Snoop.Bridge.Contracts;

using System;

public sealed class ElementInspectResult
{
    private ElementInspectResult(string? requestId, Guid attachmentId, ElementSummary? summary, string? errorCode)
    {
        this.RequestId = requestId;
        this.AttachmentId = attachmentId;
        this.Summary = summary;
        this.ErrorCode = errorCode;
    }

    public string? RequestId { get; }

    public Guid AttachmentId { get; }

    public ElementSummary? Summary { get; }

    public string? ErrorCode { get; }

    public bool IsSuccess => this.Summary is not null;

    public static ElementInspectResult Success(string requestId, Guid attachmentId, ElementSummary summary)
        => new(requestId ?? throw new ArgumentNullException(nameof(requestId)), attachmentId,
            summary ?? throw new ArgumentNullException(nameof(summary)), errorCode: null);

    public static ElementInspectResult Failure(string? requestId, Guid attachmentId, string errorCode)
        => new(requestId, attachmentId, summary: null, errorCode ?? throw new ArgumentNullException(nameof(errorCode)));
}
