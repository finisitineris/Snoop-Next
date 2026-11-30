namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Snoop;

internal static partial class McpDashboardSmoke
{
    private static void VerifyWriteRequestConsent(
        AppChooser chooser, Window dashboard, string endpoint, Process target, AuditRequest owner, AuditRequest otherClient,
        Guid attachmentId, IDictionary<string, object> root)
    {
        const string writeAction = "Mcp.Audit.SetProperty";
        var toggle = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var rootHandle = ReadNodeHandle(root);
        var selected = chooser.WindowInfos.CurrentItem;
        var before = ReadFixtureOpacity(owner, attachmentId, rootHandle);
        Require(toggle.IsChecked == false, "write requests start disabled");
        SetWriteRequests(toggle, enabled: true);
        Console.WriteLine("MCP packaged smoke: write review mode enabled.");
        VerifyUnverifiedClientPolicy(chooser, dashboard, endpoint, target, owner, attachmentId, rootHandle);

        var foreign = ReadCallWithoutPrompt(() => otherClient.SendSetProperty(BuildOpacityWrite(attachmentId, rootHandle, Guid.NewGuid())));
        RequireProbeReadError(foreign, "TARGET_NOT_ATTACHED", null, out var foreignId);
        VerifyProbeReadAudit(audit, otherClient, foreignId, writeAction, "Mcp.Audit.TargetNotAttached");

        var pending = BeginWriteReview(owner, attachmentId, rootHandle, out var callerId);
        var prompt = WaitForWriteConsent(chooser, pending);
        Console.WriteLine("MCP packaged smoke: write review visible.");
        var requestId = VerifyWriteConsentWindow(prompt, owner, target, attachmentId, root, callerId);
        Require((prompt.FindName("McpWriteApproveOnceButton") as Button)?.IsVisible != true,
            "the review-only Opacity proposal does not offer once-only approval");
        var overlappingWrite = ReadConsentResult(BeginWriteReview(owner, attachmentId, rootHandle, out _, proposedValue: 0.5));
        RequireProbeReadError(overlappingWrite, "CONSENT_BUSY", null, out var busyWriteId);
        VerifyProbeReadAudit(audit, owner, busyWriteId, writeAction, "Mcp.Audit.ConsentBusy");
        var overlappingAttach = ReadConsentResult(BeginConsent(otherClient, target, out _));
        RequireProbeReadError(overlappingAttach, "CONSENT_BUSY", null, out var busyAttachId);
        VerifyConsentAudit(audit, otherClient, busyAttachId, "Mcp.Audit.ConsentBusy");
        Require(ReferenceEquals(FindWriteConsent(chooser), prompt) && FindConsentWindow(chooser) is null && !pending.IsCompleted
                && VerifyWriteConsentWindow(prompt, owner, target, attachmentId, root, callerId) == requestId,
            "overlapping write and attach calls preserve the original review and its request");
        Click(Find<Button>(prompt, "McpWriteDenyButton"));
        VerifyWriteConsentError(pending, "PERMISSION_DENIED", requestId);
        VerifyProbeReadAudit(audit, owner, requestId, writeAction, "Mcp.Audit.Denied");
        Console.WriteLine("MCP packaged smoke: write review denied with competing requests checked.");

        var closingCallerId = Guid.NewGuid();
        var closingArguments = BuildPropertyWrite(attachmentId, rootHandle, closingCallerId, "Tag", "string", "审批\n\t拒绝");
        var closing = Task.Run(() => owner.SendSetProperty(closingArguments));
        var closingPrompt = WaitForWriteConsent(chooser, closing);
        var closingId = VerifyWriteConsentWindow(closingPrompt, owner, target, attachmentId, root, closingCallerId,
            property: "Tag", valueType: "string", valuePreview: "\"审批\\n\\t拒绝\"");
        Require((closingPrompt.FindName("McpWriteApproveOnceButton") as Button)?.IsVisible != true,
            "the review-only Tag proposal does not offer once-only approval");
        Require(closingId != requestId, "the second review has its own correlation ID");
        closingPrompt.Dispatcher.Invoke(closingPrompt.Close);
        VerifyWriteConsentError(closing, "PERMISSION_DENIED", closingId);
        VerifyProbeReadAudit(audit, owner, closingId, writeAction, "Mcp.Audit.Denied");
        Console.WriteLine("MCP packaged smoke: string review dismissed.");

        var cancelling = BeginWriteReview(owner, attachmentId, rootHandle, out var cancellingCallerId);
        var cancellingPrompt = WaitForWriteConsent(chooser, cancelling);
        var cancellingId = VerifyWriteConsentWindow(cancellingPrompt, owner, target, attachmentId, root, cancellingCallerId);
        SetWriteRequests(toggle, enabled: false);
        VerifyWriteConsentError(cancelling, "CANCELLED", cancellingId);
        VerifyProbeReadAudit(audit, owner, cancellingId, writeAction, "Mcp.Audit.Cancelled");
        WaitFor(() => FindWriteConsent(chooser) is null, "disabling write requests closes the pending review");
        Console.WriteLine("MCP packaged smoke: disabling mode cancelled the pending review.");

        var readOnlyAgain = ReadCallWithoutPrompt(() => owner.SendSetProperty(BuildOpacityWrite(attachmentId, rootHandle, Guid.NewGuid())));
        RequireProbeReadError(readOnlyAgain, "PERMISSION_DENIED", null, out var readOnlyId);
        VerifyProbeReadAudit(audit, owner, readOnlyId, writeAction, "Mcp.Audit.Denied");

        var after = ReadFixtureOpacity(owner, attachmentId, rootHandle);
        Require(SameProperty(before, after) && ReferenceEquals(chooser.WindowInfos.CurrentItem, selected) && !chooser.IsAttaching,
            "rejected reviews preserve the property value, binding, and selected target");
    }

