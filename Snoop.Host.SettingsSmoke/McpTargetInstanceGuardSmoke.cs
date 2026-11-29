namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.Windows.Controls;

internal static partial class McpDashboardSmoke
{
    private static void VerifyRetiredCreationTimeRejected(
        AppChooser chooser, ItemsControl audit, Process replacement, string replacementTitle, AuditRequest owner,
        DateTime retiredProcessStartUtc)
    {
        Require(!replacement.HasExited && replacement.StartTime.ToUniversalTime() != retiredProcessStartUtc,
            "the replacement is live with a different process start time");
        var callerId = Guid.NewGuid();
        var response = ReadCallWithoutPrompt(() => owner.SendAttachConsent(replacement.Id, retiredProcessStartUtc, callerId));
        var error = RequireProbeReadError(response, "TARGET_EXITED", null, out var requestId);
        Require(requestId != callerId && Equals(error["retryable"], false),
            "the live PID with a retired creation time receives a correlated, terminal refusal");
        VerifyConsentAudit(audit, owner, requestId, "Mcp.Audit.TargetExited");
        Require(FindConsentWindow(chooser) is null && !replacement.HasExited
                && !HasPackagedInspector(replacement.Id, replacementTitle),
            "a mismatched process instance is refused before any review or Inspector launch");
        Console.WriteLine("MCP packaged smoke: a live replacement PID paired with the old creation time was refused before approval.");
    }

    private static void VerifyRetiredWriteGrantRejected(
        AppChooser chooser, ItemsControl audit, Process replacement, string replacementTitle, AuditRequest owner,
        Guid replacementId, string retiredGrantHandle)
    {
        const string proposedContent = "Cancel after target restart";
        var replacementWindow = FindOwnedAutomationWindow(replacement, replacementTitle);
        var staleArguments = BuildButtonContentWrite(replacementId, retiredGrantHandle, Guid.NewGuid(), proposedContent);
        var stale = ReadCallWithoutPrompt(() => owner.SendSetProperty(staleArguments));
        var error = RequireProbeReadError(stale, "STALE_HANDLE", null, out var staleId);
        Require(Equals(error["retryable"], false), "the old grant's handle is terminally stale on the new attachment");
        VerifyProbeReadAudit(audit, owner, staleId, SetPropertyAuditAction, "Mcp.Audit.StaleHandle");
        WaitForFixtureButtonContent(replacement, replacementWindow, CancelButtonName, OriginalCancelContent);

        var cancelNode = FindFixtureButtonNode(owner, replacementId, CancelButtonName);
        Require(ReadNodeHandle(cancelNode) != retiredGrantHandle, "the same named button has an independent handle");
        var review = BeginButtonContentReview(chooser, replacement, owner, replacementId, cancelNode,
            OriginalCancelContent, proposedContent);
        DenyButtonContentReview(review, owner, audit);
        WaitForFixtureButtonContent(replacement, replacementWindow, CancelButtonName, OriginalCancelContent);
        Console.WriteLine("MCP packaged smoke: a retired grant's handle was stale and the replacement CancelButton required fresh approval.");
    }
}
