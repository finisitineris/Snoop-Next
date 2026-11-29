namespace Snoop;

using System;
using System.Text.Json;
using ModelContextProtocol.Protocol;

internal sealed record McpToolError(string Code, string Message, bool Retryable);

internal static class McpToolResult
{
    public static CallToolResult Create(Guid requestId, object? data, McpToolError? error, Guid? attachmentId = null)
    {
        var output = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = "1.0",
            requestId = requestId.ToString("N"),
            attachmentId = attachmentId?.ToString("D"),
            ok = error is null,
            data,
            error,
        }, JsonSerializerOptions.Web);
        return new CallToolResult
        {
            IsError = error is not null,
            StructuredContent = output,
            Content = new[] { new TextContentBlock { Text = output.GetRawText() } },
        };
    }
}
