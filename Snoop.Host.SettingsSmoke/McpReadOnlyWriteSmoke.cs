namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using Snoop;
using Snoop.Next.Localization;

internal static partial class McpDashboardSmoke
{
    private static void VerifyReadOnlyPropertyWrites(
        AppChooser chooser, ItemsControl audit, AuditRequest owner, AuditRequest otherClient, Guid attachmentId, string rootHandle)
    {
        var selected = chooser.WindowInfos.CurrentItem;
        var before = ReadFixtureOpacity(owner, attachmentId, rootHandle);
        var callerId = Guid.NewGuid();
        var arguments = BuildOpacityWrite(attachmentId, rootHandle, callerId);

        var ownerReply = ReadCallWithoutPrompt(() => owner.SendSetProperty(arguments));
        var denied = RequireProbeReadError(ownerReply, "PERMISSION_DENIED", null, out var ownerId);
        var foreignReply = ReadCallWithoutPrompt(() => otherClient.SendSetProperty(arguments));
        var foreignDenied = RequireProbeReadError(foreignReply, "PERMISSION_DENIED", null, out var foreignId);
        Require(ownerId != callerId && foreignId != callerId && ownerId != foreignId,
            "each denied property write receives its own Host-generated correlation ID");
        Require(Equals(denied["retryable"], false) && Equals(foreignDenied["retryable"], false)
                && Equals(denied["message"], foreignDenied["message"]),
            "default read-only mode denies property writes uniformly for both paired clients");
        VerifyProbeReadAudit(audit, owner, ownerId, "Mcp.Audit.SetProperty", "Mcp.Audit.Denied");
        VerifyProbeReadAudit(audit, otherClient, foreignId, "Mcp.Audit.SetProperty", "Mcp.Audit.Denied");

        var after = ReadFixtureOpacity(owner, attachmentId, rootHandle);
        Require(SameProperty(before, after),
            "denied writes preserve the fixture's opacity, value source, writability, and binding");
        Require(ReferenceEquals(chooser.WindowInfos.CurrentItem, selected) && !chooser.IsAttaching,
            "denied property writes preserve the selected target");
    }

    private static void VerifyUnverifiedClientPolicy(
        AppChooser chooser, Window dashboard, string endpoint, Process target, AuditRequest owner, Guid attachmentId, string rootHandle)
    {
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var clients = Find<ListBox>(dashboard, "McpClientList");
        var revoke = Find<Button>(dashboard, "McpClientRevokeButton");
        var revokedClient = new AuditRequest(chooser, endpoint);
        clients.SelectedItem = revokedClient.ClientId;
        WaitFor(() => revoke.IsEnabled, "revocation for the test client without an active attachment");
        Click(revoke);
        WaitFor(() => !clients.Items.Contains(revokedClient.ClientId), "the separate test client's revocation");

        var selected = chooser.WindowInfos.CurrentItem;
        var before = ReadFixtureOpacity(owner, attachmentId, rootHandle);
        var calls = new (string Tool, string Arguments)[]
        {
            ("get_properties", new JavaScriptSerializer().Serialize(new
            {
                attachmentId = attachmentId.ToString("D"),
                elementHandle = rootHandle,
                filter = "Opacity",
            })),
            ("request_attach", AuditRequest.BuildAttachArguments(target.Id, target.StartTime.ToUniversalTime(), Guid.NewGuid())),
            ("set_property", BuildOpacityWrite(attachmentId, rootHandle, Guid.NewGuid())),
        };
        foreach (var (tool, arguments) in calls)
        {
            VerifyUnverifiedDenial(audit, () => owner.SendUnauthenticatedCall(tool, arguments, revoked: false));
            VerifyUnverifiedDenial(audit, () => revokedClient.SendUnauthenticatedCall(tool, arguments, revoked: true));
        }

        var after = ReadFixtureOpacity(owner, attachmentId, rootHandle);
        Require(ReferenceEquals(chooser.WindowInfos.CurrentItem, selected) && !chooser.IsAttaching && SameProperty(before, after),
            "unknown and revoked requests preserve the selected target, the bound value, and its metadata");
    }

    private static bool SameProperty(IDictionary<string, object> before, IDictionary<string, object> after)
        => before.Count == after.Count && before.All(entry => after.TryGetValue(entry.Key, out var value) && Equals(entry.Value, value));

    private static string BuildOpacityWrite(Guid attachmentId, string elementHandle, Guid callerId, double proposedValue = 0.25)
        => BuildPropertyWrite(attachmentId, elementHandle, callerId, "Opacity", "double", proposedValue);

    private static string BuildPropertyWrite(
        Guid attachmentId, string elementHandle, Guid callerId, string property, string valueType, object proposedValue,
        string mode = "overwrite_local")
        => new JavaScriptSerializer().Serialize(new
        {
            attachmentId = attachmentId.ToString("D"),
            elementHandle,
            property,
            value = new { type = valueType, value = proposedValue },
            mode,
            requestId = callerId.ToString("N"),
        });

    private static string ReadCallWithoutPrompt(Func<string> send)
    {
        var windows = Application.Current.Windows.Cast<Window>().Where(window => window.IsVisible).ToArray();
        var response = Task.Run(send);
        WaitFor(() => response.IsCompleted || HasNewVisibleWindow(), "the MCP response without another permission prompt");
        Require(!HasNewVisibleWindow(), "the MCP request never opens a permission prompt");
        return response.GetAwaiter().GetResult();

        bool HasNewVisibleWindow()
            => Application.Current.Windows.Cast<Window>().Any(window => window.IsVisible && !windows.Contains(window));
    }

    private static void VerifyUnverifiedDenial(ItemsControl audit, Func<string> send)
    {
        var previousDenials = new HashSet<string>(ReadUnverifiedDenials(audit), StringComparer.Ordinal);
        ReadCallWithoutPrompt(send);
        WaitFor(() => ReadUnverifiedDenials(audit).Any(id => !previousDenials.Contains(id)),
            "an unverified request denial in the audit list");
        var newDenials = ReadUnverifiedDenials(audit).Where(id => !previousDenials.Contains(id)).ToArray();
        Require(newDenials.Length == 1 && Guid.TryParse(newDenials[0], out var requestId) && requestId != Guid.Empty,
            "each unauthenticated attempt has one fresh unverified audit correlation");
    }

    private static IEnumerable<string> ReadUnverifiedDenials(ItemsControl audit)
    {
        var text = LocalizationManager.Default;
        return audit.Items.Cast<object>()
                    .Where(row => ReadAuditCell(row, "Action") == text["Mcp.Audit.Request"]
                                  && ReadAuditCell(row, "Outcome") == text["Mcp.Audit.Denied"]
                                  && ReadAuditCell(row, "ClientId") == text["Mcp.Audit.UnverifiedClient"])
                    .Select(row => ReadAuditCell(row, "RequestId"));
    }
}
