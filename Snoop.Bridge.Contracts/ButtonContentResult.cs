namespace Snoop.Bridge.Contracts;

using System;

public sealed class ButtonContentChange
{
    public ButtonContentChange(string elementHandle, string before, string after, bool canUndo)
    {
        this.ElementHandle = elementHandle;
        this.Before = before;
        this.After = after;
        this.CanUndo = canUndo;
    }

    public string ElementHandle { get; }

    public string Before { get; }

    public string After { get; }

    public bool CanUndo { get; }
}

public sealed class ButtonContentResult
{
    private ButtonContentResult(string? requestId, Guid attachmentId, ButtonContentChange? change, string? errorCode)
    {
        this.RequestId = requestId;
        this.AttachmentId = attachmentId;
        this.Change = change;
        this.ErrorCode = errorCode;
    }

    public string? RequestId { get; }

    public Guid AttachmentId { get; }

    public ButtonContentChange? Change { get; }

    public string? ErrorCode { get; }

    public static ButtonContentResult Success(string requestId, Guid attachmentId, ButtonContentChange change)
        => new(requestId ?? throw new ArgumentNullException(nameof(requestId)), attachmentId,
            change ?? throw new ArgumentNullException(nameof(change)), errorCode: null);

    public static ButtonContentResult Failure(string? requestId, Guid attachmentId, string errorCode)
        => new(requestId, attachmentId, change: null, errorCode ?? throw new ArgumentNullException(nameof(errorCode)));
}
