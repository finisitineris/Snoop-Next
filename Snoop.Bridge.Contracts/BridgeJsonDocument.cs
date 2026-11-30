namespace Snoop.Bridge.Contracts;

#if NET6_0
using System;
using System.Collections.Generic;
#endif
using System.Text.Json;

internal static class BridgeJsonDocument
{
    private static readonly JsonDocumentOptions Options = new()
    {
#if !NET6_0
        AllowDuplicateProperties = false,
#endif
        MaxDepth = 8,
    };

    public static JsonDocument Parse(byte[] frame)
    {
        var document = JsonDocument.Parse(frame, Options);
#if NET6_0
        try
        {
            if (!HasUniqueProperties(document.RootElement))
            {
                throw new JsonException("Duplicate JSON properties are not permitted.");
            }
        }
        catch
        {
            document.Dispose();
            throw;
        }
#endif
        return document;
    }

    public static int GetPropertyCount(JsonElement element)
    {
#if NET6_0
        var count = 0;
        foreach (var property in element.EnumerateObject())
        {
            count++;
        }

        return count;
#else
        return element.GetPropertyCount();
#endif
    }

#if NET6_0
    private static bool HasUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name) || !HasUniqueProperties(property.Value))
                {
                    return false;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (!HasUniqueProperties(item))
                {
                    return false;
                }
            }
        }

        return true;
    }
#endif
}
