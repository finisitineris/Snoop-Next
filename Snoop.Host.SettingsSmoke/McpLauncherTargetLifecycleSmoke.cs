namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using Snoop;
using Snoop.Next.Localization;

internal static partial class McpDashboardSmoke
{
    private static WindowInfo VerifyLauncherTracksAttachedTarget(AppChooser chooser, Process target, string targetTitle)
    {
        var targetWindow = FindOwnedAutomationWindow(target, targetTitle);
        var picker = Find<ComboBox>(chooser, "windowsComboBox");
        var inspect = Find<Button>(chooser, "InspectTargetButton");
        var magnify = Find<Button>(chooser, "MagnifyTargetButton");
        WaitFor(() => chooser.WindowInfos.CurrentItem is WindowInfo row && row.OwningProcessId == target.Id
                      && row.HWnd == targetWindow && ReferenceEquals(picker.SelectedItem, row)
                      && !chooser.IsAttaching && !chooser.HasTargetExitNotice && inspect.IsEnabled && magnify.IsEnabled,
            "the exact attached fixture to be selected with Inspect and Magnify enabled", TimeSpan.FromSeconds(8));
        return (WindowInfo)chooser.WindowInfos.CurrentItem;
    }

    private static void VerifyLauncherAfterTargetExit(
        AppChooser chooser, Window dashboard, WindowInfo retiredRow, string expectedSearch, AuditRequest owner)
    {
        var picker = Find<ComboBox>(chooser, "windowsComboBox");
        var inspect = Find<Button>(chooser, "InspectTargetButton");
        var magnify = Find<Button>(chooser, "MagnifyTargetButton");
        WaitFor(() => !chooser.WindowInfos.Contains(retiredRow)
                      && !picker.Items.OfType<WindowInfo>().Any(row => row.OwningProcessId == retiredRow.OwningProcessId)
                      && picker.SelectedItem is null && chooser.WindowInfos.CurrentItem is null
                      && !inspect.IsEnabled && !magnify.IsEnabled && !chooser.IsAttaching && chooser.HasTargetExitNotice,
            "Launcher to remove the exited process and clear selection, Inspect, and Magnify", TimeSpan.FromSeconds(8));
        Require(chooser.TargetSearch == expectedSearch, "the original target search to survive the exit refresh");

        const string exitStatusKey = "Chooser.TargetExited";
        var text = LocalizationManager.Default;
        var expectedStatus = text[exitStatusKey];
        var pickerPeer = UIElementAutomationPeer.CreatePeerForElement(picker);
        var placeholder = picker.Template.FindName("Placeholder", picker) as TextBlock;
        Require(expectedStatus != exitStatusKey && placeholder is not null && pickerPeer is not null,
            "a localized exit message and the picker's visible and accessible status controls");
        WaitFor(() => placeholder is { IsVisible: true } && placeholder.Text == expectedStatus
                      && pickerPeer?.GetItemStatus() == expectedStatus,
            "the localized target exit status in both the picker and its automation peer", TimeSpan.FromSeconds(8));

        var hostStatus = Find<TextBlock>(dashboard, "McpHostStatus");
        var clients = Find<ListBox>(dashboard, "McpClientList");
        var revokeGrant = Find<Button>(dashboard, "McpRevokeWriteGrantButton");
        var grantStatus = Find<TextBlock>(dashboard, "McpWriteGrantStatus");
        WaitFor(() => hostStatus.Text == text["Mcp.StateRunning"] && clients.Items.Contains(owner.ClientId)
                      && !revokeGrant.IsEnabled && !grantStatus.IsVisible,
            "the Host to keep the original pairing while showing no active write grant after target exit", TimeSpan.FromSeconds(8));
        Console.WriteLine("MCP packaged smoke: Launcher removed the exited target and announced its exit, and the Host retained the pairing.");
    }
}
