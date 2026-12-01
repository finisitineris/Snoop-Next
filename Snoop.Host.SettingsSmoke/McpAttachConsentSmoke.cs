namespace Snoop.Host.SettingsSmoke;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Snoop;
using Snoop.Next.Localization;

internal static partial class McpDashboardSmoke
{
    private static void VerifyAttachConsent(AppChooser chooser, Window dashboard, string endpoint)
    {
        var client = new AuditRequest(chooser, endpoint);
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var clients = Find<ListBox>(dashboard, "McpClientList");
        var revoke = Find<Button>(dashboard, "McpClientRevokeButton");
        using var selectedTarget = StartConsentFixture();
        using var requestedTarget = StartConsentFixture();
        var originalSearch = chooser.TargetSearch;
        var attaching = DependencyPropertyDescriptor.FromProperty(AppChooser.IsAttachingProperty, typeof(AppChooser));
        var attachmentAttempts = 0;
        EventHandler observeAttachment = (_, _) => attachmentAttempts += chooser.IsAttaching ? 1 : 0;
        attaching.AddValueChanged(chooser, observeAttachment);
        try
        {
            WaitFor(() => HasWindow(selectedTarget) && HasWindow(requestedTarget), "both owned WPF approval fixtures");
            chooser.TargetSearch = selectedTarget.Id.ToString(CultureInfo.InvariantCulture);
            chooser.Refresh();
            WaitFor(() => chooser.WindowInfos.Cast<WindowInfo>().Any(row => row.OwningProcessId == selectedTarget.Id),
                "the selected fixture in the asynchronously refreshed launcher picker");
            var selectedRow = chooser.WindowInfos.Cast<WindowInfo>()
                                     .Single(row => row.OwningProcessId == selectedTarget.Id);
            chooser.WindowInfos.MoveCurrentTo(selectedRow);
            Require(chooser.WindowInfos.Cast<WindowInfo>().All(row => row.OwningProcessId != requestedTarget.Id),
                "the requested process is outside the active launcher filter");

            chooser.WindowState = WindowState.Minimized;
            try
            {
                var unavailable = ReadConsentResult(BeginConsent(client, requestedTarget, out _));
                var unavailableId = AuditRequest.ReadCorrelation(unavailable);
                VerifyConsentError(unavailable, "INSPECTOR_ERROR", unavailableId);
                Require(FindConsentWindow(chooser) is null, "a minimized launcher must not leave an unseen consent window");
            }
            finally
            {
                chooser.WindowState = WindowState.Normal;
            }

            var denied = BeginConsent(client, requestedTarget, out var denyCallerId);
            var denyPrompt = WaitForConsentWindow(chooser, denied);
            var deniedId = VerifyConsentWindow(denyPrompt, client, requestedTarget, denyCallerId);
            Click(Find<Button>(denyPrompt, "McpAttachDenyButton"));
            VerifyConsentError(ReadConsentResult(denied), "PERMISSION_DENIED", deniedId);
            VerifyConsentAudit(audit, client, deniedId, "Mcp.Audit.Denied");
            Require(FindConsentWindow(chooser) is null && ReferenceEquals(chooser.WindowInfos.CurrentItem, selectedRow),
                "denial dismisses the consent window and leaves the existing launcher target selected");

            var dismissed = BeginConsent(client, requestedTarget, out var dismissCallerId);
            var dismissPrompt = WaitForConsentWindow(chooser, dismissed);
            var dismissId = VerifyConsentWindow(dismissPrompt, client, requestedTarget, dismissCallerId);
            dismissPrompt.Dispatcher.Invoke(dismissPrompt.Close);
            VerifyConsentError(ReadConsentResult(dismissed), "PERMISSION_DENIED", dismissId);
            VerifyConsentAudit(audit, client, dismissId, "Mcp.Audit.Denied");
            Require(attachmentAttempts == 0, "denial and dismissal never enter the attachment workflow");

            var allowed = BeginConsent(client, requestedTarget, out var allowCallerId);
            var allowPrompt = WaitForConsentWindow(chooser, allowed);
            var allowedId = VerifyConsentWindow(allowPrompt, client, requestedTarget, allowCallerId);
            Click(Find<Button>(allowPrompt, "McpAttachApproveButton"));
            VerifyConsentError(ReadConsentResult(allowed), "INSPECTOR_ERROR", allowedId);
            VerifyConsentAudit(audit, client, allowedId, "Mcp.Audit.ConsentUnavailable");
            Require(FindConsentWindow(chooser) is null && ReferenceEquals(chooser.WindowInfos.CurrentItem, selectedRow),
                "approval without a packaged helper keeps the existing launcher target selected");
            var attachmentAttemptsAfterFailure = attachmentAttempts;

            var stale = BeginConsent(client, requestedTarget, out var staleCallerId);
            var stalePrompt = WaitForConsentWindow(chooser, stale);
            var staleId = VerifyConsentWindow(stalePrompt, client, requestedTarget, staleCallerId);
            StopConsentFixture(requestedTarget);
            if (stalePrompt.IsVisible)
            {
                Click(Find<Button>(stalePrompt, "McpAttachApproveButton"));
            }

            VerifyConsentError(ReadConsentResult(stale), "TARGET_EXITED", staleId);
            VerifyConsentAudit(audit, client, staleId, "Mcp.Audit.TargetExited");
            Require(ReferenceEquals(chooser.WindowInfos.CurrentItem, selectedRow),
                "target exit during consent leaves the selected live process in place");

            var pending = BeginConsent(client, selectedTarget, out var pendingCallerId);
            var pendingPrompt = WaitForConsentWindow(chooser, pending);
            var pendingId = VerifyConsentWindow(pendingPrompt, client, selectedTarget, pendingCallerId);
            var overlapping = BeginConsent(client, selectedTarget, out _);
            var busyResult = ReadConsentResult(overlapping);
            var busyId = AuditRequest.ReadCorrelation(busyResult);
            VerifyConsentError(busyResult, "CONSENT_BUSY", busyId);
            VerifyConsentAudit(audit, client, busyId, "Mcp.Audit.ConsentBusy");
            Require(ReferenceEquals(FindConsentWindow(chooser), pendingPrompt) && !pending.IsCompleted,
                "an overlapping request leaves the original native approval window and request intact");

            clients.SelectedItem = client.ClientId;
            WaitFor(() => revoke.IsEnabled, "revocation is available while the native approval window is visible");
            Click(revoke);
            VerifyConsentError(ReadConsentResult(pending), "CLIENT_DISCONNECTED", pendingId);
            VerifyConsentAudit(audit, client, pendingId, "Mcp.Audit.Cancelled");
            WaitFor(() => FindConsentWindow(chooser) is null, "the revoked client's consent window to close");

            var copy = Find<Button>(dashboard, "McpHostCopyButton");
            WaitFor(() => clients.Items.Count == 0 && copy.IsEnabled, "the revocation to complete before pairing a new client");
            var stopClient = new AuditRequest(chooser, endpoint);
            var stopping = BeginConsent(stopClient, selectedTarget, out var stopCallerId);
            var stopPrompt = WaitForConsentWindow(chooser, stopping);
            var stopId = VerifyConsentWindow(stopPrompt, stopClient, selectedTarget, stopCallerId);
            Click(Find<Button>(dashboard, "McpHostStopButton"));
            var status = Find<TextBlock>(dashboard, "McpHostStatus");
            WaitFor(() => !stopPrompt.IsVisible && status.Text == LocalizationManager.Default["Mcp.StateStopped"],
                "the service and its pending consent window to close");
            VerifyConsentCancelledOnShutdown(stopping, stopId);

            Require(attachmentAttempts == attachmentAttemptsAfterFailure
                    && !chooser.IsAttaching && ReferenceEquals(chooser.WindowInfos.CurrentItem, selectedRow),
                "stale targets and cancelled requests do not start an attach worker or switch the selected process");
        }
        finally
        {
            attaching.RemoveValueChanged(chooser, observeAttachment);
            chooser.TargetSearch = originalSearch;
            StopConsentFixture(requestedTarget);
            StopConsentFixture(selectedTarget);
        }
    }

