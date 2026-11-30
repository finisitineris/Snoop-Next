namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

internal static partial class McpDashboardSmoke
{
    private const string SetPropertyAuditAction = "Mcp.Audit.SetProperty";
    private const string CancelButtonName = "CancelButton";
    private const string OriginalCancelContent = "Cancel";
    private const string FirstSessionContent = "Saved with session";
    private const string SecondSessionContent = "Saved again";

    private static string VerifySessionPropertyWrite(
        AppChooser chooser, Window dashboard, Process target, string targetTitle, AuditRequest owner, AuditRequest otherClient,
        Guid attachmentId)
    {
        var toggle = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var clients = Find<ListBox>(dashboard, "McpClientList");
        var revoke = Find<Button>(dashboard, "McpRevokeWriteGrantButton");
        var grantStatus = Find<TextBlock>(dashboard, "McpWriteGrantStatus");
        var saveNode = FindFixtureButtonNode(owner, attachmentId, SaveButtonName);
        var saveHandle = ReadNodeHandle(saveNode);
        var cancelNode = FindFixtureButtonNode(owner, attachmentId, CancelButtonName);
        var targetWindow = FindOwnedAutomationWindow(target, targetTitle);
        var inspectorWindow = FindOwnedAutomationWindow(target, targetTitle + " — Snoop Next");
        SetWriteRequests(toggle, enabled: true);
        Require(!revoke.IsEnabled && !grantStatus.IsVisible, "write mode starts without a session grant");

        var first = BeginButtonContentReview(chooser, target, owner, attachmentId, saveNode,
            OriginalSaveContent, FirstSessionContent);
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, OriginalSaveContent);
        var firstId = ApproveSessionButtonContent(first, owner, audit, revoke, grantStatus, attachmentId, saveHandle,
            OriginalSaveContent, FirstSessionContent);
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, FirstSessionContent);

        VerifyInspectorAppearanceWhileAttached(target, inspectorWindow);
        VerifyLauncherLanguageWhileAttached(chooser, dashboard, owner, attachmentId, saveHandle, firstId);
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, FirstSessionContent);
        WaitForMcpRateLimitRefill();

        var secondCallerId = Guid.NewGuid();
        var secondArguments = BuildButtonContentWrite(attachmentId, saveHandle, secondCallerId, SecondSessionContent);
        var second = ReadCallWithoutPrompt(() => owner.SendSetProperty(secondArguments));
        var secondId = VerifyButtonContentWriteResult(second, attachmentId, FirstSessionContent, SecondSessionContent);
        Require(secondId != firstId && secondId != secondCallerId, "each granted write has a fresh Host correlation ID");
        VerifyProbeReadAudit(audit, owner, secondId, SetPropertyAuditAction, "Mcp.Audit.Succeeded");
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, SecondSessionContent);
        Console.WriteLine("MCP packaged smoke: appearance changes preserved the selected element, edit, and active authorization.");

        var foreignArguments = BuildButtonContentWrite(attachmentId, saveHandle, Guid.NewGuid(), "Foreign edit");
        var foreign = ReadCallWithoutPrompt(() => otherClient.SendSetProperty(foreignArguments));
        RequireProbeReadError(foreign, "TARGET_NOT_ATTACHED", null, out var foreignId);
        VerifyProbeReadAudit(audit, otherClient, foreignId, SetPropertyAuditAction, "Mcp.Audit.TargetNotAttached");

        DenyButtonContentReview(BeginButtonContentReview(chooser, target, owner, attachmentId, cancelNode,
            OriginalCancelContent, "Outside this grant"), owner, audit);
        WaitForFixtureButtonContent(target, targetWindow, CancelButtonName, OriginalCancelContent);
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, SecondSessionContent);

        InvokeOwnedInspectorUndo(target, inspectorWindow);
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, FirstSessionContent);
        InvokeOwnedInspectorUndo(target, inspectorWindow);
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, OriginalSaveContent);
        Console.WriteLine("MCP packaged smoke: approved session applied two distinct, audited edits on one element and Inspector Undo restored both.");

        WaitFor(() => revoke.IsEnabled, "the active session grant's revoke control");
        Click(revoke);
        WaitFor(() => !revoke.IsEnabled && !grantStatus.IsVisible, "explicit revocation to clear the session grant");
        Require(clients.Items.Contains(owner.ClientId) && ProbePipeExists(attachmentId),
            "revoking a write grant preserves the paired client and its Probe");
        var afterRevoke = BeginButtonContentReview(chooser, target, owner, attachmentId, saveNode,
            OriginalSaveContent, FirstSessionContent);
        ApproveSessionButtonContent(afterRevoke, owner, audit, revoke, grantStatus, attachmentId, saveHandle,
            OriginalSaveContent, FirstSessionContent);
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, FirstSessionContent);

        SetWriteRequests(toggle, enabled: false);
        WaitFor(() => !revoke.IsEnabled && !grantStatus.IsVisible, "read-only mode to clear the active session grant");
        var readOnlyArguments = BuildButtonContentWrite(attachmentId, saveHandle, Guid.NewGuid(), SecondSessionContent);
        RequireProbeReadError(ReadCallWithoutPrompt(() => owner.SendSetProperty(readOnlyArguments)),
            "PERMISSION_DENIED", null, out var readOnlyId);
        VerifyProbeReadAudit(audit, owner, readOnlyId, SetPropertyAuditAction, "Mcp.Audit.Denied");
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, FirstSessionContent);
        SetWriteRequests(toggle, enabled: true);
        var afterModeChange = BeginButtonContentReview(chooser, target, owner, attachmentId, saveNode,
            FirstSessionContent, SecondSessionContent);
        ApproveSessionButtonContent(afterModeChange, owner, audit, revoke, grantStatus, attachmentId, saveHandle,
            FirstSessionContent, SecondSessionContent);
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, SecondSessionContent);
        Console.WriteLine("MCP packaged smoke: grant isolation, explicit revocation and read-only mode each held.");
        return saveHandle;
    }

    private static Guid VerifySessionGrantTargetReplacement(
        AppChooser chooser, Window dashboard, Process replacement, string replacementTitle, AuditRequest owner,
        Guid oldAttachmentId, string oldHandle, string[] expectedCapabilities)
    {
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var revoke = Find<Button>(dashboard, "McpRevokeWriteGrantButton");
        var grantStatus = Find<TextBlock>(dashboard, "McpWriteGrantStatus");
        Require(revoke.IsEnabled && grantStatus.IsVisible, "the original attachment has an active write grant before replacement");
        var pending = BeginConsent(owner, replacement, out var callerId);
        var prompt = WaitForConsentWindow(chooser, pending);
        var approvedId = VerifyConsentWindow(prompt, owner, replacement, callerId);
        Click(Find<Button>(prompt, "McpAttachApproveButton"));
        var replacementId = VerifyAttachedProbe(ReadConsentResult(pending), replacement.Id,
            replacement.StartTime.ToUniversalTime(), approvedId, expectedCapabilities);
        VerifyConsentAudit(audit, owner, approvedId, "Mcp.Audit.Attached");
        WaitFor(() => replacementId != oldAttachmentId && !ProbePipeExists(oldAttachmentId) && ProbePipeExists(replacementId)
                      && HasPackagedInspector(replacement.Id, replacementTitle) && !chooser.IsAttaching,
            "the new Probe to replace the previously granted attachment");
        WaitFor(() => !revoke.IsEnabled && !grantStatus.IsVisible, "target replacement to clear the previous grant");

        var staleArguments = BuildButtonContentWrite(oldAttachmentId, oldHandle, Guid.NewGuid(), "Retired edit");
        var stale = ReadCallWithoutPrompt(() => owner.SendSetProperty(staleArguments));
        RequireProbeReadError(stale, "TARGET_NOT_ATTACHED", null, out var staleId);
        VerifyProbeReadAudit(audit, owner, staleId, SetPropertyAuditAction, "Mcp.Audit.TargetNotAttached");

        var replacementNode = FindFixtureButtonNode(owner, replacementId, SaveButtonName);
        DenyButtonContentReview(BeginButtonContentReview(chooser, replacement, owner, replacementId, replacementNode,
            OriginalSaveContent, FirstSessionContent), owner, audit);
        WaitForFixtureButtonContent(replacement, FindOwnedAutomationWindow(replacement, replacementTitle), SaveButtonName,
            OriginalSaveContent);
        SetWriteRequests(Find<CheckBox>(dashboard, "McpAllowWriteRequests"), enabled: false);
        Console.WriteLine("MCP packaged smoke: replacing the target retired the old Probe and required approval on the new one.");
        return replacementId;
    }

    private static (Task<string> Response, Window Prompt, Guid RequestId) BeginButtonContentReview(
        AppChooser chooser, Process target, AuditRequest owner, Guid attachmentId, IDictionary<string, object> node,
        string before, string after)
    {
        var callerId = Guid.NewGuid();
        var arguments = BuildButtonContentWrite(attachmentId, ReadNodeHandle(node), callerId, after);
        var response = Task.Run(() => owner.SendSetProperty(arguments));
        var prompt = WaitForWriteConsent(chooser, response);
        return (response, prompt, VerifyButtonContentReview(prompt, owner, target, attachmentId, node, callerId, before, after));
    }

    private static Guid ApproveSessionButtonContent(
        (Task<string> Response, Window Prompt, Guid RequestId) review, AuditRequest owner, ItemsControl audit,
        Button revoke, TextBlock status, Guid attachmentId, string handle, string before, string after)
    {
        var approve = Find<Button>(review.Prompt, "McpWriteApproveSessionButton");
        Require(approve.IsVisible && approve.IsEnabled, "an eligible literal edit offers scoped session approval");
        var approvalStartedUtc = DateTimeOffset.UtcNow;
        Click(approve);
        Require(VerifyButtonContentWriteResult(ReadConsentResult(review.Response), attachmentId, before, after) == review.RequestId,
            "session approval applies the reviewed first edit under its Host correlation ID");
        VerifyProbeReadAudit(audit, owner, review.RequestId, SetPropertyAuditAction, "Mcp.Audit.Succeeded");
        WaitFor(() => revoke.IsEnabled && status.IsVisible, "the Launcher to show the active write grant");
        Require(status.Text.Contains(owner.ClientId.ToString("D")) && status.Text.Contains(attachmentId.ToString("D"))
                && status.Text.Contains(handle),
            "the Launcher status identifies the grant's pairing, attachment and exact element");
        var expiry = Regex.Match(status.Text, @"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} UTC").Value;
        Require(DateTimeOffset.TryParseExact(expiry, "yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var expiresUtc)
                && expiresUtc > approvalStartedUtc && expiresUtc <= DateTimeOffset.UtcNow.AddMinutes(10),
            "the Launcher shows the grant's bounded UTC expiry");
        return review.RequestId;
    }

    private static void DenyButtonContentReview(
        (Task<string> Response, Window Prompt, Guid RequestId) review, AuditRequest owner, ItemsControl audit)
    {
        Click(Find<Button>(review.Prompt, "McpWriteDenyButton"));
        VerifyWriteConsentError(review.Response, "PERMISSION_DENIED", review.RequestId);
        VerifyProbeReadAudit(audit, owner, review.RequestId, SetPropertyAuditAction, "Mcp.Audit.Denied");
    }
}
