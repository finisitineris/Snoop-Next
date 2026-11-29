namespace Snoop.Bridge.Contracts;

using System;

public sealed class PropertiesReadResult
{
    private PropertiesReadResult(string? requestId, Guid attachmentId, PropertiesReadPage? page, string? errorCode)
    {
        this.RequestId = requestId;
        this.AttachmentId = attachmentId;
        this.Page = page;
        this.ErrorCode = errorCode;
    }

    public string? RequestId { get; }

    public Guid AttachmentId { get; }

    public PropertiesReadPage? Page { get; }

    public string? ErrorCode { get; }

    public bool IsSuccess => this.Page is not null;

    public static PropertiesReadResult Success(string requestId, Guid attachmentId, PropertiesReadPage page)
        => new(requestId ?? throw new ArgumentNullException(nameof(requestId)), attachmentId,
            page ?? throw new ArgumentNullException(nameof(page)), errorCode: null);

    public static PropertiesReadResult Failure(string? requestId, Guid attachmentId, string errorCode)
        => new(requestId, attachmentId, page: null, errorCode ?? throw new ArgumentNullException(nameof(errorCode)));
}