    private static void VerifyLauncherCloseWithConsent(AppChooser chooser, string endpoint)
    {
        var elapsed = Stopwatch.StartNew();
        void Trace(string phase) => Console.WriteLine($"MCP launcher close smoke [{elapsed.ElapsedMilliseconds} ms]: {phase}.");

        Trace("starting the WPF fixture");
        using var target = StartConsentFixture();
        try
        {
            WaitFor(() => HasWindow(target), "the launcher shutdown approval fixture");
            Trace("fixture window ready, pairing a client");
            var client = new AuditRequest(chooser, endpoint);
            Trace("paired the client, requesting attach consent");
            var closing = BeginConsent(client, target, out var callerId);
            Trace("attach request queued, waiting for the approval dialog");
            var dispatcher = chooser.Dispatcher;
            using var approvalWaitTrace = new Timer(_ =>
            {
                Trace($"still waiting for the approval dialog, client task is {closing.Status}");
                dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => Trace("approval wait dispatcher heartbeat")));
            }, null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
            var prompt = WaitForConsentWindow(chooser, closing);
            Trace("approval dialog opened, verifying the pending request");
            var requestId = VerifyConsentWindow(prompt, client, target, callerId);
            chooser.Closing += (_, _) => Trace("launcher Closing raised");
            chooser.Closed += (_, _) => Trace("launcher Closed raised");
            prompt.Closed += (_, _) => Trace("consent dialog Closed raised");
            Trace("verified the pending dialog, calling launcher Close");
            chooser.Dispatcher.Invoke(chooser.Close);
            Trace("launcher Close returned");
            Require(!prompt.IsVisible, "launcher close dismisses the open approval window");
            VerifyConsentCancelledOnShutdown(closing, requestId);
            Trace("client request completed with cancellation or disconnect");
        }
        finally
        {
            Trace("stopping the WPF fixture");
            StopConsentFixture(target);
            Trace("fixture stopped");
        }
    }

    private static void VerifyConsentCancelledOnShutdown(Task<string> pending, Guid requestId)
    {
        try
        {
            VerifyConsentError(ReadConsentResult(pending), "CANCELLED", requestId);
        }
        catch (WebException exception) when (exception.Status is WebExceptionStatus.ConnectionClosed
                                             or WebExceptionStatus.ReceiveFailure or WebExceptionStatus.RequestCanceled)
        {
            // The connection can close before shutdown delivers the cancellation result.
        }
    }

    private static Task<string> BeginConsent(AuditRequest client, Process target, out Guid callerId)
    {
        var pid = target.Id;
        var started = target.StartTime.ToUniversalTime();
        var id = Guid.NewGuid();
        callerId = id;
        return Task.Run(() => client.SendAttachConsent(pid, started, id));
    }

    private static Window? FindConsentWindow(AppChooser chooser)
        => chooser.OwnedWindows.Cast<Window>().SingleOrDefault(window => window.GetType().Name == "McpAttachConsentDialog"
                                                                       && window.IsVisible);

    private static Window WaitForConsentWindow(AppChooser chooser, Task<string> response)
    {
        WaitFor(() => FindConsentWindow(chooser) is not null || response.IsCompleted, "a native MCP approval window");
        return FindConsentWindow(chooser) is { } window && !response.IsCompleted
            ? window
            : throw new InvalidOperationException("The MCP call must wait for a decision with the approval window visible.");
    }

    private static Guid VerifyConsentWindow(Window prompt, AuditRequest client, Process target, Guid callerId)
    {
        var name = Find<TextBlock>(prompt, "McpAttachProcessName").Text;
        var pid = Find<TextBlock>(prompt, "McpAttachProcessId").Text;
        var started = Find<TextBlock>(prompt, "McpAttachStartedUtc").Text;
        var pairedClient = Find<TextBlock>(prompt, "McpAttachClientId").Text;
        var serverId = Find<TextBlock>(prompt, "McpAttachRequestId").Text;
        var expectedName = target.ProcessName;
        Require((string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(name, expectedName + ".exe", StringComparison.OrdinalIgnoreCase))
                && pid == target.Id.ToString(CultureInfo.InvariantCulture)
                && started == target.StartTime.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fffffff 'UTC'", CultureInfo.InvariantCulture),
            "the prompt identifies the exact WPF process instance from trusted OS metadata");
        Require(Guid.TryParse(pairedClient, out var displayedClient) && displayedClient == client.ClientId,
            "the prompt identifies the authenticated pairing");
        Require(Guid.TryParse(serverId, out var correlationId) && correlationId != Guid.Empty && correlationId != callerId,
            "the prompt shows a server-generated approval correlation ID");
        return correlationId;
    }

    private static string ReadConsentResult(Task<string> response)
    {
        WaitFor(() => response.IsCompleted, "the MCP attach consent response", TimeSpan.FromSeconds(25));
        return response.GetAwaiter().GetResult();
    }

    private static void VerifyConsentError(string response, string code, Guid correlationId)
        => Require(AuditRequest.ReadCorrelation(response) == correlationId
                   && Regex.IsMatch(response, "\"ok\"\\s*:\\s*false")
                   && Regex.IsMatch(response, "\"attachmentId\"\\s*:\\s*null")
                   && Regex.IsMatch(response, "\"code\"\\s*:\\s*\"" + code + "\""),
            "the correlated MCP consent error " + code);

    private static void VerifyConsentAudit(ItemsControl audit, AuditRequest client, Guid id, string outcomeKey)
    {
        var text = LocalizationManager.Default;
        WaitFor(() => audit.Items.Cast<object>().Any(row =>
            ReadAuditCell(row, "RequestId") == id.ToString("D")
            && ReadAuditCell(row, "ClientId") == client.ClientId.ToString("D")
            && ReadAuditCell(row, "Action") == text["Mcp.Audit.RequestAttach"]
            && ReadAuditCell(row, "Outcome") == text[outcomeKey]), "a correlated audit row for " + outcomeKey);
    }

    private static Process StartConsentFixture()
        => Process.Start(new ProcessStartInfo(typeof(McpDashboardSmoke).Assembly.Location, LauncherSearchSmoke.FixtureArgument)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start a WPF fixture for MCP approval.");

    private static bool HasWindow(Process process)
    {
        process.Refresh();
        return !process.HasExited && process.MainWindowHandle != IntPtr.Zero;
    }

    private static void StopConsentFixture(Process process)
    {
        if (!process.HasExited && (!process.CloseMainWindow() || !process.WaitForExit(2000)))
        {
            process.Kill();
            process.WaitForExit(2000);
        }
    }
}
