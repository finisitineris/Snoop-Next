namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Snoop;
using Snoop.Next.Localization;

internal static partial class McpDashboardSmoke
{
    internal const string Argument = "--mcp-dashboard-smoke";

    internal static int Run()
    {
        Console.WriteLine("MCP dashboard smoke: initializing WPF.");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var localization = LocalizationManager.Default;
        var originalLanguage = localization.LanguageTag;
        Console.WriteLine("MCP dashboard smoke: constructing the launcher.");
        var chooser = new AppChooser();
        var occupiedPort = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        try
        {
            localization.SetLanguage("zh-CN");
            Settings.Default.GlobalHotKey = null;
            chooser.Show();
            var dashboardButton = Find<Button>(chooser, "McpDashboardButton");
            var defaultListener = IsListening(39001);
            var dashboard = OpenDashboard(chooser, dashboardButton);
            var status = Find<TextBlock>(dashboard, "McpHostStatus");
            var endpoint = Find<TextBlock>(dashboard, "McpHostEndpoint");
            var port = Find<TextBox>(dashboard, "McpHostPort");
            var start = Find<Button>(dashboard, "McpHostStartButton");
            var stop = Find<Button>(dashboard, "McpHostStopButton");
            var copy = Find<Button>(dashboard, "McpHostCopyButton");
            var writeRequests = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
            var clients = Find<ListBox>(dashboard, "McpClientList");
            var clientsEmpty = Find<FrameworkElement>(dashboard, "McpClientEmpty");
            var revoke = Find<Button>(dashboard, "McpClientRevokeButton");
            var audit = Find<ItemsControl>(dashboard, "McpAuditList");
            var auditEmpty = Find<FrameworkElement>(dashboard, "McpAuditEmpty");
            WaitFor(() => status.Text == localization["Mcp.StateStopped"], "initial stopped state in Chinese");
            Require(audit.Items.Count == 0 && auditEmpty.IsVisible, "initial empty audit view");
            Require(clients.Items.Count == 0 && clientsEmpty.IsVisible && !revoke.IsEnabled, "initial empty paired-client view");
            Require(port.Text == "39001" && endpoint.Text == "http://127.0.0.1:39001/mcp", "default loopback endpoint");
            Require(start.IsEnabled && !stop.IsEnabled && !copy.IsEnabled && IsListening(39001) == defaultListener,
                "opening the dashboard must keep the listener state unchanged");
            Require(writeRequests.IsChecked == false && !writeRequests.IsEnabled, "write requests start disabled when the Host is stopped");
            Require(ReferenceEquals(dashboard, OpenDashboard(chooser, dashboardButton)),
                "the launcher must reuse its existing dashboard window");

            localization.SetLanguage("en-US");
            WaitFor(() => status.Text == localization["Mcp.StateStopped"]
                          && Equals(start.Content, localization["Mcp.Start"]), "live English state and action labels");
            port.Text = "65536";
            Require(!start.IsEnabled, "out-of-range port must disable Start");

            Console.WriteLine("MCP dashboard smoke: initial UI verified. Testing port conflict and retry.");
            occupiedPort.Start();
            var testPort = ((IPEndPoint)occupiedPort.LocalEndpoint).Port;
            var testEndpoint = $"http://127.0.0.1:{testPort}/mcp";
            port.Text = testPort.ToString(CultureInfo.InvariantCulture);
            Require(start.IsEnabled && endpoint.Text == testEndpoint, "valid port must update the endpoint preview");
            Click(start);
            Require(status.Text == localization["Mcp.StateStarting"] && !start.IsEnabled && !port.IsEnabled,
                "start must display its pending state and disable duplicate requests");
            WaitFor(() => status.Text == localization["Mcp.StateFailed"], "state after a loopback port conflict");
            var error = Find<TextBlock>(dashboard, "McpHostErrorMessage");
            Require(error.IsVisible && error.Text == localization["Mcp.ErrorPortInUse"],
                $"localized bind failure. Actual status: '{status.Text}', error: '{error.Text}'");
            Require(start.IsEnabled && Equals(start.Content, localization["Mcp.Retry"])
                                    && !stop.IsEnabled && !copy.IsEnabled, "available retry after conflict");

            occupiedPort.Stop();
            Click(start);
            WaitFor(() => status.Text == localization["Mcp.StateRunning"], "running state after retry");
            Require(IsListening(testPort) && stop.IsEnabled && copy.IsEnabled && !port.IsEnabled,
                "retry must run the service and expose stop and explicit configuration copy");
            Console.WriteLine("MCP dashboard smoke: loopback service recovered. Pairing clients.");
            var firstClient = new AuditRequest(chooser, testEndpoint);
            var secondClient = new AuditRequest(chooser, testEndpoint);
            Require(firstClient.HasDistinctCredential(secondClient), "distinct identities and credentials for separate pairings");
            WaitFor(() => clients.Items.Count == 2 && !clientsEmpty.IsVisible, "both pairings in the client view");
            VerifyPairedClients(clients, firstClient, secondClient);
            var successfulRequestId = firstClient.SendSuccess();
            WaitFor(() => audit.Items.Count == 1 && !auditEmpty.IsVisible, "successful discovery in the open audit view");
            Console.WriteLine("MCP dashboard smoke: initial audit verified. Closing and reopening the dashboard.");
            SetWriteRequests(writeRequests, enabled: true);
            dashboard.Close();
            Require(IsListening(testPort), "closing the panel must leave the launcher-owned service running");
            var invalidRequestId = secondClient.SendInvalid();
            secondClient.SendDenied();

            dashboard = OpenDashboard(chooser, dashboardButton);
            status = Find<TextBlock>(dashboard, "McpHostStatus");
            endpoint = Find<TextBlock>(dashboard, "McpHostEndpoint");
            stop = Find<Button>(dashboard, "McpHostStopButton");
            copy = Find<Button>(dashboard, "McpHostCopyButton");
            writeRequests = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
            clients = Find<ListBox>(dashboard, "McpClientList");
            clientsEmpty = Find<FrameworkElement>(dashboard, "McpClientEmpty");
            revoke = Find<Button>(dashboard, "McpClientRevokeButton");
            Require(status.Text == localization["Mcp.StateRunning"] && endpoint.Text == testEndpoint
                    && stop.IsEnabled && copy.IsEnabled && writeRequests.IsChecked == true,
                "reopening restores the running service and its write request mode");
            VerifyPairedClients(clients, firstClient, secondClient);
            audit = Find<ItemsControl>(dashboard, "McpAuditList");
            auditEmpty = Find<FrameworkElement>(dashboard, "McpAuditEmpty");
            WaitFor(() => audit.Items.Count == 3 && !auditEmpty.IsVisible, "audit history after reopening the dashboard");
            VerifyAuditRows(audit, successfulRequestId, invalidRequestId, firstClient, secondClient);
            localization.SetLanguage("zh-CN");
            WaitFor(() => ReadAuditCell(audit.Items[0], "Outcome") == "已拒绝"
                          && ReadAuditCell(audit.Items[0], "ClientId") == "未验证", "live Chinese audit outcome and unverified client");
            Require(ReadAuditCell(audit.Items[1], "Action") == "列出进程", "live Chinese audit action");
            localization.SetLanguage("en-US");

            Console.WriteLine("MCP dashboard smoke: retained audit verified. Revoking a pairing and stopping the service.");
            clients.SelectedItem = firstClient.ClientId;
            WaitFor(() => revoke.IsEnabled, "the selected paired client can be revoked");
            Click(revoke);
            WaitFor(() => clients.Items.Count == 1 && Equals(clients.Items[0], secondClient.ClientId),
                "revocation removes only the selected pairing");
            firstClient.SendRevoked();
            var remainingRequestId = secondClient.SendSuccess();
            WaitFor(() => audit.Items.Count == 5, "audit for revoked and remaining clients");
            Require(ReadAuditCell(audit.Items[0], "RequestId") == remainingRequestId.ToString("D")
                    && ReadAuditCell(audit.Items[0], "ClientId") == secondClient.ClientId.ToString("D")
                    && ReadAuditCell(audit.Items[1], "Outcome") == "Denied"
                    && ReadAuditCell(audit.Items[1], "ClientId") == "Unverified",
                "the remaining pairing authenticates independently and the revoked bearer is unverified");

            Click(stop);
            Require(status.Text == localization["Mcp.StateStopping"] && !stop.IsEnabled && !copy.IsEnabled,
                "stop must display its pending state and disable configuration copy");
            WaitFor(() => status.Text == localization["Mcp.StateStopped"], "stopped state after explicit Stop");
            Require(!IsListening(testPort) && !stop.IsEnabled && !copy.IsEnabled, "stop must release the loopback listener");
            Require(writeRequests.IsChecked == false && !writeRequests.IsEnabled, "stopping resets the write request mode");
            Require(audit.Items.Count == 5 && !auditEmpty.IsVisible, "audit history retained after stopping the service");
            Require(clients.Items.Count == 0 && clientsEmpty.IsVisible && !revoke.IsEnabled, "pairings cleared when stopping the service");

            Console.WriteLine("MCP dashboard smoke: listener released. Restarting the service.");
            Click(Find<Button>(dashboard, "McpHostStartButton"));
            WaitFor(() => status.Text == localization["Mcp.StateRunning"], "running state before closing the launcher");
            Require(writeRequests.IsChecked == false && writeRequests.IsEnabled, "the new Host run starts in read-only mode");
            Require(audit.Items.Count == 0 && auditEmpty.IsVisible, "empty audit history for a new service run");
            Require(clients.Items.Count == 0 && clientsEmpty.IsVisible && !revoke.IsEnabled, "empty paired-client view for a new service run");
            secondClient.SendRevoked();
            Console.WriteLine("MCP dashboard smoke: new service run verified. Checking attach consent.");
            VerifyAttachConsent(chooser, dashboard, testEndpoint);
            Click(Find<Button>(dashboard, "McpHostStartButton"));
            WaitFor(() => status.Text == localization["Mcp.StateRunning"], "running state before launcher cleanup");
            Console.WriteLine("MCP dashboard smoke: closing the launcher with pending consent.");
            VerifyLauncherCloseWithConsent(chooser, testEndpoint);
            WaitFor(() => !IsListening(testPort), "listener cleanup after closing the launcher");
            Console.WriteLine("PASS: MCP dashboard starts stopped, recovers from a loopback port conflict, and releases its listener on stop or launcher close");
            Console.WriteLine("PASS: MCP dashboard displays redacted, correlated audit outcomes, retains them after closing and stopping, and clears them on restart");
            Console.WriteLine("PASS: MCP dashboard shows distinct pairings and client audit IDs, revokes only the selected pairing, and invalidates remaining credentials on restart");
            Console.WriteLine("PASS: MCP attach consent identifies the owned WPF target, refuses a session without its helper, and clears pending requests on revocation, Host stop or launcher close");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("FAIL: MCP dashboard lifecycle: " + exception);
            return 1;
        }
        finally
        {
            Console.WriteLine("MCP dashboard smoke: cleaning up the launcher and WPF.");
            occupiedPort.Stop();
            if (chooser.IsVisible)
            {
                chooser.Close();
            }

            localization.SetLanguage(originalLanguage);
            app.Shutdown();
            Console.WriteLine("MCP dashboard smoke: cleanup complete.");
        }
    }

    private static Window OpenDashboard(AppChooser chooser, Button dashboardButton)
    {
        Click(dashboardButton);
        return chooser.OwnedWindows.Cast<Window>().Single();
    }

    private static void Click(Button button)
        => button.Dispatcher.Invoke(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button)));

    private static T Find<T>(FrameworkElement root, string name)
        where T : FrameworkElement
        => root.FindName(name) as T ?? throw new InvalidOperationException($"Missing MCP dashboard control {name}.");

    private static bool IsListening(int port)
        => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                             .Any(endpoint => endpoint.Address.Equals(IPAddress.Loopback) && endpoint.Port == port);

    private static void WaitFor(Func<bool> condition, string expected, TimeSpan? timeout = null)
    {
        if (condition())
        {
            return;
        }

        var dispatcher = Dispatcher.CurrentDispatcher;
        var stopwatch = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(25) };
        var budget = timeout ?? TimeSpan.FromSeconds(20);
        timer.Tick += (_, _) => frame.Continue = !condition() && stopwatch.Elapsed < budget;
        timer.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timer.Stop();
        }

        Require(condition(), expected);
    }

    private static void Require(bool condition, string expected)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Expected " + expected + ".");
        }
    }
}
