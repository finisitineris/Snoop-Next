namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Snoop;
using Snoop.Infrastructure;

internal static partial class McpDashboardSmoke
{
    private const string SaveButtonName = "SaveButton";
    private const string OriginalSaveContent = "Save";
    private const string ProposedSaveContent = "Saved once";

    private static void VerifyOneShotPropertyWrite(
        AppChooser chooser, Window dashboard, Process target, string targetTitle, AuditRequest owner, Guid attachmentId)
    {
        const string writeAction = "Mcp.Audit.SetProperty";
        var toggle = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var buttonNode = FindFixtureSaveButtonNode(owner, attachmentId);
        var elementHandle = ReadNodeHandle(buttonNode);
        var targetWindow = FindOwnedAutomationWindow(target, targetTitle);
        var inspectorWindow = FindOwnedAutomationWindow(target, targetTitle + " — Snoop Next");
        WaitForSaveButtonContent(target, targetWindow, OriginalSaveContent);
        WaitForPackagedAutomation(() => FindAutomationControl(ReadOwnedAutomationWindow(target, inspectorWindow),
            "UndoPropertyEditButton")?.Current.IsEnabled == false, "the newly attached Inspector to start with empty undo history");

        SetWriteRequests(toggle, enabled: true);
        var callerId = Guid.NewGuid();
        var arguments = BuildSaveContentWrite(attachmentId, elementHandle, callerId, ProposedSaveContent);
        var pending = Task.Run(() => owner.SendSetProperty(arguments));
        var prompt = WaitForWriteConsent(chooser, pending);
        var firstId = VerifySaveContentReview(prompt, owner, target, attachmentId, buttonNode, callerId);
        var approve = Find<Button>(prompt, "McpWriteApproveOnceButton");
        Require(approve.IsVisible && approve.IsEnabled, "the literal Button.Content operation can be approved once");
        WaitForSaveButtonContent(target, targetWindow, OriginalSaveContent);
        Click(approve);
        Require(VerifySaveContentWriteResult(ReadConsentResult(pending), attachmentId) == firstId,
            "the successful write uses the local approval's Host correlation ID");
        VerifyProbeReadAudit(audit, owner, firstId, writeAction, "Mcp.Audit.Succeeded");
        WaitForSaveButtonContent(target, targetWindow, ProposedSaveContent);

        InvokeOwnedInspectorUndo(target, inspectorWindow);
        WaitForSaveButtonContent(target, targetWindow, OriginalSaveContent);
        WaitForPackagedAutomation(() =>
        {
            var window = ReadOwnedAutomationWindow(target, inspectorWindow);
            return FindAutomationControl(window, "UndoPropertyEditButton")?.Current.IsEnabled == false
                   && FindAutomationControl(window, "RedoPropertyEditButton")?.Current.IsEnabled == true;
        }, "the Inspector history to offer redo after undoing the approved edit");
        Console.WriteLine("MCP packaged smoke: a local approval changed SaveButton.Content and Inspector Undo restored it.");

        var replay = ReadCallWithoutPrompt(() => owner.SendSetProperty(arguments));
        var replayId = VerifySaveContentWriteResult(replay, attachmentId);
        Require(replayId != firstId && replayId != callerId, "the cached write outcome has a fresh Host correlation ID");
        VerifyProbeReadAudit(audit, owner, replayId, writeAction, "Mcp.Audit.Succeeded");

        var conflicting = BuildSaveContentWrite(attachmentId, elementHandle, callerId, "Unexpected replacement");
        var conflict = ReadCallWithoutPrompt(() => owner.SendSetProperty(conflicting));
        RequireProbeReadError(conflict, "INVALID_VALUE", null, out var conflictId);
        VerifyProbeReadAudit(audit, owner, conflictId, writeAction, "Mcp.Audit.InvalidValue");
        WaitForSaveButtonContent(target, targetWindow, OriginalSaveContent);

        var nextCallerId = Guid.NewGuid();
        var nextArguments = BuildSaveContentWrite(attachmentId, elementHandle, nextCallerId, ProposedSaveContent);
        var next = Task.Run(() => owner.SendSetProperty(nextArguments));
        var nextPrompt = WaitForWriteConsent(chooser, next);
        var nextId = VerifySaveContentReview(nextPrompt, owner, target, attachmentId, buttonNode, nextCallerId);
        Require(nextId != firstId && nextId != replayId, "an independent write needs a new review and gets its own correlation ID");
        Click(Find<Button>(nextPrompt, "McpWriteDenyButton"));
        VerifyWriteConsentError(next, "PERMISSION_DENIED", nextId);
        VerifyProbeReadAudit(audit, owner, nextId, writeAction, "Mcp.Audit.Denied");
        WaitForSaveButtonContent(target, targetWindow, OriginalSaveContent);
        SetWriteRequests(toggle, enabled: false);
        Console.WriteLine("MCP packaged smoke: replay did not reapply an undone edit and a new request required approval.");
    }

