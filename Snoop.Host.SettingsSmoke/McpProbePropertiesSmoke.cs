namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Controls;

internal static partial class McpDashboardSmoke
{
    private static IDictionary<string, object> VerifyPackagedPropertyQuery(
        Guid attachmentId, AuditRequest owner, AuditRequest otherClient, ItemsControl audit, string rootHandle, string privateWindowTitle)
    {
        var limitedReply = ReadProperties(owner, attachmentId, rootHandle, "wIdTh", pageSize: 1);
        var limited = RequirePropertyPage(limitedReply, attachmentId, rootHandle, out var limitRequest, out var partial);
        Require(partial && limited.Length == 1 && Equals(limited[0]["name"], "ActualWidth")
                        && Equals(limited[0]["isWritable"], false) && ReadFiniteCoordinate(limited[0]["value"]) > 0,
            "property filtering, ordinal ordering, page limit, and read-only metadata");

        var widthReply = ReadProperties(owner, attachmentId, rootHandle, "wIdTh");
        var widthItems = RequirePropertyPage(widthReply, attachmentId, rootHandle, out _, out var widthPartial);
        var widthNames = widthItems.Select(item => (string)item["name"]).ToArray();
        Require(!widthPartial && widthNames.SequenceEqual(widthNames.OrderBy(name => name, StringComparer.Ordinal))
                              && widthNames.All(name => name.IndexOf("width", StringComparison.OrdinalIgnoreCase) >= 0),
            "the default page includes all width matches in ordinal order");
        var width = widthItems.Single(item => Equals(item["name"], "Width"));
        Require(ReadFiniteCoordinate(width["value"]) == 240 && Equals(width["valueSource"], "Local")
                && Equals(width["isWritable"], true) && Equals(width["isDataBound"], false),
            "the fixed fixture width is returned with local writable metadata");

        var opacity = ReadFixtureOpacity(owner, attachmentId, rootHandle);
        Require(ReadFiniteCoordinate(opacity["value"]) == 0.75 && Equals(opacity["valueSource"], "Local")
                && Equals(opacity["isWritable"], true) && Equals(opacity["isDataBound"], true),
            "the fixture opacity returns its one-way binding metadata");

        var allReply = ReadProperties(owner, attachmentId, rootHandle, pageSize: 32);
        var all = RequirePropertyPage(allReply, attachmentId, rootHandle, out _, out _);
        Require(!allReply.Contains(privateWindowTitle) && !all.Any(item => item["name"] is "Title" or "Text" or "Content" or "Tag" or "DataContext"),
            "the property page excludes application content and the fixture's private window title");
        var empty = RequirePropertyPage(ReadProperties(owner, attachmentId, rootHandle, "Title"),
            attachmentId, rootHandle, out _, out var emptyPartial);
        Require(empty.Length == 0 && !emptyPartial, "a filtered property outside the allowlist produces an empty page");

        var rejected = RequireProbeReadError(ReadProperties(otherClient, attachmentId, rootHandle),
            "TARGET_NOT_ATTACHED", null, out var rejectedRequest);
        RequireProbeReadError(ReadProperties(owner, attachmentId, Guid.NewGuid().ToString("N")),
            "STALE_HANDLE", attachmentId, out var staleRequest);
        VerifyProbeReadAudit(audit, owner, limitRequest, "Mcp.Audit.GetProperties", "Mcp.Audit.Succeeded");
        VerifyProbeReadAudit(audit, otherClient, rejectedRequest, "Mcp.Audit.GetProperties", "Mcp.Audit.TargetNotAttached");
        VerifyProbeReadAudit(audit, owner, staleRequest, "Mcp.Audit.GetProperties", "Mcp.Audit.StaleHandle");
        return rejected;
    }

    private static IDictionary<string, object> ReadFixtureOpacity(AuditRequest owner, Guid attachmentId, string rootHandle)
    {
        var reply = ReadProperties(owner, attachmentId, rootHandle, "Opacity");
        var items = RequirePropertyPage(reply, attachmentId, rootHandle, out _, out var partial);
        Require(!partial && items.Length == 1 && Equals(items[0]["name"], "Opacity"), "the fixture's opacity property");
        return items[0];
    }

    private static string ReadProperties(AuditRequest client, Guid attachmentId, string elementHandle, string? filter = null, int? pageSize = null)
    {
        var input = new Dictionary<string, object>
        {
            ["attachmentId"] = attachmentId.ToString("D"),
            ["elementHandle"] = elementHandle,
        };
        if (filter is not null)
        {
            input.Add("filter", filter);
        }

        if (pageSize is { } size)
        {
            input.Add("pageSize", size);
        }

        var arguments = new JavaScriptSerializer().Serialize(input);
        return ReadConsentResult(Task.Run(() => client.SendProperties(arguments)));
    }

    private static IDictionary<string, object>[] RequirePropertyPage(
        string response, Guid attachmentId, string elementHandle, out Guid requestId, out bool partial)
    {
        var result = ReadPackagedToolResult(response);
        requestId = AuditRequest.ReadCorrelation(response);
        if (!Equals(result["ok"], true) || result["error"] is not null
            || !Equals(result["attachmentId"], attachmentId.ToString("D"))
            || result["data"] is not IDictionary<string, object> page || page.Count != 3
            || !Equals(page["elementHandle"], elementHandle) || page["items"] is not IEnumerable entries
            || page["partial"] is not bool hasMore)
        {
            throw new InvalidOperationException("Expected only the public property page for the approved handle.");
        }

        partial = hasMore;
        var items = entries.Cast<IDictionary<string, object>>().ToArray();
        Require(items.All(item => item.Count == 5 && item["name"] is string && item["valueSource"] is string
                                  && item["value"] is null or bool or string or int or long or decimal or double
                                  && item["isWritable"] is bool && item["isDataBound"] is bool),
            "property entries contain only scalar values and public metadata");
        return items;
    }
}
