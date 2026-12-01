namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Snoop;
using Snoop.Infrastructure;
using Snoop.Next.Localization;

internal static partial class McpDashboardSmoke
{
    internal const string UiaDashboardArgument = "--mcp-uia-dashboard-smoke";
    private const string UiaFixtureInitialValue = "Initial value";
    private const string UiaFixtureProposedValue = "<Span>Approved fixture value</Span>";

    internal static int RunUiaDashboard(string fixturePath)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var chooser = new AppChooser();
        try
        {
            VerifyUiaActionPreviewProtocol();
            Settings.Default.GlobalHotKey = null;
            chooser.Show();
            var mode = Find<ComboBox>(chooser, "LauncherTargetKind");
            mode.SelectedIndex = 1;
            var dashboardButton = Find<Button>(chooser, "McpDashboardButton");
            Require(dashboardButton.IsVisible, "MCP Dashboard in Launcher UIA mode");
            var dashboard = OpenDashboard(chooser, dashboardButton);
            Require(!Find<Button>(dashboard, "McpHostStartButton").IsEnabled
                    && Find<TextBlock>(dashboard, "McpUiaTargetUnavailable").IsVisible,
                "start disabled until a visible UIA window is selected");
            dashboard.Close();
            VerifyUiaDashboard(chooser, dashboardButton, fixturePath);
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("FAIL: UIA MCP Dashboard: " + exception);
            return 1;
        }
        finally
        {
            chooser.Close();
            app.Shutdown();
        }
    }

    private static void VerifyUiaActionPreviewProtocol()
    {
        var parser = typeof(AppChooser).Assembly.GetType("Snoop.McpUiaPrompts")?.GetMethod("ParseAction")
            ?? throw new InvalidOperationException("Missing the launcher UIA action parser.");
        var framePrefix = string.Join("\t", "UIA_ACTION_PROMPT1", Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "1", "1", "1", "element");
        var valuePreview = new Dictionary<string, object?>
        {
            ["name"] = "Edit",
            ["automationId"] = "101",
            ["controlType"] = "Edit",
            ["before"] = "current",
            ["proposedValue"] = "proposed",
        };
        bool Parses(string action)
        {
            var preview = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonArguments(valuePreview)));
            return parser.Invoke(null, new object[] { framePrefix + "\t" + action + "\t" + preview }) is not null;
        }

        Require(!Parses("set_value"), "a missing SetValue truncation flag to invalidate the review");
        valuePreview["beforeTruncated"] = null;
        Require(!Parses("set_value"), "a null SetValue truncation flag to invalidate the review");
        valuePreview["beforeTruncated"] = false;
        Require(Parses("set_value"), "an explicit false SetValue truncation flag to permit review");
        valuePreview["beforeTruncated"] = true;
        Require(Parses("set_value"), "an explicit true SetValue truncation flag to permit review");
        valuePreview["beforeTruncated"] = false;
        valuePreview["proposedValue"] = null;
        valuePreview["before"] = "Off";
        Require(Parses("toggle"), "a regular Toggle approval frame to permit review");
        valuePreview["before"] = null;
        Require(Parses("invoke"), "a regular Invoke approval frame to permit review");
    }

    private static void VerifyUiaDashboard(AppChooser chooser, Button dashboardButton, string fixturePath)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var firstTitle = "UIA MCP first " + suffix;
        var secondTitle = "UIA MCP second " + suffix;
        using var target = Process.Start(new ProcessStartInfo(fixturePath, $"\"{firstTitle}\" \"{secondTitle}\"")
            { UseShellExecute = false, CreateNoWindow = true })
            ?? throw new InvalidOperationException("Could not start the native UIA MCP fixture.");
        try
        {
            WaitFor(() => NativeMethods.GetRootWindowsOfProcess(target.Id).Count(NativeMethods.IsWindowVisible) >= 2,
                "the native fixture to show both windows");
            chooser.Refresh();
            IEnumerable<WindowInfo> FixtureWindows()
                => chooser.WindowInfos.Cast<WindowInfo>().Where(item => item.OwningProcessId == target.Id);
            WaitFor(() => FixtureWindows().Count() == 2, "the Launcher list to contain the two native fixture windows");
            var windows = FixtureWindows().ToArray();
            var first = windows.Single(item => item.WindowTitle == firstTitle);
            var second = windows.Single(item => item.WindowTitle == secondTitle);
            chooser.WindowInfos.MoveCurrentTo(second);
            var dashboard = OpenDashboard(chooser, dashboardButton);
            var boundTarget = Find<TextBlock>(dashboard, "McpUiaBoundTarget");
            Require(boundTarget.IsVisible && boundTarget.Text.Contains(secondTitle), "the Dashboard to show the selected UIA target");
            var port = new TcpListener(IPAddress.Loopback, 0);
            port.Start();
            var portNumber = ((IPEndPoint)port.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
            port.Stop();
            Find<TextBox>(dashboard, "McpHostPort").Text = portNumber;
            Click(Find<Button>(dashboard, "McpHostStartButton"));
            var stop = Find<Button>(dashboard, "McpHostStopButton");
            WaitFor(() => stop.IsEnabled, "the running scoped UIA MCP Host");
            var writeMode = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
            Require(writeMode.IsEnabled && writeMode.IsChecked == false, "UIA MCP starting read-only");

            var client = new AuditRequest(chooser, "http://127.0.0.1:" + portNumber + "/mcp");
            chooser.WindowInfos.MoveCurrentTo(first);
            Require(ReferenceEquals(dashboard, OpenDashboard(chooser, dashboardButton)) && boundTarget.Text.Contains(secondTitle),
                "a running UIA Host to stay bound to the originally selected window");
            var list = ReadUiaData(ReadCallWithoutPrompt(() => client.SendUiaTool("list_uia_windows", "{}")));
            var discovered = ((IEnumerable)list["windows"]).Cast<IDictionary<string, object>>().Single();
            Require(Equals(discovered["title"], secondTitle) && Equals(discovered["windowHandle"], UiaWindowHandle(second)),
                "discovery to return only the selected window");

            string AttachArguments(WindowInfo window) => JsonArguments(new
            {
                processId = target.Id,
                processCreationTime = target.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture),
                windowHandle = UiaWindowHandle(window),
            });
            var sibling = ReadCallWithoutPrompt(() => client.SendUiaTool("request_uia_attach", AttachArguments(first)));
            RequireProbeReadError(sibling, "WINDOW_NOT_FOUND", null, out _);
            var attachmentArguments = AttachArguments(second);
            var deniedAttach = Task.Run(() => client.SendUiaTool("request_uia_attach", attachmentArguments));
            var prompt = WaitForConsentWindow(chooser, deniedAttach);
            Require(Find<TextBlock>(prompt, "McpAttachWindowHandle").Text == UiaWindowHandle(second),
                "attach approval to identify the exact selected window");
            Click(Find<Button>(prompt, "McpAttachDenyButton"));
            RequireProbeReadError(ReadConsentResult(deniedAttach), "PERMISSION_DENIED", null, out _);

            var approvedAttach = Task.Run(() => client.SendUiaTool("request_uia_attach", attachmentArguments));
            prompt = WaitForConsentWindow(chooser, approvedAttach);
            Click(Find<Button>(prompt, "McpAttachApproveButton"));
            var attached = ReadUiaData(ReadConsentResult(approvedAttach));
            var attachmentId = (string)attached["attachmentId"];
            Require(Equals(attached["windowHandle"], UiaWindowHandle(second)) && !chooser.IsAttaching,
                "an approved UIA-only attachment to the exact selected window");
            VerifyUiaDashboardWrite(chooser, dashboard, writeMode, client, attachmentId, target, second);

            Click(stop);
            WaitFor(() => !stop.IsEnabled && Find<Button>(dashboard, "McpHostStartButton").IsEnabled,
                "the scoped Host to stop");
            Require(writeMode.IsChecked == false && !target.HasExited, "stopping to reset write mode and keep the target alive");
            dashboard.Close();
            dashboard = OpenDashboard(chooser, dashboardButton);
            Require(Find<TextBlock>(dashboard, "McpUiaBoundTarget").Text.Contains(firstTitle), "a new run to use an explicitly selected window");
            Console.WriteLine("PASS: UIA MCP Dashboard isolated the selected native window and required local attach and one-shot action approval.");
        }
        finally
        {
            StopConsentFixture(target);
        }
    }

    private static void VerifyUiaDashboardWrite(
        AppChooser chooser, Window dashboard, CheckBox writeMode, AuditRequest client, string attachmentId, Process process, WindowInfo target)
    {
        var attachment = Guid.Parse(attachmentId);
        var tree = ReadUiaData(ReadCallWithoutPrompt(() => client.SendUiaTool("get_automation_tree",
            JsonArguments(new { attachmentId, depth = 2, pageSize = 20 }))));
        var edit = ((IEnumerable)tree["nodes"]).Cast<IDictionary<string, object>>()
            .Single(node => Equals(node["automationId"], "101"));
        var elementHandle = (string)edit["elementHandle"];
        string? ReadValue() => ReadUiaData(ReadCallWithoutPrompt(() => client.SendUiaTool("inspect_uia_element",
            JsonArguments(new { attachmentId, elementHandle }))))["value"] as string;
        string Write(Guid requestId) => client.SendUiaTool("invoke_uia_element", JsonArguments(new
        {
            attachmentId, elementHandle, requestId = requestId.ToString("N"), action = "set_value", value = UiaFixtureProposedValue,
        }));

        var disabled = ReadCallWithoutPrompt(() => Write(Guid.NewGuid()));
        RequireProbeReadError(disabled, "PERMISSION_DENIED", attachment, out _);
        Require(ReadValue() == UiaFixtureInitialValue && FindWriteConsent(chooser) is null,
            "read-only MCP to preserve the value without a prompt");
        SetWriteRequests(writeMode, enabled: true);
        var pending = Task.Run(() => Write(Guid.NewGuid()));
        var review = WaitForWriteConsent(chooser, pending);
        Require(Find<TextBlock>(review, "McpWriteWindowHandle").Text == UiaWindowHandle(target)
                && Find<TextBlock>(review, "McpWriteBeforeValue").Text == "\"" + UiaFixtureInitialValue + "\""
                && Find<TextBlock>(review, "McpWriteValue").Text == "\"" + UiaFixtureProposedValue + "\""
                && Find<Button>(review, "McpWriteApproveOnceButton").IsEnabled
                && !Find<Button>(review, "McpWriteApproveSessionButton").IsVisible,
            "a one-shot UIA action review with the exact window and literal before/after preview");
        Click(Find<Button>(review, "McpWriteApproveOnceButton"));
        Require(Equals(ReadUiaData(ReadConsentResult(pending))["dispatched"], true)
                && ReadValue() == UiaFixtureProposedValue, "the approved action to change the value");

        var longValue = new string('x', 300);
        WaitForPackagedAutomation(() =>
        {
            var control = FindAutomationControl(ReadOwnedAutomationWindow(process, target.HWnd), "101");
            if (control is null || !control.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
            {
                return false;
            }

            ((ValuePattern)pattern).SetValue(longValue);
            return true;
        }, "the test-owned native edit control to contain a long current value");
        var next = Task.Run(() => Write(Guid.NewGuid()));
        var nextReview = WaitForWriteConsent(chooser, next);
        Require(Find<TextBlock>(nextReview, "McpWriteBeforeValue").Text == "\"" + longValue.Substring(0, 256) + "\""
                && Find<TextBlock>(nextReview, "McpWriteBeforeValueLabel").Text == LocalizationManager.Default["Mcp.Uia.BeforeTruncated"],
            "a long existing value to show a bounded preview and a visible truncation label");
        Click(Find<Button>(nextReview, "McpWriteDenyButton"));
        RequireProbeReadError(ReadConsentResult(next), "PERMISSION_DENIED", attachment, out _);

        var cancelled = Task.Run(() => Write(Guid.NewGuid()));
        WaitForWriteConsent(chooser, cancelled);
        SetWriteRequests(writeMode, enabled: false);
        RequireProbeReadError(ReadConsentResult(cancelled), "CANCELLED", attachment, out _);
        WaitFor(() => FindWriteConsent(chooser) is null, "disabling writes to dismiss the pending UIA review");
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var action = LocalizationManager.Default["Mcp.Uia.AuditAction"];
        WaitFor(() => audit.Items.Cast<object>().Any(row => ReadAuditCell(row, "Action") == action), "the UIA action audit row");
        Require(audit.Items.Cast<object>().All(row => ReadAuditCell(row, "AccessibleName")
                .IndexOf(UiaFixtureProposedValue, StringComparison.Ordinal) < 0),
            "audit rows to omit the proposed UIA value");
    }

    private static string UiaWindowHandle(WindowInfo window) => window.HWnd.ToInt64().ToString(CultureInfo.InvariantCulture);

    private static string JsonArguments(object value) => new JavaScriptSerializer().Serialize(value);

    private static IDictionary<string, object> ReadUiaData(string response)
    {
        var result = ReadPackagedToolResult(response);
        return Equals(result["ok"], true) && result["data"] is IDictionary<string, object> data
            ? data : throw new InvalidOperationException("Expected successful UIA MCP data.");
    }
}
