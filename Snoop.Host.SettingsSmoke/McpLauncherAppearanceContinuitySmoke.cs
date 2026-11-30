namespace Snoop.Host.SettingsSmoke;

using System;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Snoop;
using Snoop.Next.Localization;
using Snoop.Views;

internal static partial class McpDashboardSmoke
{
    private static void VerifyLauncherLanguageWhileAttached(
        AppChooser chooser, Window dashboard, AuditRequest owner, Guid attachmentId, string saveHandle, Guid writeAuditId)
    {
        var localization = LocalizationManager.Default;
        var originalLanguage = localization.LanguageTag;
        var settings = Settings.Default;
        var originalPreference = settings.LanguageTag;
        var originalHotKey = settings.GlobalHotKey;
        var originalSettings = File.ReadAllBytes(settings.SettingsFile);
        var endpoint = Find<TextBlock>(dashboard, "McpHostEndpoint");
        var originalEndpoint = endpoint.Text;
        var hostStatus = Find<TextBlock>(dashboard, "McpHostStatus");
        var clients = Find<ListBox>(dashboard, "McpClientList");
        var originalClients = clients.Items.Cast<Guid>().ToArray();
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var writeMode = Find<CheckBox>(dashboard, "McpAllowWriteRequests");
        var revoke = Find<Button>(dashboard, "McpRevokeWriteGrantButton");
        var grant = Find<TextBlock>(dashboard, "McpWriteGrantStatus");
        var expiry = Regex.Match(grant.Text, @"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} UTC").Value;
        var english = VerifyDashboardContinuity("en-US");

        try
        {
            SaveLauncherLanguage(chooser, "zh-CN");
            var chinese = VerifyDashboardContinuity("zh-CN");
            Require(chinese.Action != english.Action && chinese.Outcome != english.Outcome,
                "the existing write audit row to show its Chinese action and outcome");

            // Read one supported scalar on the same Save handle. The property allowlist excludes Content.
            var properties = RequirePropertyPage(ReadProperties(owner, attachmentId, saveHandle, "IsEnabled", pageSize: 1),
                attachmentId, saveHandle, out var readId, out var partial);
            Require(!partial && properties.Length == 1 && Equals(properties[0]["name"], "IsEnabled")
                    && Equals(properties[0]["value"], true),
                "the existing credentials and SaveButton handle to remain usable in the same attachment in Chinese");
            VerifyProbeReadAudit(audit, owner, readId, "Mcp.Audit.GetProperties", "Mcp.Audit.Succeeded");

            SaveLauncherLanguage(chooser, "en-US");
            Require(VerifyDashboardContinuity("en-US") == english,
                "the original correlated write audit row to return to English after saving the language again");
            Console.WriteLine("MCP packaged smoke: Launcher language changed to Chinese and back with the same Host, pairing, Probe, grant and write audit.");
        }
        finally
        {
            // Restore the isolated preferences file byte for byte and retain the harness's live hotkey state.
            File.WriteAllBytes(settings.SettingsFile, originalSettings);
            settings.LanguageTag = originalPreference;
            settings.GlobalHotKey = originalHotKey;
            localization.SetLanguage(originalLanguage);
        }

        (string Action, string Outcome) VerifyDashboardContinuity(string language)
        {
            Require(localization.EffectiveLanguageTag == language && chooser.OwnedWindows.Cast<Window>().Contains(dashboard)
                    && dashboard.IsVisible && hostStatus.Text == localization["Mcp.StateRunning"] && endpoint.Text == originalEndpoint,
                "the same running Launcher dashboard and Host endpoint in " + language);
            Require(clients.Items.Cast<Guid>().SequenceEqual(originalClients) && originalClients.Contains(owner.ClientId),
                "the same client pairings across the language change");
            Require(expiry.Length != 0 && revoke.IsEnabled && writeMode.IsChecked == true && grant.IsVisible
                    && grant.Text == localization.Format("Mcp.Write.ActiveGrant", owner.ClientId, attachmentId, saveHandle, expiry),
                "the same active grant, client, attachment, button handle and expiry in " + language);

            var write = audit.Items.Cast<object>().Single(row => ReadAuditCell(row, "RequestId") == writeAuditId.ToString("D"));
            var action = ReadAuditCell(write, "Action");
            var outcome = ReadAuditCell(write, "Outcome");
            Require(ReadAuditCell(write, "ClientId") == owner.ClientId.ToString("D")
                    && action == localization[SetPropertyAuditAction] && outcome == localization["Mcp.Audit.Succeeded"],
                "the original write audit correlation and client with localized action and outcome in " + language);
            return (action, outcome);
        }
    }

    private static void SaveLauncherLanguage(AppChooser chooser, string language)
    {
        ExceptionDispatchInfo? failure = null;
        var saved = false;
        // The real Settings command shows a modal window. Drive it from that dispatcher frame.
        var interaction = new DispatcherTimer(DispatcherPriority.Background, chooser.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        interaction.Tick += (_, _) =>
        {
            if (chooser.OwnedWindows.OfType<SettingsWindow>().SingleOrDefault(window => window.IsVisible) is not { } window)
            {
                return;
            }

            interaction.Stop();
            try
            {
                var view = window.Content as SettingsView ?? throw new InvalidOperationException("Missing the Launcher settings form.");
                var selector = Find<ComboBox>(view, "LanguageSelector");
                selector.SelectedValue = language;
                Require(Equals(selector.SelectedValue, language), "the language option " + language);
                Click(Find<Button>(view, "SaveSettingsAndClose"));
                saved = !window.IsVisible;
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        };

        interaction.Start();
        try
        {
            Require(AppChooser.SettingsCommand.CanExecute(null, chooser), "the Launcher Settings command while attached");
            AppChooser.SettingsCommand.Execute(null, chooser);
        }
        finally
        {
            interaction.Stop();
        }

        failure?.Throw();
        var persisted = new Settings { SettingsFile = Settings.Default.SettingsFile }.Load();
        Require(saved && Settings.Default.LanguageTag == language && persisted.LanguageTag == language,
            "the real Launcher settings form to save and close with " + language);
    }
}
