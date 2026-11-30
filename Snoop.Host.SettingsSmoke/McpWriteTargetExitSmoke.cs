namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

internal static partial class McpDashboardSmoke
{
    private const string InterruptedSaveContent = "Save after target exit";
    private const string GrantedCancelContent = "Cancel under retiring grant";

    private static (Guid AttachmentId, DateTime StartedUtc, string GrantedHandle, string PendingHandle, object Request)
        VerifyPendingWriteOnTargetExit(
        AppChooser chooser, Window dashboard, Process target, string targetTitle, AuditRequest owner, Guid attachmentId)
    {
        var toggle = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var retiredRow = VerifyLauncherTracksAttachedTarget(chooser, target, targetTitle);
        var targetSearch = chooser.TargetSearch;
        var startedUtc = target.StartTime.ToUniversalTime();
        var targetWindow = FindOwnedAutomationWindow(target, targetTitle);
        SetWriteRequests(toggle, enabled: true);

        var grantedNode = FindFixtureButtonNode(owner, attachmentId, CancelButtonName);
        var grantedHandle = ReadNodeHandle(grantedNode);
        var grantReview = BeginButtonContentReview(chooser, target, owner, attachmentId, grantedNode,
            OriginalCancelContent, GrantedCancelContent);
        ApproveSessionButtonContent(grantReview, owner, audit, Find<Button>(dashboard, "McpRevokeWriteGrantButton"),
            Find<TextBlock>(dashboard, "McpWriteGrantStatus"), attachmentId, grantedHandle,
            OriginalCancelContent, GrantedCancelContent);
        WaitForFixtureButtonContent(target, targetWindow, CancelButtonName, GrantedCancelContent);

        var node = FindFixtureButtonNode(owner, attachmentId, SaveButtonName);
        var handle = ReadNodeHandle(node);
        var pending = BeginButtonContentReview(chooser, target, owner, attachmentId, node,
            OriginalSaveContent, InterruptedSaveContent);
        var approval = CaptureWriteConsentRequest(pending.Prompt);
        Require(Find<Button>(pending.Prompt, "McpWriteApproveOnceButton").IsEnabled,
            "the exiting fixture has an approvable literal write pending");
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, OriginalSaveContent);

        target.Kill();
        WaitFor(() => target.HasExited && pending.Response.IsCompleted && !pending.Prompt.IsVisible
                      && !ProbePipeExists(attachmentId),
            "target exit to retire its Probe and dismiss the pending write review", TimeSpan.FromSeconds(10));
        VerifyWriteConsentError(pending.Response, "TARGET_EXITED", pending.RequestId);
        VerifyProbeReadAudit(audit, owner, pending.RequestId, SetPropertyAuditAction, "Mcp.Audit.TargetExited");
        VerifyLateWriteConsentRejected(chooser, approval);
        VerifyLauncherAfterTargetExit(chooser, dashboard, retiredRow, targetSearch, owner);

        var retiredGrantArguments = BuildButtonContentWrite(attachmentId, grantedHandle, Guid.NewGuid(), OriginalCancelContent);
        RequireProbeReadError(ReadCallWithoutPrompt(() => owner.SendSetProperty(retiredGrantArguments)),
            "TARGET_NOT_ATTACHED", null, out var retiredGrantId);
        VerifyProbeReadAudit(audit, owner, retiredGrantId, SetPropertyAuditAction, "Mcp.Audit.TargetNotAttached");

        var retiredArguments = BuildButtonContentWrite(attachmentId, handle, Guid.NewGuid(), InterruptedSaveContent);
        RequireProbeReadError(ReadCallWithoutPrompt(() => owner.SendSetProperty(retiredArguments)),
            "TARGET_NOT_ATTACHED", null, out var retiredId);
        VerifyProbeReadAudit(audit, owner, retiredId, SetPropertyAuditAction, "Mcp.Audit.TargetNotAttached");
        return (attachmentId, startedUtc, grantedHandle, handle, approval);
    }

    private static Guid VerifyReplacementAfterPendingWriteTargetExit(
        AppChooser chooser, Window dashboard, Process replacement, string replacementTitle, AuditRequest owner,
        (Guid AttachmentId, DateTime StartedUtc, string GrantedHandle, string PendingHandle, object Request) retired,
        string[] expectedCapabilities)
    {
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        WaitFor(() => HasWindow(replacement), "the newly launched, test-owned replacement window");
        VerifyRetiredCreationTimeRejected(chooser, audit, replacement, replacementTitle, owner, retired.StartedUtc);
        var pending = BeginConsent(owner, replacement, out var callerId);
        var prompt = WaitForConsentWindow(chooser, pending);
        var approvedId = VerifyConsentWindow(prompt, owner, replacement, callerId);
        Click(Find<Button>(prompt, "McpAttachApproveButton"));
        var replacementId = VerifyAttachedProbe(ReadConsentResult(pending), replacement.Id,
            replacement.StartTime.ToUniversalTime(), approvedId, expectedCapabilities);
        VerifyConsentAudit(audit, owner, approvedId, "Mcp.Audit.Attached");
        Require(replacementId != retired.AttachmentId, "the replacement has a distinct attachment ID");
        WaitFor(() => ProbePipeExists(replacementId) && HasPackagedInspector(replacement.Id, replacementTitle)
                      && !chooser.IsAttaching,
            "the replacement Inspector and Probe");

        var staleArguments = BuildButtonContentWrite(replacementId, retired.PendingHandle, Guid.NewGuid(), InterruptedSaveContent);
        RequireProbeReadError(ReadCallWithoutPrompt(() => owner.SendSetProperty(staleArguments)),
            "STALE_HANDLE", null, out var staleId);
        VerifyProbeReadAudit(audit, owner, staleId, SetPropertyAuditAction, "Mcp.Audit.StaleHandle");

        var node = FindFixtureButtonNode(owner, replacementId, SaveButtonName);
        var replacementReview = BeginButtonContentReview(chooser, replacement, owner, replacementId, node,
            OriginalSaveContent, InterruptedSaveContent);
        VerifyLateWriteConsentRejected(chooser, retired.Request);
        Require(ReferenceEquals(FindWriteConsent(chooser), replacementReview.Prompt) && !replacementReview.Response.IsCompleted,
            "the retired approval leaves the replacement's independent review pending");
        DenyButtonContentReview(replacementReview, owner, audit);
        WaitForFixtureButtonContent(replacement, FindOwnedAutomationWindow(replacement, replacementTitle), SaveButtonName,
            OriginalSaveContent);
        VerifyRetiredWriteGrantRejected(chooser, audit, replacement, replacementTitle, owner, replacementId, retired.GrantedHandle);
        SetWriteRequests(Find<CheckBox>(dashboard, "McpAllowWriteRequests"), enabled: false);
        Console.WriteLine("MCP packaged smoke: target exit cancelled its pending write and stale approval and handles left the replacement unchanged.");
        return replacementId;
    }
}
