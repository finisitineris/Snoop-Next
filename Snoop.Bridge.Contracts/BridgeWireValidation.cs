namespace Snoop.Bridge.Contracts;

using System;
using System.Globalization;
using System.Text.Json;

internal static class BridgeWireValidation
{
    public const int MaxRequestIdLength = 128;
    public const int MaxHandleLength = 128;
    private const int MaxMetadataLength = 256;

    private static readonly string[] UtcTimeFormats =
    {
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
    };

    public static bool IsObjectWithPropertyCount(JsonElement element, int count)
        => element.ValueKind == JsonValueKind.Object && BridgeJsonDocument.GetPropertyCount(element) == count;

    public static bool TryReadString(JsonElement parent, string name, out string value)
    {
        value = string.Empty;
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString()!;
        return true;
    }

    public static bool TryReadNonemptyGuid(string? text, out Guid guid)
    {
        guid = Guid.Empty;
        return text is { Length: 36 }
               && Guid.TryParseExact(text, "D", out guid)
               && guid != Guid.Empty
               && string.Equals(text, guid.ToString("D"), StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryReadUtc(string? value, out DateTimeOffset instant)
    {
        instant = default;
        return value is { Length: 20 or >= 22 and <= 28 }
               && DateTimeOffset.TryParseExact(value, UtcTimeFormats, CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out instant);
    }

    public static bool IsToken(string? value, int maximumLength, bool allowDot = false, bool allowDash = true)
    {
        if (value is null || value.Length == 0 || value.Length > maximumLength)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
                && !(allowDot && character == '.') && !(allowDash && character == '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsMetadata(string text)
    {
        if (text.Length > MaxMetadataLength)
        {
            return false;
        }

        for (var index = 0; index < text.Length; ++index)
        {
            if (!char.IsSurrogate(text[index]))
            {
                continue;
            }

            if (index == text.Length - 1 || !char.IsSurrogatePair(text[index], text[index + 1]))
            {
                return false;
            }

            ++index;
        }

        return true;
    }
}
