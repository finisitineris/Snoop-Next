namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Xml.Linq;
using Snoop.Core;
using Snoop.Infrastructure;

internal static class PackagedUiaLauncherSmoke
{
    internal const string Argument = "--launcher-uia-packaged-smoke";
    private const string FirstButton = "Native first window button";
    private const string SecondButton = "Native second window button";

    internal static int Run(string fixturePath)
    {
        try
        {
            // The UIA client runs on an MTA thread. The actual Launcher and native target have their own UI threads.
            Task.Run(() => Verify(fixturePath)).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static void Verify(string fixturePath)
    {
        var settingsRoot = Environment.GetEnvironmentVariable(SettingsHelper.SNOOP_SETTINGS_PATH_ENV_VAR);
        Require(Directory.Exists(settingsRoot), "The smoke must run with an isolated settings directory.");
        // The isolated launcher setting takes precedence over any profile on the test desktop.
        var applicationSettings = Directory.CreateDirectory(Path.Combine(settingsRoot!, "AppSettings"));
        var settingsFile = Path.Combine(applicationSettings.FullName, "Snoop.xml");
        File.WriteAllText(settingsFile, "<Settings />");

        var suffix = Guid.NewGuid().ToString("N");
        var firstTitle = $"Snoop native UIA first {suffix}";
        var secondTitle = $"Snoop native UIA second {suffix}";
        using var target = Start(fixturePath, $"\"{firstTitle}\" \"{secondTitle}\"");
        Process? launcher = null;
        try
        {
            var first = WaitFor(() => FindFixtureWindow(target, firstTitle), "the first native fixture window");
            var second = WaitFor(() => FindFixtureWindow(target, secondTitle), "the second native fixture window");
            launcher = Start(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Snoop.exe"), string.Empty);
            var chooser = WaitFor(() => FindWindowWithControl(launcher, "windowsComboBox"), "the packaged Launcher");
            SelectOption(GetControl(chooser, "LauncherTargetKind"),
                row => row.Current.AutomationId == "TargetKindUia", "the UIA target mode");
            Require(FindById(chooser, "MagnifyTargetButton") is not { Current.IsOffscreen: false },
                "Magnify must be hidden in UIA mode.");
            Require(FindById(chooser, "MagnifyWindowFinder") is not { Current.IsOffscreen: false },
                "The magnify picker must be hidden in UIA mode.");

            var targetPicker = GetControl(chooser, "windowsComboBox");
            SelectOption(targetPicker, row => row.Current.Name.StartsWith(firstTitle, StringComparison.Ordinal),
                "the first native target in the same process");
            void SelectSecond() => SelectOption(targetPicker, row => row.Current.Name.StartsWith(secondTitle, StringComparison.Ordinal),
                "the second native target in the same process");

            SelectSecond();
            Invoke(GetControl(chooser, "InspectTargetButton"));
            var inspector = WaitFor(() => FindInspector(launcher), "the UIA inspector");
            Console.WriteLine("Inspecting the selected native UIA tree.");
            VerifySelectedTree(inspector);
            Console.WriteLine("Checking the UIA workbench controls.");
            // Model a separate process updating the settings file after this inspector loaded it.
            File.WriteAllText(settingsFile,
                "<Settings><MaximumTrackedEvents>42</MaximumTrackedEvents><WorkbenchDensity>Compact</WorkbenchDensity></Settings>");
            VerifyWorkbench(inspector, settingsFile);
            foreach (var forbidden in new[] { "WorkbenchPreviewPickerButton", "ShowDiagnosticsPaneItem", "MagnifyTargetButton", "EditPropertyButton" })
            {
                Require(FindById(inspector, forbidden) is null, $"The UIA inspector exposed {forbidden}.");
            }

            Console.WriteLine("Checking UIA actions against the native fixture.");
            VerifyActions(inspector, first, second);
            Invoke(GetControl(inspector, "UiaRefresh"));
            WaitUntil(() => FindById(inspector, "UiaElementName") is { } refreshed
                            && refreshed.Current.Name.IndexOf(secondTitle, StringComparison.Ordinal) >= 0,
                "Refresh to replace the selected element with the window root");
            VerifySelectedTree(inspector);
            Invoke(GetControl(inspector, "UiaDisconnect"));
            WaitUntil(() => FindInspector(launcher) is null, "the inspector to close after disconnect");
            Require(!target.HasExited && NativeMethods.IsWindowVisible(first) && NativeMethods.IsWindowVisible(second),
                "Disconnect must leave both windows of the target alive.");

            SelectSecond();
            Invoke(GetControl(chooser, "InspectTargetButton"));
            inspector = WaitFor(() => FindInspector(launcher), "a fresh UIA inspector");
            VerifySelectedTree(inspector);
            Require(PostMessage(second, 0x0010, IntPtr.Zero, IntPtr.Zero), "Could not close the selected fixture window.");
            WaitUntil(() => FindFixtureWindow(target, secondTitle) is null, "only the selected native window to close");
            WaitUntil(() => FindById(chooser, "InspectTargetButton") is { Current.IsEnabled: false },
                "Attach to require explicitly choosing another window");
            WaitUntil(() => FindInspector(launcher) is not { } current
                            || (FindByName(FindById(current, "UiaControlViewTree"), SecondButton) is null
                                && FindById(current, "UiaRefresh") is { Current.IsEnabled: false }),
                "the inspector to retire data from the closed window");
            Require(!target.HasExited && NativeMethods.IsWindowVisible(first),
                "Losing one window must not terminate the target process or retarget to its other window.");
            Console.WriteLine("PASS: The extracted Snoop.exe exposes the UIA workbench, inspects the selected native Win32 window, applies UIA Value, Invoke and Toggle, refreshes, disconnects, and retires a closed window.");
        }
        finally
        {
            if (launcher is not null)
            {
                StopOwnedProcess(launcher);
                launcher.Dispose();
            }

            StopOwnedProcess(target);
        }
    }

    private static void VerifyWorkbench(AutomationElement inspector, string settingsFile)
    {
        Console.WriteLine("Finding the UIA workbench command bar.");
        var commands = GetControl(inspector, "UiaWorkbenchCommandBar");
        var theme = GetControl(inspector, "UiaWorkbenchTheme");
        var status = GetControl(inspector, "UiaWorkbenchStatusBar");
        var selection = GetControl(status, "UiaWorkbenchSelection");
        var splitter = GetControl(inspector, "UiaWorkbenchSplitter");
        var treeNavigation = GetControl(inspector, "UiaWorkbenchNavigateTree");
        var propertiesNavigation = GetControl(inspector, "UiaWorkbenchNavigateProperties");
        var table = GetControl(inspector, "UiaPropertiesTable");

        Require(HasVisibleBounds(commands) && HasVisibleBounds(theme) && HasVisibleBounds(status) && HasVisibleBounds(table),
            "The UIA workbench must show its command bar, theme selector, status bar and properties table.");
        Require(theme.Current.IsKeyboardFocusable && !string.IsNullOrWhiteSpace(theme.Current.Name),
            "The UIA theme selector must have an accessible name and be reachable by keyboard.");
        foreach (var navigation in new[] { treeNavigation, propertiesNavigation })
        {
            Require(navigation.Current.IsKeyboardFocusable && HasVisibleBounds(navigation)
                    && !string.IsNullOrWhiteSpace(navigation.Current.Name)
                    && navigation.TryGetCurrentPattern(InvokePattern.Pattern, out _),
                $"The UIA navigation button '{navigation.Current.AutomationId}' must be named, keyboard-focusable and invokable.");
        }

        Require(HasVisibleBounds(splitter) && splitter.Current.IsKeyboardFocusable
                && splitter.TryGetCurrentPattern(TransformPattern.Pattern, out var resize)
                && ((TransformPattern)resize).Current.CanMove,
            "The UIA panes must expose a keyboard-focusable splitter supporting movement.");
        WaitUntil(ShowsSelectedElement, "the selected native element to appear in the workbench status bar");

        Console.WriteLine("Switching between UIA workbench themes.");
        foreach (var themeMode in new[] { "Light", "Dark", "Auto" })
        {
            var choice = "UiaTheme" + themeMode;
            SelectOption(theme, row => row.Current.AutomationId == choice, $"the theme {choice}");
            var selected = ((SelectionPattern)theme.GetCurrentPattern(SelectionPattern.Pattern)).Current.GetSelection().Single();
            Require(selected.Current.AutomationId == choice && !string.IsNullOrWhiteSpace(selected.Current.Name),
                $"The UIA theme choice '{choice}' must be selectable and named.");
            var saved = WaitFor(() => ReadSavedTheme(settingsFile, themeMode), $"the {themeMode} theme to be saved while the inspector remains open");
            Require((string?)saved.Element("MaximumTrackedEvents") == "42" && (string?)saved.Element("WorkbenchDensity") == "Compact",
                $"Saving the {themeMode} theme must preserve unrelated changes from the settings file.");
            WaitUntil(ShowsSelectedElement, "the current selection to remain visible after changing the theme");
        }

        var tree = GetControl(inspector, "UiaControlViewTree");
        var details = GetControl(inspector, "UiaElementDetails");
        Invoke(propertiesNavigation);
        WaitUntil(() => details.Current.HasKeyboardFocus, "Properties navigation to focus the details pane");
        Invoke(treeNavigation);
        WaitUntil(() => FindByName(tree, SecondButton) is { Current.HasKeyboardFocus: true },
            "Tree navigation to focus the selected native button");
        Invoke(propertiesNavigation);
        WaitUntil(() => details.Current.HasKeyboardFocus, "Properties navigation to return keyboard focus to the details pane");
        WaitUntil(ShowsSelectedElement, "the current selection to remain visible after navigating the workbench panes");

        bool ShowsSelectedElement()
            => HasVisibleBounds(selection) && selection.Current.Name.IndexOf(SecondButton, StringComparison.Ordinal) >= 0;
    }

    private static XElement? ReadSavedTheme(string settingsFile, string themeMode)
    {
        try
        {
            var settings = XElement.Load(settingsFile);
            return (string?)settings.Element("ThemeMode") == themeMode ? settings : null;
        }
        catch (IOException)
        {
            // A save may briefly hold the file exclusively.
            return null;
        }
    }

    private static bool HasVisibleBounds(AutomationElement element)
    {
        var bounds = element.Current.BoundingRectangle;
        return !element.Current.IsOffscreen && !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0;
    }

    private static void VerifyActions(AutomationElement inspector, IntPtr first, IntPtr second)
    {
        Require(ReadNativeText(first, 103) == "Invocations: 0" && ReadNativeText(second, 103) == "Invocations: 0",
            "The native fixture's buttons must start unused.");
        Console.WriteLine("Invoking the selected Win32 button.");
        Invoke(GetAction(inspector, "UiaDesktopInvokeButton"));
        WaitUntil(() => ReadNativeText(second, 103) == "Invocations: 1", "one native button invocation on the selected window");

        var tree = GetControl(inspector, "UiaControlViewTree");
        SelectNode(WaitFor(() => FindByName(tree, "Edit"), "the native edit control"));
        Console.WriteLine("Checking the selected Win32 value editor.");
        var editor = WaitFor(() =>
        {
            var currentEditor = FindById(inspector, "UiaDesktopValueTextBox");
            var table = FindById(inspector, "UiaPropertiesTable");
            return currentEditor is { Current.IsEnabled: true } && table is not null
                   && HasVisibleBounds(currentEditor) && HasVisibleBounds(table)
                   && currentEditor.Current.BoundingRectangle.Bottom <= table.Current.BoundingRectangle.Top + 1
                ? currentEditor
                : null;
        }, "the visible native value editor above the property metadata");
        Console.WriteLine("Submitting a value after changing the native target.");
        ((ValuePattern)editor.GetCurrentPattern(ValuePattern.Pattern)).SetValue("Snoop wrote this value");
        var changed = new string('x', 256) + " original suffix";
        WriteNativeFixtureText(second, 101, changed);
        Invoke(GetAction(inspector, "UiaDesktopApplyValueButton"));
        WaitUntil(() => FindById(inspector, "UiaDesktopCurrentValue") is { } preview
                        && preview.Current.Name.StartsWith(new string('x', 32), StringComparison.Ordinal)
                        && FindById(inspector, "UiaDesktopValueTextBox") is { Current.IsEnabled: true } refreshedEditor
                        && ((ValuePattern)refreshedEditor.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Length == 0,
            "changed value details and an empty editor for the long previous value");
        Require(ReadNativeText(second, 101) == changed, "An action based on the old Inspector value must leave the external change intact.");
        Console.WriteLine("Applying a replacement to the freshly read native value.");
        editor = GetAction(inspector, "UiaDesktopValueTextBox");
        ((ValuePattern)editor.GetCurrentPattern(ValuePattern.Pattern)).SetValue("Snoop wrote this value");
        Invoke(GetAction(inspector, "UiaDesktopApplyValueButton"));
        WaitUntil(() => ReadNativeText(second, 101) == "Snoop wrote this value", "the native edit control to receive the new value");

        Console.WriteLine("Toggling the selected Win32 checkbox.");
        SelectNode(WaitFor(() => FindByName(tree, "Native test toggle"), "the native check box"));
        Invoke(GetAction(inspector, "UiaDesktopToggleButton"));
        WaitUntil(() => ReadNativeCheckState(second) == 1, "the native check box to toggle");

        Require(ReadNativeText(first, 101) == "Initial value" && ReadNativeText(first, 103) == "Invocations: 0"
                && ReadNativeCheckState(first) == 0 && ReadNativeText(second, 103) == "Invocations: 1",
            "UIA actions must affect only the selected window, and the invocation must run once.");
    }

    private static AutomationElement GetAction(AutomationElement inspector, string automationId)
        => WaitFor(() => FindById(inspector, automationId) is { Current.IsEnabled: true } action ? action : null,
            $"enabled UIA action {automationId}");

    private static void SelectNode(AutomationElement node)
        => ((SelectionItemPattern)node.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();

    private static string ReadNativeText(IntPtr parent, int controlId)
    {
        var buffer = new StringBuilder(512);
        var control = GetDlgItem(parent, controlId);
        Require(control != IntPtr.Zero
                && ReadControlText(control, 0x000D, (UIntPtr)buffer.Capacity, buffer, 2, 1000, out _) != IntPtr.Zero,
            $"Could not read the native fixture control {controlId}.");
        return buffer.ToString();
    }

    private static void WriteNativeFixtureText(IntPtr parent, int controlId, string value)
    {
        var control = GetDlgItem(parent, controlId);
        Require(control != IntPtr.Zero
                && ReadControlText(control, 0x000C, UIntPtr.Zero, new StringBuilder(value), 2, 1000, out var state) != IntPtr.Zero
                && state != UIntPtr.Zero,
            "Could not simulate an external change in the owned native fixture.");
    }

    private static ulong ReadNativeCheckState(IntPtr parent)
    {
        var control = GetDlgItem(parent, 102);
        var state = UIntPtr.Zero;
        Require(control != IntPtr.Zero
                && ReadControlState(control, 0x00F0, UIntPtr.Zero, IntPtr.Zero, 2, 1000, out state) != IntPtr.Zero,
            "Could not read the native fixture check box state.");
        return state.ToUInt64();
    }

    private static void VerifySelectedTree(AutomationElement inspector)
    {
        var tree = GetControl(inspector, "UiaControlViewTree");
        AutomationElement node;
        try
        {
            node = WaitFor(() => FindByName(tree, SecondButton), "the selected window's named UIA button");
        }
        catch (TimeoutException)
        {
            var status = FindById(inspector, "UiaInspectorStatus")?.Current.Name;
            var details = FindById(inspector, "UiaElementName")?.Current.Name;
            var labels = tree.FindAll(TreeScope.Descendants, Condition.TrueCondition)
                .Cast<AutomationElement>().Select(x => $"{x.Current.ControlType.ProgrammaticName}={x.Current.Name}");
            Console.Error.WriteLine($"UIA inspector status '{status}', selected name '{details}', tree nodes [{string.Join(", ", labels)}].");
            throw;
        }

        Require(FindByName(tree, FirstButton) is null, "The UIA tree included a sibling window in the same process.");
        SelectNode(node);
        WaitUntil(() => FindById(inspector, "UiaElementName") is { } detail
                        && detail.Current.Name.IndexOf(SecondButton, StringComparison.Ordinal) >= 0,
            "metadata for the selected provider element");
        Require(FindById(inspector, "UiaSupportedPatterns") is { } patterns
                && patterns.Current.Name.IndexOf("Invoke", StringComparison.Ordinal) >= 0,
            "The native button details must list its available Invoke pattern.");
    }

    private static void SelectOption(AutomationElement picker, Func<AutomationElement, bool> matches, string description)
    {
        var expand = (ExpandCollapsePattern)picker.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        try
        {
            var option = WaitFor(() =>
            {
                var candidates = picker.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
                return candidates.Cast<AutomationElement>().FirstOrDefault(matches);
            }, description);
            ((SelectionItemPattern)option.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        }
        finally
        {
            if (expand.Current.ExpandCollapseState == ExpandCollapseState.Expanded)
            {
                expand.Collapse();
            }
        }
    }

    private static void Invoke(AutomationElement control)
        => ((InvokePattern)control.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    private static AutomationElement GetControl(AutomationElement parent, string automationId)
        => WaitFor(() => FindById(parent, automationId), $"control {automationId}");

    private static AutomationElement? FindById(AutomationElement parent, string automationId)
        => parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));

    private static AutomationElement? FindByName(AutomationElement? parent, string namePart)
    {
        var nodes = parent?.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem));
        return nodes?.Cast<AutomationElement>()
            .FirstOrDefault(element => element.Current.Name.IndexOf(namePart, StringComparison.Ordinal) >= 0);
    }

    private static AutomationElement? FindWindowWithControl(Process process, string automationId)
        => NativeMethods.GetRootWindowsOfProcess(process.Id).Where(NativeMethods.IsWindowVisible)
            .Select(AutomationElement.FromHandle).FirstOrDefault(window => FindById(window, automationId) is not null);

    private static AutomationElement? FindInspector(Process process)
        => NativeMethods.GetRootWindowsOfProcess(process.Id).Where(NativeMethods.IsWindowVisible)
            .Select(AutomationElement.FromHandle).FirstOrDefault(window => window.Current.AutomationId == "UiaInspectorWindow");

    private static IntPtr? FindFixtureWindow(Process process, string title)
        => NativeMethods.GetRootWindowsOfProcess(process.Id).Where(NativeMethods.IsWindowVisible)
            .Where(window => NativeMethods.GetText(window) == title).Select(window => (IntPtr?)window).SingleOrDefault();

    private static T WaitFor<T>(Func<T?> find, string description)
        where T : class
    {
        T? found = null;
        WaitUntil(() => (found = find()) is not null, description);
        return found!;
    }

    private static IntPtr WaitFor(Func<IntPtr?> find, string description)
    {
        IntPtr? found = null;
        WaitUntil(() => (found = find()).HasValue, description);
        return found.GetValueOrDefault();
    }

    private static void WaitUntil(Func<bool> condition, string description)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            try
            {
                if (condition())
                {
                    return;
                }
            }
            catch (ElementNotAvailableException)
            {
                // A popup or window can be recreated between the enumeration and the read.
            }

            Thread.Sleep(50);
        }
        while (elapsed.Elapsed < TimeSpan.FromSeconds(15));

        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private static Process Start(string path, string arguments)
        => Process.Start(new ProcessStartInfo(Path.GetFullPath(path), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException($"Could not start {Path.GetFileName(path)}.");

    private static void StopOwnedProcess(Process process)
    {
        if (!process.HasExited && (!process.CloseMainWindow() || !process.WaitForExit(3000)) && !process.HasExited)
        {
            process.Kill();
            process.WaitForExit(3000);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDlgItem(IntPtr parent, int controlId);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ReadControlText(IntPtr control, uint message, UIntPtr wparam, StringBuilder text, uint flags, uint timeout, out UIntPtr result);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr ReadControlState(IntPtr control, uint message, UIntPtr wparam, IntPtr lparam, uint flags, uint timeout, out UIntPtr result);
}
