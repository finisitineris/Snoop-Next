namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections;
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
    private const string ScrollIntoView = "scroll_into_view";
    private const string ElementActionAudit = "Mcp.Audit.InvokeElement";

    private static void VerifyCrossToolWriteScope(
        AppChooser chooser, Window dashboard, string endpoint, string fixtureFramework, string[] expectedCapabilities)
    {
        var title = $"Snoop scroll action fixture {Guid.NewGuid():N}";
        using var target = StartPackagedProbeFixture(fixtureFramework, title, "--scroll-action");
        try
        {
            WaitFor(() => HasWindow(target), "the owned scroll action fixture");
            var targetWindow = FindOwnedAutomationWindow(target, title);
            WaitForScrollStatus(target, targetWindow, "0:top");
            var owner = new AuditRequest(chooser, endpoint);
            var attach = BeginConsent(owner, target, out var attachCallerId);
            var attachPrompt = WaitForConsentWindow(chooser, attach);
            var attachId = VerifyConsentWindow(attachPrompt, owner, target, attachCallerId);
            Click(Find<Button>(attachPrompt, "McpAttachApproveButton"));
            var attachment = VerifyAttachedProbe(ReadConsentResult(attach), target.Id, target.StartTime.ToUniversalTime(),
                attachId, expectedCapabilities);
            WaitFor(() => HasPackagedInspector(target.Id, title) && ProbePipeExists(attachment) && !chooser.IsAttaching,
                "the owned scroll fixture to have its approved Inspector and Probe");

            var button = FindScrollFixtureButton(owner, attachment);
            var handle = ReadNodeHandle(button);
            var audit = Find<ItemsControl>(dashboard, "McpAuditList");
            var toggle = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
            var revoke = Find<Button>(dashboard, "McpRevokeWriteGrantButton");
            var status = Find<TextBlock>(dashboard, "McpWriteGrantStatus");

            VerifyActionRejection(BuildElementAction(attachment, handle, Guid.NewGuid()), "PERMISSION_DENIED", "Mcp.Audit.Denied");
            SetWriteRequests(toggle, enabled: true);
            VerifyActionRejection(BuildElementAction(attachment, handle, Guid.NewGuid(), "arbitrary_action"), "INVALID_VALUE", "Mcp.Audit.InvalidValue");

            const string grantedContent = "Save after granting";
            var propertyCallerId = Guid.NewGuid();
            var write = Task.Run(() => owner.SendSetProperty(BuildButtonContentWrite(attachment, handle, propertyCallerId, grantedContent)));
            var writePrompt = WaitForWriteConsent(chooser, write);
            var writeId = VerifyButtonContentReview(writePrompt, owner, target, attachment, button, propertyCallerId,
                OriginalSaveContent, grantedContent);
            ApproveSessionButtonContent((write, writePrompt, writeId), owner, audit, revoke, status, attachment, handle,
                OriginalSaveContent, grantedContent);
            var originalGrant = status.Text;

            VerifyActionRejection(BuildElementAction(attachment, handle, propertyCallerId), "INVALID_VALUE", "Mcp.Audit.InvalidValue");
            DenyScrollAction();
            WaitForScrollStatus(target, targetWindow, "0:top");
            Require(revoke.IsEnabled && status.Text == originalGrant, "denying a scroll leaves the property grant intact");

            var callerId = Guid.NewGuid();
            var arguments = BuildElementAction(attachment, handle, callerId);
            var (pending, prompt, requestId) = BeginScrollAction(callerId);
            var actionLabel = Find<TextBlock>(prompt, "McpWriteAction");
            LocalizationManager.Default.SetLanguage("zh-CN");
            WaitFor(() => actionLabel.Text == "滚动到可见区域", "the open scroll review to update in Chinese");
            LocalizationManager.Default.SetLanguage("en-US");
            WaitForScrollStatus(target, targetWindow, "0:top");
            Click(Find<Button>(prompt, "McpWriteApproveOnceButton"));
            Require(VerifyScrollDispatch(ReadConsentResult(pending), attachment) == requestId,
                "the dispatched action matches the explicit once-only approval");
            VerifyProbeReadAudit(audit, owner, requestId, ElementActionAudit, "Mcp.Audit.Succeeded");
            WaitForScrollStatus(target, targetWindow, "1:scrolled");
            Console.WriteLine("MCP scroll smoke: fresh approval was required for the same button, client and attachment as the property grant.");

            var replayId = VerifyScrollDispatch(ReadCallWithoutPrompt(() => owner.SendInvokeElement(arguments)), attachment);
            Require(replayId != requestId && replayId != callerId, "the replay uses a new Host correlation ID");
            var conflict = BuildButtonContentWrite(attachment, handle, callerId, "Unexpected property edit");
            RequireProbeReadError(ReadCallWithoutPrompt(() => owner.SendSetProperty(conflict)), "INVALID_VALUE", null, out _);
            DenyScrollAction();
            WaitForScrollStatus(target, targetWindow, "1:scrolled");
            Require(revoke.IsEnabled && status.Text == originalGrant, "scroll approval does not replace or extend the property grant");

            const string laterContent = "Save after scrolling";
            var later = ReadCallWithoutPrompt(() => owner.SendSetProperty(
                BuildButtonContentWrite(attachment, handle, Guid.NewGuid(), laterContent)));
            VerifyButtonContentWriteResult(later, attachment, grantedContent, laterContent);
            WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, laterContent);
            WaitForScrollStatus(target, targetWindow, "1:scrolled");

            void VerifyActionRejection(string input, string error, string outcome)
            {
                var reply = ReadCallWithoutPrompt(() => owner.SendInvokeElement(input));
                RequireProbeReadError(reply, error, null, out var id);
                VerifyProbeReadAudit(audit, owner, id, ElementActionAudit, outcome);
            }

            (Task<string> Response, Window Prompt, Guid RequestId) BeginScrollAction(Guid id)
            {
                var response = Task.Run(() => owner.SendInvokeElement(BuildElementAction(attachment, handle, id)));
                var window = WaitForWriteConsent(chooser, response);
                var approvalId = VerifyWriteConsentIdentity(window, owner, target, attachment, button, id);
                var action = Find<TextBlock>(window, "McpWriteAction");
                var approve = Find<Button>(window, "McpWriteApproveOnceButton");
                var session = Find<Button>(window, "McpWriteApproveSessionButton");
                Require(action.IsVisible && action.Text == "Scroll into view" && approve.IsVisible && approve.IsEnabled
                        && !session.IsVisible && !session.IsEnabled,
                    "the separate consent shows the scroll action and offers only once approval");
                return (response, window, approvalId);
            }

            void DenyScrollAction()
            {
                var review = BeginScrollAction(Guid.NewGuid());
                Click(Find<Button>(review.Prompt, "McpWriteDenyButton"));
                VerifyWriteConsentError(review.Response, "PERMISSION_DENIED", review.RequestId);
                VerifyProbeReadAudit(audit, owner, review.RequestId, ElementActionAudit, "Mcp.Audit.Denied");
            }
        }
        finally
        {
            StopConsentFixture(target);
        }
    }

    private static string BuildElementAction(
        Guid attachment, string handle, Guid callerId, string action = ScrollIntoView)
        => new JavaScriptSerializer().Serialize(new
        {
            attachmentId = attachment.ToString("D"),
            elementHandle = handle,
            action,
            requestId = callerId.ToString("N"),
        });

    private static Guid VerifyScrollDispatch(string response, Guid attachment)
    {
        var result = ReadPackagedToolResult(response);
        Require(Equals(result["ok"], true) && result["error"] is null
                && Equals(result["attachmentId"], attachment.ToString("D"))
                && result["data"] is IDictionary<string, object> data && Equals(data["action"], ScrollIntoView)
                && Equals(data["dispatched"], true), "the tool reports the dispatch of the allowlisted scroll request");
        return AuditRequest.ReadCorrelation(response);
    }

    private static IDictionary<string, object> FindScrollFixtureButton(AuditRequest owner, Guid attachment)
    {
        var windowPage = RequireVisualTreePage(ReadVisualTree(owner, attachment, 6, 64), attachment, out _);
        var viewport = FindNamedNode(windowPage, "ScrollActionViewport");
        var viewportPage = RequireVisualTreePage(ReadVisualTree(owner, attachment, 6, 64, root: ReadNodeHandle(viewport)), attachment, out _);
        return FindNamedNode(viewportPage, SaveButtonName);

        static IDictionary<string, object> FindNamedNode(IDictionary<string, object> page, string name)
            => ((IEnumerable)page["items"]).OfType<IDictionary<string, object>>().Single(node => Equals(node["name"], name));
    }

    private static void WaitForScrollStatus(Process target, IntPtr window, string expected)
        => WaitForPackagedAutomation(() => FindAutomationControl(ReadOwnedAutomationWindow(target, window),
            "ScrollActionStatus")?.Current.Name == expected, "the owned viewport status " + expected);
}
