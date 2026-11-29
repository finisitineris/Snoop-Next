namespace Snoop.Host.SettingsSmoke;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Snoop.Localization;
using Snoop.Next.Localization;
using Snoop.Windows;
using static Snoop.Host.SettingsSmoke.PropertyOriginFilterSmoke;

internal static partial class WorkbenchReturnToPickerSmoke
{
    private const string PaletteRequested = "palette-requested";
    private const string PaletteEscaped = "palette-escaped";
    private const string OpenMcpRequested = "palette-open-mcp";
    private const string OpenMcpSent = "palette-mcp-sent";
    private const string ReopenMcpRequested = "palette-reopen-mcp";
    private const string ReopenMcpSent = "palette-mcp-sent-again";
    private const string OpenSettingsRequested = "palette-open-settings";
    private const string OpenSettingsSent = "palette-settings-sent";

    private const string McpDashboardWindowType = "McpDashboard";
    private const string SettingsWindowType = "SettingsWindow";

    private static void VerifyPaletteDestinations(
        AppChooser origin, ComboBox picker, AppChooser other, Process fixture, string directory)
    {
        Touch(directory, PaletteRequested);
        WaitForFixtureStep(PaletteEscaped);
        var quietPeriod = Stopwatch.StartNew();
        Await(() =>
        {
            Require(origin.WindowState == WindowState.Minimized && LauncherDestinations().Length == 0 && !picker.IsDropDownOpen,
                "Escape after searching for MCP must leave both launcher destinations closed and the origin minimized.");
            return quietPeriod.Elapsed >= TimeSpan.FromMilliseconds(250);
        }, "Observe the launchers after Escape.");

        Touch(directory, OpenMcpRequested);
        WaitForFixtureStep(OpenMcpSent);
        Await(() => fixture.HasExited || VisibleDestinations(McpDashboardWindowType).Length != 0,
            "The inspector's MCP palette command must open a launcher dashboard.", fixtureTimeout);
        var dashboard = VerifyOnlyOriginOwns(McpDashboardWindowType);
        try
        {
            Require(dashboard.FindName("McpHostStatus") is TextBlock status
                    && status.Text == LocalizationManager.Default["Mcp.StateStopped"],
                "Opening the MCP destination must leave its Host stopped.");

            // Restoring again proves the repeated notification was consumed even when the Dashboard is reused.
            origin.WindowState = WindowState.Minimized;
            Touch(directory, ReopenMcpRequested);
            WaitForFixtureStep(ReopenMcpSent);
            Await(() => fixture.HasExited || origin.WindowState == WindowState.Normal,
                "Repeating the MCP destination must restore the originating launcher again.", fixtureTimeout);
            Require(ReferenceEquals(dashboard, VerifyOnlyOriginOwns(McpDashboardWindowType)),
                "Repeating the MCP destination must reuse the same dashboard window.");
        }
        finally
        {
            dashboard.Close();
        }

        origin.WindowState = WindowState.Minimized;
        Window[] observedSettings = Array.Empty<Window>();
        var settingsRoutedToOrigin = false;
        // Settings runs a modal dispatcher frame. Observe and close it from that frame before the outer wait resumes.
        var closeSettings = new DispatcherTimer(DispatcherPriority.Background, origin.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        closeSettings.Tick += (_, _) =>
        {
            observedSettings = VisibleDestinations(SettingsWindowType);
            if (observedSettings.Length == 0)
            {
                return;
            }

            closeSettings.Stop();
            settingsRoutedToOrigin = observedSettings.Length == 1 && ReferenceEquals(observedSettings[0].Owner, origin)
                                     && origin.IsVisible && origin.WindowState == WindowState.Normal && !picker.IsDropDownOpen
                                     && other.WindowState == WindowState.Minimized && LauncherDestinations().Length == 1;
            foreach (var settings in observedSettings)
            {
                settings.Close();
            }
        };
        closeSettings.Start();
        try
        {
            Touch(directory, OpenSettingsRequested);
            WaitForFixtureStep(OpenSettingsSent);
            Await(() => fixture.HasExited || observedSettings.Length != 0,
                "The inspector's Settings palette command must open the origin's settings dialog.", fixtureTimeout);
            Require(settingsRoutedToOrigin && LauncherDestinations().Length == 0,
                "Only the originating launcher must restore and own Settings without opening its picker.");
        }
        finally
        {
            closeSettings.Stop();
        }

        Console.WriteLine("PASS: cross-process palette routes MCP and Settings only to the originating launcher, reuses its stopped dashboard, and Escape leaves both destinations closed.");

        void WaitForFixtureStep(string step)
        {
            Await(() => Exists(directory, step) || fixture.HasExited,
                "The separate workbench must finish palette step " + step + ".", fixtureTimeout);
            Require(Exists(directory, step), "The separate workbench exited during palette step " + step + ".");
        }

        Window VerifyOnlyOriginOwns(string type)
        {
            var windows = LauncherDestinations();
            Require(windows.Length == 1 && windows[0].GetType().Name == type && ReferenceEquals(windows[0].Owner, origin)
                    && origin.IsVisible && origin.WindowState == WindowState.Normal && !picker.IsDropDownOpen
                    && other.WindowState == WindowState.Minimized,
                "Only the originating launcher must restore and own " + type + " without opening its picker.");
            return windows[0];
        }
    }

    private static bool WaitForPaletteRequest(string directory, string request)
    {
        Await(() => Exists(directory, request) || Exists(directory, StopRequested),
            "The fixture must receive palette step " + request + ".", fixtureTimeout);
        return !Exists(directory, StopRequested);
    }

    private static bool RunFixturePaletteDestinations(SnoopUI inspector, Window target, string directory)
    {
        var palette = inspector.FindName("WorkbenchCommandPalette") as Popup
            ?? throw new InvalidOperationException("The attached Inspector must expose a command palette.");
        var query = (TextBox)inspector.FindName("WorkbenchCommandQuery");
        var results = (ListBox)inspector.FindName("WorkbenchCommandResults");
        var root = inspector.RootObject ?? throw new InvalidOperationException("The attached Inspector must have a target root.");
        var localization = InspectorLocalization.Default;
        var initialLanguage = localization.LanguageTag;
        try
        {
            localization.SetLanguage("en-US");
            ExecutePaletteKey("MCP", "MCP service", Key.Escape);
            ExecutePaletteKey("Settings", "Settings", Key.Escape);
        }
        finally
        {
            localization.SetLanguage(initialLanguage);
        }

        var chinese = localization.EffectiveLanguageTag == "zh-CN";
        var mcpCaption = chinese ? "MCP 服务" : "MCP service";
        var settingsCaption = chinese ? "设置" : "Settings";

        ExecutePaletteKey("MCP", mcpCaption, Key.Escape);
        Touch(directory, PaletteEscaped);
        if (!WaitForPaletteRequest(directory, OpenMcpRequested))
        {
            return false;
        }

        ExecutePaletteKey("MCP", mcpCaption, Key.Enter);
        Touch(directory, OpenMcpSent);
        if (!WaitForPaletteRequest(directory, ReopenMcpRequested))
        {
            return false;
        }

        ExecutePaletteKey("MCP", mcpCaption, Key.Enter);
        Touch(directory, ReopenMcpSent);
        if (!WaitForPaletteRequest(directory, OpenSettingsRequested))
        {
            return false;
        }

        ExecutePaletteKey(settingsCaption, settingsCaption, Key.Enter);
        Touch(directory, OpenSettingsSent);
        return true;

        void ExecutePaletteKey(string search, string expectedCaption, Key key)
        {
            SnoopUI.OpenCommandPaletteCommand.Execute(null, inspector);
            Await(() => palette.IsOpen && PresentationSource.FromVisual(query) is not null,
                "The Inspector must open its actual command palette.");
            query.Text = search;
            Await(() => results.Items.Count == 1 && Equals(TypeDescriptor.GetProperties(results.Items[0])
                    .Find(results.DisplayMemberPath, false)?.GetValue(results.Items[0]), expectedCaption),
                "The attached palette must offer the command " + expectedCaption + ".");
            Require(ReferenceEquals(results.SelectedItem, results.Items[0]),
                "The launcher destination must be selected by the palette search.");
            var keyEvent = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(query), Environment.TickCount, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            };
            query.RaiseEvent(keyEvent);
            Await(() => !palette.IsOpen, "The selected launcher command or Escape must dismiss the palette.");
            Require(keyEvent.Handled && inspector.IsVisible && ReferenceEquals(inspector.RootObject, root) && target.IsVisible
                    && Application.Current.Windows.OfType<SnoopUI>().Single() == inspector,
                "Executing or dismissing a launcher palette command must preserve the same Inspector and its live target.");
        }
    }

    private static Window[] VisibleDestinations(string type)
        => LauncherDestinations().Where(window => window.GetType().Name == type).ToArray();

    private static Window[] LauncherDestinations()
        => Application.Current.Windows.OfType<Window>()
            .Where(window => window.IsVisible && window.GetType().Name is McpDashboardWindowType or SettingsWindowType)
            .ToArray();
}