    private static void SetWriteRequests(CheckBox toggle, bool enabled)
    {
        WaitFor(() => toggle.IsEnabled && toggle.IsChecked == !enabled, "the available write request mode control");
        toggle.Dispatcher.Invoke(() =>
        {
            toggle.IsChecked = enabled;
            toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, toggle));
        });
        WaitFor(() => toggle.IsEnabled && toggle.IsChecked == enabled, "the Host to acknowledge the write request mode");
    }

    private static Task<string> BeginWriteReview(
        AuditRequest owner, Guid attachmentId, string rootHandle, out Guid callerId, double proposedValue = 0.25)
    {
        callerId = Guid.NewGuid();
        var arguments = BuildOpacityWrite(attachmentId, rootHandle, callerId, proposedValue);
        return Task.Run(() => owner.SendSetProperty(arguments));
    }

    private static Window? FindWriteConsent(AppChooser chooser)
        => chooser.OwnedWindows.Cast<Window>().SingleOrDefault(window => window.GetType().Name == "McpWriteConsentDialog"
                                                                       && window.IsVisible);

    private static Window WaitForWriteConsent(AppChooser chooser, Task<string> response)
    {
        WaitFor(() => FindWriteConsent(chooser) is not null || response.IsCompleted, "a native write review window");
        return FindWriteConsent(chooser) is { } prompt && !response.IsCompleted
            ? prompt
            : throw new InvalidOperationException("The write request must wait for a decision with the review window visible.");
    }

    private static Guid VerifyWriteConsentWindow(
        Window prompt, AuditRequest client, Process target, Guid attachmentId, IDictionary<string, object> root, Guid callerId,
        string property = "Opacity", string valueType = "double", string valuePreview = "0.25", string mode = "overwrite_local")
    {
        var requestId = VerifyWriteConsentIdentity(prompt, client, target, attachmentId, root, callerId);
        Require(Find<TextBlock>(prompt, "McpWriteProperty").Text == property
                && Find<TextBlock>(prompt, "McpWriteValueType").Text == valueType
                && Find<TextBlock>(prompt, "McpWriteValue").Text == valuePreview
                && Find<TextBlock>(prompt, "McpWriteMode").Text == mode,
            "the write review displays the requested property, typed value, and mode");
        return requestId;
    }

    private static Guid VerifyWriteConsentIdentity(
        Window prompt, AuditRequest client, Process target, Guid attachmentId, IDictionary<string, object> root, Guid callerId)
    {
        var name = Find<TextBlock>(prompt, "McpWriteProcessName").Text;
        var start = target.StartTime.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fffffff 'UTC'", CultureInfo.InvariantCulture);
        Require((string.Equals(name, target.ProcessName, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(name, target.ProcessName + ".exe", StringComparison.OrdinalIgnoreCase))
                && Find<TextBlock>(prompt, "McpWriteProcessId").Text == target.Id.ToString(CultureInfo.InvariantCulture)
                && Find<TextBlock>(prompt, "McpWriteStartedUtc").Text == start,
            "the write review identifies the exact approved WPF process instance");
        Require(Guid.TryParse(Find<TextBlock>(prompt, "McpWriteClientId").Text, out var displayedClient) && displayedClient == client.ClientId
                && Guid.TryParse(Find<TextBlock>(prompt, "McpWriteAttachmentId").Text, out var displayedTarget) && displayedTarget == attachmentId
                && Find<TextBlock>(prompt, "McpWriteElementHandle").Text == ReadNodeHandle(root)
                && Equals(Find<TextBlock>(prompt, "McpWriteElementType").Text, root["type"])
                && Find<TextBlock>(prompt, "McpWriteElementName").Text == (root["name"] as string ?? "—"),
            "the write review identifies the authenticated pairing, approved attachment, and exact element");
        Require(Guid.TryParse(Find<TextBlock>(prompt, "McpWriteRequestId").Text, out var correlationId)
                && correlationId != Guid.Empty && correlationId != callerId,
            "the write review shows a Host-generated correlation ID");
        return correlationId;
    }

    private static void VerifyWriteConsentError(Task<string> response, string code, Guid requestId)
    {
        var error = RequireProbeReadError(ReadConsentResult(response), code, null, out var actualId);
        Require(actualId == requestId && Equals(error["retryable"], false), "the correlated non-retryable write review result " + code);
    }
}
