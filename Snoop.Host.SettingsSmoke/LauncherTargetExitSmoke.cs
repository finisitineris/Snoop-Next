namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using Snoop.Infrastructure;
using Snoop.Next.Localization;
using static Snoop.Host.SettingsSmoke.PropertyOriginFilterSmoke;

internal static class LauncherTargetExitSmoke
{
    private const string ExitStatusKey = "Chooser.TargetExited";

    internal static void Verify(AppChooser chooser, ComboBox picker, Process survivor, Action prepareHelper, Action<int> verifyAttempt)
    {
        var localization = LocalizationManager.Default;
        var originalLanguage = localization.LanguageTag;
        var originalSearch = chooser.TargetSearch;
        using var exitingTarget = StartFixture();
        var exitingPid = exitingTarget.Id;
        try
        {
            AwaitWindow(exitingTarget);

            survivor.Refresh();
            var sharedTitle = survivor.MainWindowTitle;
            Require(!survivor.HasExited && !string.IsNullOrEmpty(sharedTitle),
                "The other WPF fixture must remain open during the launcher exit smoke.");
            localization.SetLanguage("en-US");
            chooser.TargetSearch = sharedTitle;
            AppChooser.RefreshCommand.Execute(null, chooser);
            Await(() => FindTarget(exitingPid) is not null && FindTarget(survivor.Id) is not null,
                "The active title filter must match both independent WPF fixture processes.");
            picker.SelectedItem = FindTarget(exitingPid);
            Require(CanAttachAndMagnify(), "A live selected target must enable Inspect and Magnify.");

            prepareHelper();
            AppChooser.InspectCommand.Execute(null, chooser);
            Await(() => !chooser.IsAttaching && CanAttachAndMagnify(),
                "The controlled attach must complete with its live target still selected.", TimeSpan.FromSeconds(10));
            verifyAttempt(exitingPid);
            Require(picker.SelectedItem is WindowInfo selected && selected.OwningProcessId == exitingPid,
                "The launcher must retain its target after the controlled attachment succeeds.");

            Require(exitingTarget.CloseMainWindow(), "The controlled target must receive its normal process shutdown request.");
            Await(() => exitingTarget.HasExited, "The controlled WPF target process must exit.");
            AwaitExitRefresh(exitingPid, "An exited selected target must disappear without auto-selecting the other live target.");
            Require(chooser.TargetSearch == sharedTitle, "An automatic exit refresh must preserve the active target filter.");

            var placeholder = (TextBlock)picker.Template.FindName("Placeholder", picker);
            var pickerPeer = UIElementAutomationPeer.CreatePeerForElement(picker);
            var english = localization[ExitStatusKey];
            AwaitStatus(english);
            LauncherAppearanceSmoke.CaptureIfRequested((System.Windows.FrameworkElement)chooser.Content, "launcher-target-exited-en-US");

            localization.SetLanguage("zh-CN");
            var chinese = localization[ExitStatusKey];
            Require(chinese != english, "The target exit status must have distinct English and Chinese strings.");
            AwaitStatus(chinese);

            SelectSurvivor();
            Console.WriteLine("PASS: Launcher drops the exited selected process, preserves the filter, and reports target exit in English and Chinese.");

            using var earlyExit = StartFixture();
            try
            {
                AwaitWindow(earlyExit);
                var earlyExitPid = earlyExit.Id;
                AppChooser.RefreshCommand.Execute(null, chooser);
                Await(() => FindTarget(earlyExitPid) is not null && FindTarget(survivor.Id) is not null,
                    "The launcher must discover a fresh row before the pre-observation exit.");

                using (chooser.Dispatcher.DisableProcessing())
                {
                    var earlyExitRow = FindTarget(earlyExitPid);
                    picker.SelectedItem = earlyExitRow;
                    Require(ReferenceEquals(chooser.WindowInfos.CurrentItem, earlyExitRow),
                        "The chooser must select the newly discovered fixture before it exits.");
                    Require(earlyExit.CloseMainWindow() && earlyExit.WaitForExit(5000),
                        "The selected fixture must exit before the chooser processes its observation update.");
                }

                AwaitExitRefresh(earlyExitPid, "A target that exits before observation starts must clear its stale row and selection.");
                AwaitStatus(chinese);
                SelectSurvivor();
                Console.WriteLine("PASS: Launcher handles a selected target that exits before process observation starts.");
            }
            finally
            {
                StopFixture(earlyExit);
            }

            var exitSignalName = $@"Local\SnoopLauncherWindowGap-{Guid.NewGuid():N}";
            using var exitSignal = new EventWaitHandle(false, EventResetMode.ManualReset, exitSignalName);
            using var windowClosesFirst = StartFixture(exitSignalName);
            try
            {
                AwaitWindow(windowClosesFirst);
                var processId = windowClosesFirst.Id;
                var handle = windowClosesFirst.MainWindowHandle;
                AppChooser.RefreshCommand.Execute(null, chooser);
                Await(() => FindTarget(processId)?.HWnd == handle && FindTarget(survivor.Id) is not null,
                    "The launcher must discover the original fixture window and the surviving target.");

                using (chooser.Dispatcher.DisableProcessing())
                {
                    var row = FindTarget(processId);
                    picker.SelectedItem = row;
                    Require(ReferenceEquals(chooser.WindowInfos.CurrentItem, row) && CanAttachAndMagnify(),
                        "The launcher must select the original window before it closes.");
                    Require(windowClosesFirst.CloseMainWindow(), "The fixture must receive the window-close request.");
                    Require(SpinWait.SpinUntil(() => NativeMethods.GetWindowThreadProcessId(handle, out _) == 0, 5000)
                            && !windowClosesFirst.HasExited,
                        "The original window must close before observation while its process stays alive.");
                }

                AwaitExitRefresh(processId, "A window that closes before observation must clear the stale row and selection.");
                Require(!windowClosesFirst.HasExited && !chooser.HasTargetExitNotice && pickerPeer.GetItemStatus() != chinese,
                    "Closing the window must remove its row without reporting that the live process exited.");
                Require(chooser.TargetSearch == sharedTitle, "Removing the closed window must preserve the active filter.");

                SelectSurvivor();
                var survivorRow = picker.SelectedItem;
                exitSignal.Set();
                Await(() => windowClosesFirst.HasExited, "The fixture must exit after the selected window is gone.");
                Require(windowClosesFirst.ExitCode == 0, "The fixture must exit normally after its release signal.");
                var observation = Stopwatch.StartNew();
                Await(() =>
                {
                    Require(ReferenceEquals(picker.SelectedItem, survivorRow) && CanAttachAndMagnify()
                            && !chooser.HasTargetExitNotice && pickerPeer.GetItemStatus() != chinese,
                        "The old process's delayed exit must not disturb the newly selected target or display an exit notice.");
                    return observation.Elapsed >= TimeSpan.FromMilliseconds(500);
                }, "The launcher must process any delayed notifications after the old process exits.");
                Console.WriteLine("PASS: Launcher clears a stale selected window before process exit and preserves the new selection afterward.");
            }
            finally
            {
                exitSignal.Set();
                if (!windowClosesFirst.WaitForExit(2000))
                {
                    StopFixture(windowClosesFirst);
                }
            }

            void AwaitStatus(string expected)
            {
                Require(expected != ExitStatusKey, "The target exit status must have a localized resource.");
                Await(() => placeholder.IsVisible && placeholder.Text == expected && pickerPeer.GetItemStatus() == expected,
                    "The launcher must expose the localized target exit status in the picker and UI Automation.");
            }

            void SelectSurvivor()
            {
                picker.SelectedItem = FindTarget(survivor.Id);
                Await(() => CanAttachAndMagnify() && !placeholder.IsVisible && pickerPeer.GetItemStatus() != chinese,
                    "Selecting the live target must restore the actions and clear the prior exit feedback.");
            }
        }
        finally
        {
            chooser.TargetSearch = originalSearch;
            localization.SetLanguage(originalLanguage);
            StopFixture(exitingTarget);
        }

        WindowInfo? FindTarget(int processId)
            => picker.Items.Cast<WindowInfo>().SingleOrDefault(window => window.OwningProcessId == processId);

        bool CanAttachAndMagnify()
            => AppChooser.InspectCommand.CanExecute(null, chooser) && AppChooser.MagnifyCommand.CanExecute(null, chooser);

        void AwaitExitRefresh(int processId, string message)
            => Await(() => FindTarget(processId) is null && FindTarget(survivor.Id) is not null
                           && picker.SelectedItem is null && chooser.WindowInfos.CurrentItem is null
                           && !AppChooser.InspectCommand.CanExecute(null, chooser)
                           && !AppChooser.MagnifyCommand.CanExecute(null, chooser), message);
    }

    private static Process StartFixture(string? exitSignalName = null)
    {
        var arguments = exitSignalName is null ? LauncherSearchSmoke.FixtureArgument : $"{LauncherSearchSmoke.FixtureArgument} {exitSignalName}";
        return Process.Start(new ProcessStartInfo(typeof(LauncherTargetExitSmoke).Assembly.Location, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start the WPF target for the launcher exit smoke.");
    }

    private static void AwaitWindow(Process fixture)
        => Await(() =>
        {
            fixture.Refresh();
            return !fixture.HasExited && fixture.MainWindowHandle != IntPtr.Zero;
        }, "The WPF target for the launcher exit smoke did not open.", TimeSpan.FromSeconds(15));

    private static void StopFixture(Process fixture)
    {
        if (!fixture.HasExited && (!fixture.CloseMainWindow() || !fixture.WaitForExit(2000)))
        {
            fixture.Kill();
            fixture.WaitForExit(2000);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