    private static IDictionary<string, object> FindFixtureSaveButtonNode(AuditRequest owner, Guid attachmentId)
    {
        string? cursor = null;
        for (var pageNumber = 0; pageNumber < 4; pageNumber++)
        {
            var page = RequireVisualTreePage(ReadVisualTree(owner, attachmentId, 6, 64, cursor: cursor), attachmentId, out _);
            if (page["items"] is IEnumerable items
                && items.OfType<IDictionary<string, object>>().SingleOrDefault(node => Equals(node["name"], SaveButtonName)
                    && Equals(node["type"], "System.Windows.Controls.Button")) is { } button)
            {
                return button;
            }

            if (page["nextCursor"] is not string nextCursor)
            {
                break;
            }

            cursor = nextCursor;
        }

        throw new InvalidOperationException("The approved fixture's bounded visual tree must include SaveButton.");
    }

    private static string BuildSaveContentWrite(Guid attachmentId, string handle, Guid callerId, string value)
        => BuildPropertyWrite(attachmentId, handle, callerId, "Content", "string", value, mode: "preserve_binding");

    private static Guid VerifySaveContentReview(
        Window prompt, AuditRequest owner, Process target, Guid attachmentId, IDictionary<string, object> node, Guid callerId)
    {
        var requestId = VerifyWriteConsentWindow(prompt, owner, target, attachmentId, node, callerId, property: "Content",
            valueType: "string", valuePreview: "\"" + ProposedSaveContent + "\"", mode: "preserve_binding");
        Require(Find<TextBlock>(prompt, "McpWriteBeforeValue").Text == "\"" + OriginalSaveContent + "\"",
            "the once-only review shows the previously inspected literal value");
        return requestId;
    }

    private static Guid VerifySaveContentWriteResult(string response, Guid attachmentId)
    {
        var result = ReadPackagedToolResult(response);
        Require(Equals(result["ok"], true) && result["error"] is null
                && Equals(result["attachmentId"], attachmentId.ToString("D"))
                && result["data"] is IDictionary<string, object> data && Equals(data["before"], OriginalSaveContent)
                && Equals(data["after"], ProposedSaveContent) && Equals(data["valueSource"], "Local")
                && Equals(data["bindingPreserved"], true) && Equals(data["canUndo"], true),
            "the approved literal edit reports its before and after values and local undo availability");
        return AuditRequest.ReadCorrelation(response);
    }

    private static IntPtr FindOwnedAutomationWindow(Process target, string exactTitle)
    {
        Require(!target.HasExited, "the test-owned WPF target must still be alive");
        var handle = NativeMethods.GetRootWindowsOfProcess(target.Id)
                                  .SingleOrDefault(window => NativeMethods.IsWindowVisible(window)
                                                             && NativeMethods.GetText(window) == exactTitle);
        Require(handle != IntPtr.Zero, "the expected window belongs to the launched test fixture");
        return handle;
    }

    private static AutomationElement? FindAutomationControl(AutomationElement window, string automationId)
        => window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));

    private static AutomationElement ReadOwnedAutomationWindow(Process target, IntPtr handle)
    {
        Require(!target.HasExited, "the launched WPF fixture must still be alive during UI Automation");
        var window = AutomationElement.FromHandle(handle);
        Require(window.Current.ProcessId == target.Id, "UI Automation must remain scoped to the launched WPF fixture");
        return window;
    }

    private static void WaitForSaveButtonContent(Process target, IntPtr fixtureWindow, string value)
        => WaitForPackagedAutomation(() => FindAutomationControl(ReadOwnedAutomationWindow(target, fixtureWindow),
            SaveButtonName)?.Current.Name == value, "the fixture SaveButton to display " + value);

    private static void InvokeOwnedInspectorUndo(Process target, IntPtr inspectorWindow)
        => WaitForPackagedAutomation(() =>
        {
            var button = FindAutomationControl(ReadOwnedAutomationWindow(target, inspectorWindow), "UndoPropertyEditButton");
            if (button is null || !button.Current.IsEnabled)
            {
                return false;
            }

            ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            return true;
        }, "the Inspector's enabled Undo control");

    private static void WaitForPackagedAutomation(Func<bool> verify, string expected)
    {
        // Out-of-process UI Automation can call back into the windows' dispatchers.
        // Keep the launcher pumping while its worker waits for a control peer.
        var call = Task.Run(() =>
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(6))
            {
                try
                {
                    if (verify())
                    {
                        return;
                    }
                }
                catch (ElementNotAvailableException)
                {
                    // Reacquire the peer after the fixture updates its UI.
                }

                Thread.Sleep(50);
            }

            throw new TimeoutException("Timed out waiting for " + expected + ".");
        });
        WaitFor(() => call.IsCompleted, expected, TimeSpan.FromSeconds(8));
        call.GetAwaiter().GetResult();
    }
}
