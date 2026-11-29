namespace Snoop.Host.SettingsSmoke;

using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Snoop;
using Snoop.Next.Localization;

internal static partial class McpDashboardSmoke
{
    private static void VerifyPendingButtonWriteOnHostStop(
        AppChooser chooser, Window dashboard, string endpoint, string fixtureFramework, string[] expectedCapabilities)
    {
        var targetTitle = $"Probe fixture Host stop {Guid.NewGuid():N}";
        using var target = StartPackagedProbeFixture(fixtureFramework, targetTitle);
        try
        {
            WaitFor(() => HasWindow(target), "the test-owned WPF window for Host stop");
            chooser.TargetSearch = targetTitle;
            chooser.Refresh();
            WaitFor(() => chooser.WindowInfos.Cast<WindowInfo>().Any(window => window.OwningProcessId == target.Id),
                "the Host-stop fixture in the launcher picker");

            var owner = new AuditRequest(chooser, endpoint);
            WaitForMcpRateLimitRefill();
            var attaching = BeginConsent(owner, target, out var callerId);
            var attachPrompt = WaitForConsentWindow(chooser, attaching);
            var attachId = VerifyConsentWindow(attachPrompt, owner, target, callerId);
            Click(Find<Button>(attachPrompt, "McpAttachApproveButton"));
            var attachmentId = VerifyAttachedProbe(ReadConsentResult(attaching), target.Id, target.StartTime.ToUniversalTime(),
                attachId, expectedCapabilities);
            WaitFor(() => HasPackagedInspector(target.Id, targetTitle) && ProbePipeExists(attachmentId) && !chooser.IsAttaching,
                "the packaged Inspector and live Probe for Host stop");

            var fixtureWindow = FindOwnedAutomationWindow(target, targetTitle);
            var button = FindFixtureButtonNode(owner, attachmentId, SaveButtonName);
            var toggle = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
            SetWriteRequests(toggle, enabled: true);
            var review = BeginButtonContentReview(chooser, target, owner, attachmentId, button, OriginalSaveContent,
                "Save after Host stop");
            var sessionApprove = Find<Button>(review.Prompt, "McpWriteApproveSessionButton");
            Require(sessionApprove.IsVisible && sessionApprove.IsEnabled, "the pending edit is eligible for session approval");
            var staleRequest = CaptureWriteConsentRequest(review.Prompt);
            WaitForFixtureButtonContent(target, fixtureWindow, SaveButtonName, OriginalSaveContent);

            var stop = Find<Button>(dashboard, "McpHostStopButton");
            Require(stop.IsEnabled && !review.Response.IsCompleted, "Host stop is available while the write awaits approval");
            Click(stop);
            WaitFor(() => !review.Prompt.IsVisible && FindWriteConsent(chooser) is null,
                "Host stop to withdraw the pending write approval");
            VerifyLateWriteConsentRejected(chooser, staleRequest);
            VerifyConsentCancelledOnShutdown(review.Response, review.RequestId);

            var status = Find<TextBlock>(dashboard, "McpHostStatus");
            var port = new Uri(endpoint).Port;
            var clients = Find<ListBox>(dashboard, "McpClientList");
            WaitFor(() => status.Text == LocalizationManager.Default["Mcp.StateStopped"]
                          && !IsListening(port) && !ProbePipeExists(attachmentId) && clients.Items.Count == 0,
                "Host stop to close its listener, retire the old Probe, and clear client pairings");
            WaitForFixtureButtonContent(target, fixtureWindow, SaveButtonName, OriginalSaveContent);

            Click(Find<Button>(dashboard, "McpHostStartButton"));
            WaitFor(() => status.Text == LocalizationManager.Default["Mcp.StateRunning"] && IsListening(port),
                "the packaged Host to restart on its previous endpoint");
            owner.SendRevoked();
            Require(!ProbePipeExists(attachmentId) && clients.Items.Count == 0,
                "the restarted Host does not restore the old attachment or pairing");
            Console.WriteLine("MCP packaged smoke: Host stop cancelled an eligible pending write and preserved the target's original value.");
        }
        finally
        {
            StopConsentFixture(target);
        }
    }

    private static object CaptureWriteConsentRequest(Window prompt)
        => prompt.GetType().GetProperty("Request")?.GetValue(prompt)
           ?? throw new InvalidOperationException("Missing the pending write consent request.");

    private static void VerifyLateWriteConsentRejected(AppChooser chooser, object request)
    {
        var completion = chooser.Dispatcher.Invoke(() =>
        {
            var controller = typeof(AppChooser).GetField("mcpHostController", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(chooser) ?? throw new InvalidOperationException("Missing the MCP Host controller.");
            var complete = controller.GetType().GetMethod("CompleteWriteConsentAsync")
                           ?? throw new InvalidOperationException("Missing the write consent completion operation.");
            var decision = Enum.Parse(complete.GetParameters()[1].ParameterType, "ApprovedSession");
            return complete.Invoke(controller, new[] { request, decision }) as Task<bool>
                   ?? throw new InvalidOperationException("Missing the write consent completion task.");
        });
        WaitFor(() => completion.IsCompleted, "the late write consent completion result");
        Require(!completion.GetAwaiter().GetResult(), "late approval for the withdrawn write request is rejected");
    }
}
