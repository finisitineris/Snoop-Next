namespace Snoop;

using System;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

internal sealed class SetPropertyTool
{
    public const string Name = "set_property";

    public static readonly Tool Definition = new()
    {
        Name = Name,
        Description = "Request a WPF property write. This Host runs in read-only mode and denies write requests.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            @"{""type"":""object"",""additionalProperties"":false,
               ""required"":[""attachmentId"",""elementHandle"",""property"",""value"",""mode"",""requestId""],
               ""properties"":{
                 ""attachmentId"":{""type"":""string"",""format"":""uuid""},
                 ""elementHandle"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_-]+$""},
                 ""property"":{""type"":""string"",""minLength"":1},
                 ""value"":{""type"":""object"",""additionalProperties"":false,""required"":[""type"",""value""],
                            ""properties"":{""type"":{""type"":""string"",""minLength"":1},""value"":{}}},
                 ""mode"":{""type"":""string"",""enum"":[""preserve_binding"",""overwrite_local""]},
                 ""requestId"":{""type"":""string"",""minLength"":1,""maxLength"":128,""pattern"":""^[A-Za-z0-9_.-]+$""}
               }}"),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = false,
            DestructiveHint = true,
            IdempotentHint = false,
            OpenWorldHint = false,
        },
    };

    private readonly McpAuditWriter audit;

    public SetPropertyTool(McpAuditWriter audit)
    {
        this.audit = audit;
    }

    public CallToolResult Call(RequestContext<CallToolRequestParams> context)
    {
        var requestId = Guid.NewGuid();
        if (context.User is not { } principal || McpClientRegistry.GetClientId(principal) is not { } clientId)
        {
            this.audit.Record(McpAuditAction.Request, McpAuditOutcome.Denied, requestId);
            return McpToolResult.Create(requestId, data: null,
                new McpToolError("UNAUTHENTICATED", "A paired client is required.", Retryable: false));
        }

        // Apply the default policy before reading arguments or contacting an attachment.
        this.audit.Record(McpAuditAction.SetProperty, McpAuditOutcome.Denied, requestId, clientId);
        return McpToolResult.Create(requestId, data: null,
            new McpToolError("PERMISSION_DENIED", "Property writes are disabled in read-only mode.", Retryable: false));
    }
}
