namespace Snoop;

using System;
using System.Globalization;
using System.Text;

internal sealed class McpWritePromptRequest
{
    private const string PromptPrefix = "WRITE_PROMPT1";
    private const string InvokePromptPrefix = "INVOKE_PROMPT1";
    private const string ButtonType = "System.Windows.Controls.Button";
    private const int MaximumLabelLength = 256;
    private static readonly long MaximumFileTime = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public McpWritePromptRequest(Guid requestId, Guid clientId, Guid attachmentId, int processId, long processCreationTime,
        string elementHandle, string elementType, string? elementName, string property, string valueType, string valuePreview, string mode,
        string? beforePreview = null)
        : this(requestId, clientId, attachmentId, processId, processCreationTime, elementHandle, elementType, elementName, isScrollIntoView: false)
    {
        this.Property = property;
        this.ValueType = valueType;
        this.ValuePreview = valuePreview;
        this.Mode = mode;
        this.BeforePreview = beforePreview;
    }

    private McpWritePromptRequest(Guid requestId, Guid clientId, Guid attachmentId, int processId, long processCreationTime,
        string elementHandle, string elementType, string? elementName, bool isScrollIntoView)
    {
        this.RequestId = requestId;
        this.ClientId = clientId;
        this.AttachmentId = attachmentId;
        this.ProcessId = processId;
        this.ProcessCreationTime = processCreationTime;
        this.ElementHandle = elementHandle;
        this.ElementType = elementType;
        this.ElementName = elementName;
        this.IsScrollIntoView = isScrollIntoView;
    }

    public Guid RequestId { get; }

    public Guid ClientId { get; }

    public Guid AttachmentId { get; }

    public int ProcessId { get; }

    public long ProcessCreationTime { get; }

    public string ElementHandle { get; }

    public string ElementType { get; }

    public string? ElementName { get; }

    public bool IsScrollIntoView { get; }

    public bool CanApproveOnce => this.UiaAction is not null || this.IsScrollIntoView || this.CanApproveSession;

    public bool CanApproveSession => this.UiaAction is null && !this.IsScrollIntoView && this.BeforePreview is not null;

    public long? WindowHandle { get; private set; }

    public string? UiaAction { get; private set; }

    public string? AutomationId { get; private set; }

    public string Property { get; } = string.Empty;

    public string ValueType { get; } = string.Empty;

    public string ValuePreview { get; private set; } = string.Empty;

    public string Mode { get; } = string.Empty;

    public string? BeforePreview { get; private set; }

    public bool BeforePreviewTruncated { get; private set; }

    public static McpWritePromptRequest CreateScrollIntoView(Guid requestId, Guid clientId, Guid attachmentId, int processId,
        long processCreationTime, string elementHandle, string elementType, string? elementName)
        => new(requestId, clientId, attachmentId, processId, processCreationTime, elementHandle, elementType, elementName,
            isScrollIntoView: true);

    public static McpWritePromptRequest CreateUiaAction(Guid requestId, Guid clientId, Guid attachmentId, int processId,
        long processCreationTime, long windowHandle, string elementHandle, string action, string? elementName,
        string automationId, string controlType, string? before, bool beforeTruncated, string? proposed)
        => new(requestId, clientId, attachmentId, processId, processCreationTime, elementHandle, controlType, elementName,
            isScrollIntoView: false)
        {
            WindowHandle = windowHandle,
            UiaAction = action,
            AutomationId = automationId,
            BeforePreview = before,
            BeforePreviewTruncated = beforeTruncated,
            ValuePreview = proposed ?? string.Empty,
        };

    public string ToWireLine()
    {
        var prefix = this.IsScrollIntoView ? InvokePromptPrefix : PromptPrefix;
        var element = string.Join("\t", prefix, this.RequestId.ToString("N"), this.ClientId.ToString("N"),
            this.AttachmentId.ToString("N"), this.ProcessId.ToString(CultureInfo.InvariantCulture),
            this.ProcessCreationTime.ToString(CultureInfo.InvariantCulture), this.ElementHandle,
            Pack(this.ElementType), Pack(this.ElementName ?? string.Empty));
        if (this.IsScrollIntoView)
        {
            return element + "\t" + McpWriteControl.ScrollIntoViewAction;
        }

        var line = string.Join("\t", element, this.Property, this.ValueType, Pack(this.ValuePreview), this.Mode);
        return this.BeforePreview is { } before ? line + "\t" + Pack(before) : line;
    }

    public static McpWritePromptRequest? Parse(string line)
    {
        if (line.Length > 12 * 1024)
        {
            return null;
        }

        var invoke = line.StartsWith(InvokePromptPrefix + "\t", StringComparison.Ordinal);
        if (!invoke && !line.StartsWith(PromptPrefix + "\t", StringComparison.Ordinal))
        {
            return null;
        }

        var fields = line.Split('\t');
        if ((invoke ? fields.Length != 10 : fields.Length is not (13 or 14))
            || !McpHostControl.TryParseId(fields[1], out var requestId)
            || !McpHostControl.TryParseId(fields[2], out var clientId)
            || !McpHostControl.TryParseId(fields[3], out var attachmentId)
            || !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            || pid <= 0 || fields[4] != pid.ToString(CultureInfo.InvariantCulture)
            || !long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var created)
            || created <= 0 || created > MaximumFileTime || fields[5] != created.ToString(CultureInfo.InvariantCulture)
            || !McpWriteControl.IsToken(fields[6])
            || !TryUnpack(fields[7], MaximumLabelLength, out var elementType) || elementType.Length == 0
            || !TryUnpack(fields[8], MaximumLabelLength, out var elementName))
        {
            return null;
        }

        var name = elementName.Length == 0 ? null : elementName;
        if (invoke)
        {
            return fields[9] == McpWriteControl.ScrollIntoViewAction && elementType == ButtonType
                ? CreateScrollIntoView(requestId, clientId, attachmentId, pid, created, fields[6], elementType, name)
                : null;
        }

        if (!McpWriteControl.IsToken(fields[9], allowDot: true)
            || !McpWriteControl.IsValueType(fields[10])
            || !TryUnpack(fields[11], McpWriteControl.MaximumValuePreviewLength, out var valuePreview) || valuePreview.Length == 0
            || !McpWriteControl.IsWriteMode(fields[12]))
        {
            return null;
        }

        var beforePreview = string.Empty;
        if (fields.Length == 14
            && (elementType != ButtonType || fields[9] != "Content"
                || fields[10] != "string" || fields[12] != "preserve_binding"
                || !TryUnpack(fields[13], McpWriteControl.MaximumValuePreviewLength, out beforePreview) || beforePreview.Length == 0))
        {
            return null;
        }

        return new McpWritePromptRequest(requestId, clientId, attachmentId, pid, created, fields[6],
            elementType, name, fields[9], fields[10], valuePreview, fields[12],
            beforePreview.Length > 0 ? beforePreview : null);
    }

    // Base64 keeps reviewed values and element labels from introducing control delimiters.
    private static string Pack(string field) => Convert.ToBase64String(Encoding.UTF8.GetBytes(field));

    private static bool TryUnpack(string packed, int maximumLength, out string field)
    {
        field = string.Empty;
        try
        {
            var bytes = Convert.FromBase64String(packed);
            field = StrictUtf8.GetString(bytes);
            return field.Length <= maximumLength && packed == Convert.ToBase64String(bytes);
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
        {
            return false;
        }
    }
}
