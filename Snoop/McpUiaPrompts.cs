namespace Snoop;

using System;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;

internal static class McpUiaPrompts
{
    private const int MaximumPreviewTextLength = 256;
    private static readonly XmlDictionaryReaderQuotas PreviewQuotas = new() { MaxDepth = 4 };
    private static readonly long MaximumFileTime = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc();

    public static McpAttachRequest? ParseAttach(string line)
    {
        if (line.Length > 128 || !line.StartsWith("UIA_ATTACH_PROMPT1\t", StringComparison.Ordinal))
        {
            return null;
        }

        var fields = line.Split('\t');
        return fields.Length == 6 && McpHostControl.TryParseId(fields[1], out var requestId)
               && McpHostControl.TryParseId(fields[2], out var clientId)
               && TryParseTarget(fields[3], fields[4], fields[5], out var processId, out var creationTime, out var hwnd)
            ? new McpAttachRequest(requestId, clientId, processId, creationTime, hwnd)
            : null;
    }

    public static McpWritePromptRequest? ParseAction(string line)
    {
        if (line.Length > 12 * 1024 || !line.StartsWith("UIA_ACTION_PROMPT1\t", StringComparison.Ordinal))
        {
            return null;
        }

        var fields = line.Split('\t');
        if (fields.Length != 10
            || !McpHostControl.TryParseId(fields[1], out var requestId)
            || !McpHostControl.TryParseId(fields[2], out var clientId)
            || !McpHostControl.TryParseId(fields[3], out var attachmentId)
            || !TryParseTarget(fields[4], fields[5], fields[6], out var processId, out var creationTime, out var hwnd)
            || !McpWriteControl.IsToken(fields[7])
            || fields[8] is not ("invoke" or "set_value" or "toggle"))
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(fields[9]);
            if (Convert.ToBase64String(bytes) != fields[9])
            {
                return null;
            }

            using var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, PreviewQuotas);
            var preview = XElement.Load(reader, LoadOptions.PreserveWhitespace);
            var action = fields[8];
            if ((string?)preview.Attribute("type") != "object"
                || !TryReadText(preview, "name", out var name) || name is null
                || !TryReadText(preview, "automationId", out var automationId) || automationId is null
                || !TryReadText(preview, "controlType", out var type) || type is not { Length: > 0 }
                || !TryReadText(preview, "before", out var before)
                || !TryReadBeforeTruncated(preview, action, out var beforeTruncated)
                || !TryReadText(preview, "proposedValue", out var proposed)
                || !IsValidActionPreview(action, before, proposed))
            {
                return null;
            }

            return McpWritePromptRequest.CreateUiaAction(requestId, clientId, attachmentId, processId, creationTime, hwnd,
                fields[7], action, EscapeLabel(name), EscapeLabel(automationId), EscapeLabel(type),
                before is null ? null : action == "set_value" ? QuoteValue(before) : before, beforeTruncated,
                proposed is null ? null : QuoteValue(proposed));
        }
        catch (Exception exception) when (exception is FormatException or XmlException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsValidActionPreview(string action, string? before, string? proposed)
        => action switch
        {
            "set_value" => before is not null && proposed is not null,
            "toggle" => before is "On" or "Off" or "Indeterminate" && proposed is null,
            _ => before is null && proposed is null,
        };

    private static bool TryParseTarget(string pidText, string createdText, string handleText,
        out int pid, out long created, out long handle)
    {
        created = 0;
        handle = 0;
        return int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0
               && pidText == pid.ToString(CultureInfo.InvariantCulture)
               && long.TryParse(createdText, NumberStyles.None, CultureInfo.InvariantCulture, out created)
               && created > 0 && created <= MaximumFileTime && createdText == created.ToString(CultureInfo.InvariantCulture)
               && long.TryParse(handleText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out handle)
               && handle != 0 && (IntPtr.Size != 4 || handle is >= int.MinValue and <= int.MaxValue)
               && handleText == handle.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryReadText(XElement preview, string property, out string? value)
    {
        value = null;
        var field = preview.Elements(property).SingleOrDefault();
        if (field is null)
        {
            return false;
        }

        var type = (string?)field.Attribute("type");
        if (type == "null")
        {
            return true;
        }

        if (type != "string")
        {
            return false;
        }

        value = field.Value;
        return value.Length <= MaximumPreviewTextLength;
    }

    private static bool TryReadBeforeTruncated(XElement preview, string action, out bool truncated)
    {
        truncated = false;
        var isSetValue = action == "set_value";
        var field = preview.Elements("beforeTruncated").SingleOrDefault();
        if (field is null)
        {
            return !isSetValue && preview.Elements().Count() == 5;
        }

        if (preview.Elements().Count() != 6)
        {
            return false;
        }

        var type = (string?)field.Attribute("type");
        if (type == "null")
        {
            return !isSetValue;
        }

        if (type != "boolean" || field.Value is not ("true" or "false"))
        {
            return false;
        }

        truncated = field.Value == "true";
        return !truncated || isSetValue;
    }

    private static string QuoteValue(string text) => "\"" + EscapeLabel(text, quote: true) + "\"";

    internal static string EscapeLabel(string text, bool quote = false)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            escaped.Append(character switch
            {
                '\\' => "\\\\",
                '"' when quote => "\\\"",
                '\r' => "\\r",
                '\n' => "\\n",
                '\t' => "\\t",
                _ when char.GetUnicodeCategory(character) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    => "\\u" + ((int)character).ToString("x4", CultureInfo.InvariantCulture),
                _ => character.ToString(),
            });
        }

        return escaped.ToString();
    }
}
