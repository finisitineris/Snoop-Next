namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Controls;
using Snoop.Next.Localization;

internal static partial class McpDashboardSmoke
{
    private static IDictionary<string, object> VerifyPackagedVisualTree(
        Guid attachmentId, AuditRequest owner, AuditRequest otherClient, ItemsControl audit, out IDictionary<string, object> child)
    {
        var first = RequireVisualTreePage(ReadVisualTree(owner, attachmentId, 1, 1), attachmentId, out var firstRequest);
        var root = ReadSingleVisualNode(first);
        var rootHandle = ReadNodeHandle(root);
        Require(Equals(root["type"], "System.Windows.Window") && root["parentHandle"] is null
                && root["childCount"] is int childCount && childCount > 0 && Equals(root["hasMoreChildren"], true),
            "the first visual-tree page contains the approved WPF Window and indicates its uncaptured children");
        Require(Equals(first["partial"], true), "the first page indicates more visual-tree data");
        var cursor = first["nextCursor"] as string;
        if (cursor is null || cursor.Length == 0)
        {
            throw new InvalidOperationException("The first visual-tree page must return a cursor.");
        }

        var rejected = RequireProbeReadError(ReadVisualTree(otherClient, attachmentId, 1, 1, cursor: cursor),
            "TARGET_NOT_ATTACHED", null, out var rejectedRequest);
        var unknown = RequireProbeReadError(ReadVisualTree(otherClient, Guid.NewGuid(), 1, 1, cursor: cursor),
            "TARGET_NOT_ATTACHED", null, out _);
        Require(Equals(rejected["message"], unknown["message"]) && Equals(rejected["retryable"], unknown["retryable"]),
            "the tool treats another client's attachment like an unknown attachment");

        var next = RequireVisualTreePage(ReadVisualTree(owner, attachmentId, 1, 1, cursor: cursor), attachmentId, out _);
        child = ReadSingleVisualNode(next);
        var childHandle = ReadNodeHandle(child);
        Require(childHandle != rootHandle && Equals(child["parentHandle"], rootHandle),
            "the owner can resume its undisturbed cursor and read a child of the approved Window");
        RequireProbeReadError(ReadVisualTree(owner, attachmentId, 1, 1, cursor: cursor),
            "STALE_HANDLE", attachmentId, out var replayRequest);

        var scoped = RequireVisualTreePage(ReadVisualTree(owner, attachmentId, 0, 1, root: childHandle), attachmentId, out _);
        var scopedRoot = ReadSingleVisualNode(scoped);
        Require(ReadNodeHandle(scopedRoot) == childHandle && scopedRoot["parentHandle"] is null
                && Equals(scopedRoot["type"], child["type"]) && scoped["nextCursor"] is null,
            "a subtree read starts at the requested visual without exposing its ancestors");
        RequireProbeReadError(ReadVisualTree(owner, attachmentId, 0, 1, root: Guid.NewGuid().ToString("N")),
            "STALE_HANDLE", attachmentId, out _);

        VerifyProbeReadAudit(audit, owner, firstRequest, "Mcp.Audit.GetVisualTree", "Mcp.Audit.Succeeded");
        VerifyProbeReadAudit(audit, otherClient, rejectedRequest, "Mcp.Audit.GetVisualTree", "Mcp.Audit.TargetNotAttached");
        VerifyProbeReadAudit(audit, owner, replayRequest, "Mcp.Audit.GetVisualTree", "Mcp.Audit.StaleHandle");
        return root;
    }

    private static string ReadVisualTree(AuditRequest client, Guid attachmentId, int depth, int pageSize,
        string? root = null, string? cursor = null)
    {
        var arguments = new JavaScriptSerializer().Serialize(new
        {
            attachmentId = attachmentId.ToString("D"),
            depth,
            pageSize,
            root,
            cursor,
        });
        return ReadConsentResult(Task.Run(() => client.SendVisualTree(arguments)));
    }

    private static IDictionary<string, object> RequireVisualTreePage(string response, Guid attachmentId, out Guid requestId)
    {
        var result = ReadPackagedToolResult(response);
        requestId = AuditRequest.ReadCorrelation(response);
        if (!Equals(result["ok"], true) || result["error"] is not null
            || !Equals(result["attachmentId"], attachmentId.ToString("D"))
            || result["data"] is not IDictionary<string, object> data
            || data.Count != 4
            || !data.ContainsKey("items") || !data.ContainsKey("nextCursor")
            || data["partial"] is not bool || data["capturedUtc"] is not string capturedUtc
            || !DateTimeOffset.TryParse(capturedUtc, CultureInfo.InvariantCulture, DateTimeStyles.None, out var captured)
            || captured.Offset != TimeSpan.Zero)
        {
            throw new InvalidOperationException("Expected a correlated, bounded visual-tree page for the approved attachment.");
        }

        return data;
    }

    private static IDictionary<string, object> RequireProbeReadError(
        string response, string code, Guid? attachmentId, out Guid requestId)
    {
        var result = ReadPackagedToolResult(response);
        requestId = AuditRequest.ReadCorrelation(response);
        if (!Equals(result["ok"], false) || result["data"] is not null
            || !Equals(result["attachmentId"], attachmentId?.ToString("D"))
            || result["error"] is not IDictionary<string, object> error || !Equals(error["code"], code))
        {
            throw new InvalidOperationException("Expected the correlated Probe read failure " + code + ".");
        }

        return error;
    }

    private static IDictionary<string, object> ReadSingleVisualNode(IDictionary<string, object> page)
    {
        if (page["items"] is not IEnumerable items)
        {
            throw new InvalidOperationException("Expected a visual-tree item list.");
        }

        var nodes = items.Cast<object>().ToArray();
        if (nodes.Length != 1 || nodes[0] is not IDictionary<string, object> node
            || node.Count != 6 || !node.ContainsKey("handle") || !node.ContainsKey("parentHandle")
            || !node.ContainsKey("type") || !node.ContainsKey("name") || !node.ContainsKey("childCount")
            || !node.ContainsKey("hasMoreChildren"))
        {
            throw new InvalidOperationException("Expected one bounded visual-tree node with only the public node fields.");
        }

        return node;
    }

    private static string ReadNodeHandle(IDictionary<string, object> node)
        => node["handle"] is string { Length: > 0 } handle
            ? handle
            : throw new InvalidOperationException("Expected an opaque visual-tree handle.");

    private static void VerifyProbeReadAudit(
        ItemsControl audit, AuditRequest client, Guid requestId, string actionKey, string outcomeKey)
    {
        var text = LocalizationManager.Default;
        WaitFor(() => audit.Items.Cast<object>().Any(row =>
            ReadAuditCell(row, "RequestId") == requestId.ToString("D")
            && ReadAuditCell(row, "ClientId") == client.ClientId.ToString("D")
            && ReadAuditCell(row, "Action") == text[actionKey]
            && ReadAuditCell(row, "Outcome") == text[outcomeKey]), "a correlated Probe read audit row for " + outcomeKey);
    }
}
