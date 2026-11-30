namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Controls;

internal static partial class McpDashboardSmoke
{
    private static IDictionary<string, object> VerifyPackagedElementInspection(
        Guid attachmentId, AuditRequest owner, AuditRequest otherClient, ItemsControl audit,
        IDictionary<string, object> root, IDictionary<string, object> child, string privateWindowTitle)
    {
        var rootHandle = ReadNodeHandle(root);
        var rootReply = ReadElementInspection(owner, attachmentId, rootHandle);
        var rootSummary = RequireElementSummary(rootReply, attachmentId, root, out var rootRequest);
        VerifyElementPath(rootSummary, root);
        var rootBounds = RequireElementBounds(rootSummary["bounds"]);
        Require(ReadFiniteCoordinate(rootBounds["x"]) == 0 && ReadFiniteCoordinate(rootBounds["y"]) == 0
                && ReadFiniteCoordinate(rootBounds["width"]) > 0 && ReadFiniteCoordinate(rootBounds["height"]) > 0,
            "the approved Window has positive bounds at the origin of its own coordinate space");

        var childReply = ReadElementInspection(owner, attachmentId, ReadNodeHandle(child));
        var childSummary = RequireElementSummary(childReply, attachmentId, child, out _);
        VerifyElementPath(childSummary, root, child);
        if (childSummary["bounds"] is { } childBounds)
        {
            _ = RequireElementBounds(childBounds);
        }

        Require(!rootReply.Contains(privateWindowTitle) && !childReply.Contains(privateWindowTitle),
            "element inspection does not expose the fixture's window title");

        var rejected = RequireProbeReadError(ReadElementInspection(otherClient, attachmentId, rootHandle),
            "TARGET_NOT_ATTACHED", null, out var rejectedRequest);
        RequireProbeReadError(ReadElementInspection(owner, attachmentId, Guid.NewGuid().ToString("N")),
            "STALE_HANDLE", attachmentId, out var staleRequest);
        VerifyProbeReadAudit(audit, owner, rootRequest, "Mcp.Audit.InspectElement", "Mcp.Audit.Succeeded");
        VerifyProbeReadAudit(audit, otherClient, rejectedRequest, "Mcp.Audit.InspectElement", "Mcp.Audit.TargetNotAttached");
        VerifyProbeReadAudit(audit, owner, staleRequest, "Mcp.Audit.InspectElement", "Mcp.Audit.StaleHandle");
        return rejected;
    }

    private static string ReadElementInspection(AuditRequest client, Guid attachmentId, string elementHandle)
    {
        var arguments = new JavaScriptSerializer().Serialize(new { attachmentId = attachmentId.ToString("D"), elementHandle });
        return ReadConsentResult(Task.Run(() => client.SendInspectElement(arguments)));
    }

    private static IDictionary<string, object> RequireElementSummary(
        string response, Guid attachmentId, IDictionary<string, object> node, out Guid requestId)
    {
        var result = ReadPackagedToolResult(response);
        requestId = AuditRequest.ReadCorrelation(response);
        if (!Equals(result["ok"], true) || result["error"] is not null
            || !Equals(result["attachmentId"], attachmentId.ToString("D"))
            || result["data"] is not IDictionary<string, object> summary || summary.Count != 7
            || !Equals(summary["elementHandle"], ReadNodeHandle(node))
            || !Equals(summary["type"], node["type"]) || !Equals(summary["name"], node["name"])
            || !summary.ContainsKey("bounds") || !summary.ContainsKey("path") || !Equals(summary["pathPartial"], false)
            || summary["capabilities"] is not IEnumerable capabilities
            || !capabilities.Cast<object>().SequenceEqual(new object[] { "visual_tree" }))
        {
            throw new InvalidOperationException("Expected only the public element summary for the approved handle.");
        }

        return summary;
    }

    private static void VerifyElementPath(IDictionary<string, object> summary, params IDictionary<string, object>[] expectedNodes)
    {
        Require(summary["path"] is IEnumerable, "an element path within the approved Window");
        var segments = ((IEnumerable)summary["path"]).Cast<object>().ToArray();
        Require(segments.Length == expectedNodes.Length, "the element path starts at the approved Window");
        for (var index = 0; index < segments.Length; index++)
        {
            Require(segments[index] is IDictionary<string, object> segment && segment.Count == 2
                    && Equals(segment["type"], expectedNodes[index]["type"]) && Equals(segment["name"], expectedNodes[index]["name"]),
                "each path segment contains only the visual's type and name in root-to-element order");
        }
    }

    private static IDictionary<string, object> RequireElementBounds(object? value)
    {
        if (value is not IDictionary<string, object> bounds || bounds.Count != 4
            || !bounds.ContainsKey("x") || !bounds.ContainsKey("y")
            || !bounds.ContainsKey("width") || !bounds.ContainsKey("height"))
        {
            throw new InvalidOperationException("Expected a finite four-coordinate element bounds object.");
        }

        _ = ReadFiniteCoordinate(bounds["x"]);
        _ = ReadFiniteCoordinate(bounds["y"]);
        Require(ReadFiniteCoordinate(bounds["width"]) >= 0 && ReadFiniteCoordinate(bounds["height"]) >= 0,
            "the element bounds have nonnegative extents");
        return bounds;
    }

    private static double ReadFiniteCoordinate(object value)
    {
        Require(value is int or long or decimal or double, "a numeric element bounds coordinate");
        var coordinate = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        Require(!double.IsNaN(coordinate) && !double.IsInfinity(coordinate), "a finite element bounds coordinate");
        return coordinate;
    }
}
