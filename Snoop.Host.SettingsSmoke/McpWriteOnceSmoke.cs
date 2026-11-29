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
        var buttonNode = FindFixtureButtonNode(owner, attachmentId, SaveButtonName);
        var elementHandle = ReadNodeHandle(buttonNode);
        var targetWindow = FindOwnedAutomationWindow(target, targetTitle);
        var inspectorWindow = FindOwnedAutomationWindow(target, targetTitle + " — Snoop Next");
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, OriginalSaveContent);
        WaitForPackagedAutomation(() => FindAutomationControl(ReadOwnedAutomationWindow(target, inspectorWindow),
            "UndoPropertyEditButton")?.Current.IsEnabled == false, "the newly attached Inspector to start with empty undo history");

        SetWriteRequests(toggle, enabled: true);
        var callerId = Guid.NewGuid();
        var arguments = BuildButtonContentWrite(attachmentId, elementHandle, callerId, ProposedSaveContent);
        var pending = Task.Run(() => owner.SendSetProperty(arguments));
        var prompt = WaitForWriteConsent(chooser, pending);
        var firstId = VerifyButtonContentReview(prompt, owner, target, attachmentId, buttonNode, callerId,
            OriginalSaveContent, ProposedSaveContent);
        var approve = Find<Button>(prompt, "McpWriteApproveOnceButton");
        Require(approve.IsVisible && approve.IsEnabled, "the literal Button.Content operation can be approved once");
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, OriginalSaveContent);
        Click(approve);
        Require(VerifyButtonContentWriteResult(ReadConsentResult(pending), attachmentId, OriginalSaveContent, ProposedSaveContent) == firstId,
            "the successful write uses the local approval's Host correlation ID");
        VerifyProbeReadAudit(audit, owner, firstId, writeAction, "Mcp.Audit.Succeeded");
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, ProposedSaveContent);

        InvokeOwnedInspectorUndo(target, inspectorWindow);
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, OriginalSaveContent);
        WaitForPackagedAutomation(() =>
        {
            var window = ReadOwnedAutomationWindow(target, inspectorWindow);
            return FindAutomationControl(window, "UndoPropertyEditButton")?.Current.IsEnabled == false
                   && FindAutomationControl(window, "RedoPropertyEditButton")?.Current.IsEnabled == true;
        }, "the Inspector history to offer redo after undoing the approved edit");
        Console.WriteLine("MCP packaged smoke: a local approval changed SaveButton.Content and Inspector Undo restored it.");

        var replay = ReadCallWithoutPrompt(() => owner.SendSetProperty(arguments));
        var replayId = VerifyButtonContentWriteResult(replay, attachmentId, OriginalSaveContent, ProposedSaveContent);
        Require(replayId != firstId && replayId != callerId, "the cached write outcome has a fresh Host correlation ID");
        VerifyProbeReadAudit(audit, owner, replayId, writeAction, "Mcp.Audit.Succeeded");

        var conflicting = BuildButtonContentWrite(attachmentId, elementHandle, callerId, "Unexpected replacement");
        var conflict = ReadCallWithoutPrompt(() => owner.SendSetProperty(conflicting));
        RequireProbeReadError(conflict, "INVALID_VALUE", null, out var conflictId);
        VerifyProbeReadAudit(audit, owner, conflictId, writeAction, "Mcp.Audit.InvalidValue");
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, OriginalSaveContent);

        var nextCallerId = Guid.NewGuid();
        var nextArguments = BuildButtonContentWrite(attachmentId, elementHandle, nextCallerId, ProposedSaveContent);
        var next = Task.Run(() => owner.SendSetProperty(nextArguments));
        var nextPrompt = WaitForWriteConsent(chooser, next);
        var nextId = VerifyButtonContentReview(nextPrompt, owner, target, attachmentId, buttonNode, nextCallerId,
            OriginalSaveContent, ProposedSaveContent);
        Require(nextId != firstId && nextId != replayId, "an independent write needs a new review and gets its own correlation ID");
        Click(Find<Button>(nextPrompt, "McpWriteDenyButton"));
        VerifyWriteConsentError(next, "PERMISSION_DENIED", nextId);
        VerifyProbeReadAudit(audit, owner, nextId, writeAction, "Mcp.Audit.Denied");
        WaitForFixtureButtonContent(target, targetWindow, SaveButtonName, OriginalSaveContent);
        SetWriteRequests(toggle, enabled: false);
        Console.WriteLine("MCP packaged smoke: replay did not reapply an undone edit and a new request required approval.");
    }

    private static IDictionary<string, object> FindFixtureButtonNode(AuditRequest owner, Guid attachmentId, string buttonName)
    {
        string? cursor = null;
        for (var pageNumber = 0; pageNumber < 4; pageNumber++)
        {
            var page = RequireVisualTreePage(ReadVisualTree(owner, attachmentId, 6, 64, cursor: cursor), attachmentId, out _);
            if (page["items"] is IEnumerable items
                && items.OfType<IDictionary<string, object>>().SingleOrDefault(node => Equals(node["name"], buttonName)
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

        throw new InvalidOperationException("The approved fixture's bounded visual tree must include " + buttonName + ".");
    }

    private static string BuildButtonContentWrite(Guid attachmentId, string handle, Guid callerId, string value)
        => BuildPropertyWrite(attachmentId, handle, callerId, "Content", "string", value, mode: "preserve_binding");

    private static Guid VerifyButtonContentReview(
        Window prompt, AuditRequest owner, Process target, Guid attachmentId, IDictionary<string, object> node, Guid callerId,
        string before, string after)
    {
        var requestId = VerifyWriteConsentWindow(prompt, owner, target, attachmentId, node, callerId, property: "Content",
            valueType: "string", valuePreview: "\"" + after + "\"", mode: "preserve_binding");
        Require(Find<TextBlock>(prompt, "McpWriteBeforeValue").Text == "\"" + before + "\"",
            "the review shows the previously inspected literal value");
        return requestId;
    }

    private static Guid VerifyButtonContentWriteResult(string response, Guid attachmentId, string before, string after)
    {
        var result = ReadPackagedToolResult(response);
        Require(Equals(result["ok"], true) && result["error"] is null
                && Equals(result["attachmentId"], attachmentId.ToString("D"))
                && result["data"] is IDictionary<string, object> data && Equals(data["before"], before)
                && Equals(data["after"], after) && Equals(data["valueSource"], "Local")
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

    private static void WaitForFixtureButtonContent(Process target, IntPtr fixtureWindow, string buttonName, string value)
    {
        // The owned Inspector can expose a tree item with the same automation ID as the fixture button.
        var button = new AndCondition(new PropertyCondition(AutomationElement.AutomationIdProperty, buttonName),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        WaitForPackagedAutomation(() => ReadOwnedAutomationWindow(target, fixtureWindow).FindFirst(TreeScope.Descendants, button)
            ?.Current.Name == value, "the fixture " + buttonName + " to display " + value);
    }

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
