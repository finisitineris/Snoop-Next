namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Snoop.Infrastructure;
using Snoop.Next.Localization;
using static Snoop.Host.SettingsSmoke.PropertyOriginFilterSmoke;

internal static partial class PackagedLauncherSmoke
{
    private static readonly TimeSpan disconnectUiBudget = TimeSpan.FromSeconds(8);

    private static void PrepareOtherLauncher(AppChooser other, Process target, string targetTitle)
    {
        other.Show();
        other.TargetSearch = targetTitle;
        AppChooser.RefreshCommand.Execute(null, other);
        var picker = ReadDisconnectPicker(other);
        var targetHandle = FindOwnedVisibleWindows(target.Id, targetTitle).Single();
        Await(() => FindDisconnectTarget(picker, target.Id, targetHandle) is not null,
            "The other launcher must discover the owned fixture before attaching.", disconnectUiBudget);
        picker.SelectedItem = FindDisconnectTarget(picker, target.Id, targetHandle);
        Await(() => picker.SelectedItem is WindowInfo row && row.HWnd == targetHandle,
            "The other launcher must select the exact owned fixture before attaching.", disconnectUiBudget);
        picker.IsDropDownOpen = false;
        other.WindowState = WindowState.Minimized;
    }

    private static void VerifyNativeDisconnect(AppChooser origin, AppChooser other, Process target, string targetTitle, IntPtr inspectorHandle)
    {
        var picker = ReadDisconnectPicker(origin);
        var initialSelection = picker.SelectedItem as WindowInfo
            ?? throw new InvalidOperationException("The originating picker must retain its selected target while inspecting.");
        if (initialSelection.OwningProcessId != target.Id || initialSelection.WindowTitle != targetTitle)
        {
            throw new InvalidOperationException("The picker must select the exact owned WPF window being inspected.");
        }

        var targetHandle = initialSelection.HWnd;
        var search = origin.TargetSearch;
        var languageTag = LocalizationManager.Default.LanguageTag;
        var disconnectLabel = LocalizationManager.Default.EffectiveLanguageTag == "zh-CN" ? "断开连接" : "Disconnect";
        var theme = string.Empty;
        WaitForDisconnectAutomation(() =>
        {
            theme = ReadDisconnectTheme(ReadDisconnectAutomationWindow(target, inspectorHandle));
            return theme.Length > 0;
        }, "reading the first Inspector's selected theme");
        EditDisconnectFixture(target, inspectorHandle);

        var otherPicker = ReadDisconnectPicker(other);
        var otherSelection = otherPicker.SelectedItem as WindowInfo;
        if (otherSelection is null || otherSelection.HWnd != targetHandle || otherSelection.OwningProcessId != target.Id)
        {
            throw new InvalidOperationException("The other launcher must retain the same WPF fixture selected before attaching.");
        }

        otherPicker.IsDropDownOpen = false;
        other.WindowState = WindowState.Minimized;
        picker.IsDropDownOpen = false;
        origin.WindowState = WindowState.Minimized;
        Await(() => other.WindowState == WindowState.Minimized && origin.WindowState == WindowState.Minimized,
            "Both launchers must start minimized before Disconnect.");

        InvokeDisconnectMenu(target, inspectorHandle, disconnectLabel);
        Await(() => !NativeMethods.IsWindow(inspectorHandle) && origin.IsVisible && origin.WindowState == WindowState.Normal
                    && picker.IsDropDownOpen && FindDisconnectTarget(picker, target.Id, targetHandle) is { } current
                    && !ReferenceEquals(current, initialSelection),
            "Disconnect must close the original Inspector and restore the originating launcher's refreshed picker.", disconnectUiBudget);
        if (picker.SelectedItem is not null || origin.WindowInfos.CurrentItem is not null
            || AppChooser.InspectCommand.CanExecute(null, origin) || AppChooser.MagnifyCommand.CanExecute(null, origin)
            || origin.TargetSearch != search || LocalizationManager.Default.LanguageTag != languageTag)
        {
            throw new InvalidOperationException("The returned picker must preserve its filter and language and require a new selection.");
        }

        if (!other.IsVisible || other.WindowState != WindowState.Minimized || otherPicker.IsDropDownOpen
            || !ReferenceEquals(otherPicker.SelectedItem, otherSelection) || other.TargetSearch != search)
        {
            throw new InvalidOperationException("Disconnect must leave the other launcher's minimized picker and its selection intact.");
        }

        if (target.HasExited || !FindOwnedVisibleWindows(target.Id, targetTitle).Contains(targetHandle))
        {
            throw new InvalidOperationException("The exact original target HWND must remain alive after Disconnect.");
        }

        var replacementHandle = AttachNativeInspector(origin, target, targetTitle);
        if (replacementHandle == inspectorHandle || NativeMethods.IsWindow(inspectorHandle))
        {
            throw new InvalidOperationException("Reattachment must open a fresh Inspector after the old one has been destroyed.");
        }

        SelectDisconnectSaveProperty(target, replacementHandle);
        var reopenedState = string.Empty;
        WaitForDisconnectAutomation(() =>
        {
            var inspector = ReadDisconnectAutomationWindow(target, replacementHandle);
            var editor = ReadSaveEnabledEditor(inspector, out var value);
            var undo = FindDisconnectControl(inspector, "UndoPropertyEditButton")?.Current.IsEnabled;
            var redo = FindDisconnectControl(inspector, "RedoPropertyEditButton")?.Current.IsEnabled;
            var reopenedTheme = ReadDisconnectTheme(inspector);
            reopenedState = $"Undo={undo?.ToString() ?? "missing"}, Redo={redo?.ToString() ?? "missing"}, "
                            + $"theme '{reopenedTheme}' compared to '{theme}', {value}";
            return undo == false && redo == false && reopenedTheme == theme && editor?.Current.ToggleState == ToggleState.Off;
        }, "checking fresh edit history, the same theme, and the committed value after reattachment", () => reopenedState);
        InvokeDisconnectMenu(target, replacementHandle, disconnectLabel);
        Await(() => !NativeMethods.IsWindow(replacementHandle) && picker.IsDropDownOpen,
            "The reattached Inspector must also return to the localized picker.", disconnectUiBudget);
        Console.WriteLine("PASS: native Disconnect returned only to its originating filtered picker, preserved appearance and the committed value, and reattached with fresh history.");
    }

    private static void SelectDisconnectSaveProperty(Process target, IntPtr inspectorHandle)
    {
        WaitForDisconnectAutomation(() =>
        {
            var inspector = ReadDisconnectAutomationWindow(target, inspectorHandle);
            var save = FindDisconnectControl(inspector, "SaveButton");
            if (ReadDisconnectPattern<SelectionItemPattern>(save, SelectionItemPattern.Pattern) is not { } item)
            {
                return false;
            }

            if (!item.Current.IsSelected)
            {
                item.Select();
            }

            return true;
        }, "selecting the owned SaveButton in the Inspector tree");
        WaitForDisconnectAutomation(() =>
        {
            var inspector = ReadDisconnectAutomationWindow(target, inspectorHandle);
            if (ReadDisconnectPattern<ValuePattern>(FindDisconnectControl(inspector, "PropertiesFilter"), ValuePattern.Pattern)
                is not { } filter)
            {
                return false;
            }

            filter.SetValue("IsEnabled");
            return true;
        }, "filtering the property grid to the SaveButton's IsEnabled property");
    }

    private static void EditDisconnectFixture(Process target, IntPtr inspectorHandle)
    {
        SelectDisconnectSaveProperty(target, inspectorHandle);
        var editorState = "the property list was not found";
        WaitForDisconnectAutomation(() =>
        {
            var editor = ReadSaveEnabledEditor(ReadDisconnectAutomationWindow(target, inspectorHandle), out editorState);
            if (editor is null || editor.Current.ToggleState != ToggleState.On)
            {
                return false;
            }

            editor.Toggle();
            return true;
        }, "editing IsEnabled in the Inspector's Boolean property editor", () => editorState);
        var historyState = string.Empty;
        WaitForDisconnectAutomation(() =>
        {
            var inspector = ReadDisconnectAutomationWindow(target, inspectorHandle);
            var undo = FindDisconnectControl(inspector, "UndoPropertyEditButton")?.Current.IsEnabled;
            var editor = ReadSaveEnabledEditor(inspector, out var value);
            historyState = $"Undo.IsEnabled={undo?.ToString() ?? "missing"}, {value}";
            return undo == true && editor?.Current.ToggleState == ToggleState.Off;
        }, "checking the real edit and the original Inspector's Undo entry", () => historyState);
    }

    private static TogglePattern? ReadSaveEnabledEditor(AutomationElement inspector, out string state)
    {
        var propertyList = FindDisconnectControl(inspector, "ListView");
        var row = propertyList is null ? null : FindDisconnectControl(propertyList, "IsEnabled");
        var selection = ReadDisconnectPattern<SelectionItemPattern>(row, SelectionItemPattern.Pattern);
        if (row is null || selection is null)
        {
            state = propertyList is null ? "the property list was not found" : "the IsEnabled row was unavailable";
            return null;
        }

        if (!selection.Current.IsSelected)
        {
            state = "the IsEnabled row was still being selected";
            selection.Select();
            return null;
        }

        var checkBox = FindDisconnectControl(row, "PART_CheckBox");
        var toggle = ReadDisconnectPattern<TogglePattern>(checkBox, TogglePattern.Pattern);
        if (checkBox is null || toggle is null)
        {
            state = "the selected row did not expose its Boolean value checkbox";
            return null;
        }

        var enabled = checkBox.Current.IsEnabled;
        state = $"the Boolean value checkbox reported enabled={enabled}, value={toggle.Current.ToggleState}";
        return enabled ? toggle : null;
    }

    private static void InvokeDisconnectMenu(Process target, IntPtr inspectorHandle, string localizedLabel)
    {
        WaitForDisconnectAutomation(() =>
        {
            var inspector = ReadDisconnectAutomationWindow(target, inspectorHandle);
            var file = FindDisconnectControl(inspector, "FileMenuItem");
            if (file is null || ReadDisconnectPattern<ExpandCollapsePattern>(file, ExpandCollapsePattern.Pattern) is not { } menu)
            {
                return false;
            }

            if (menu.Current.ExpandCollapseState != ExpandCollapseState.Expanded)
            {
                menu.Expand();
            }

            var disconnect = FindDisconnectControl(file, "DisconnectTargetItem")
                             ?? FindDisconnectControl(inspector, "DisconnectTargetItem");
            if (disconnect is null || disconnect.Current.Name != localizedLabel || !disconnect.Current.IsEnabled
                || ReadDisconnectPattern<InvokePattern>(disconnect, InvokePattern.Pattern) is not { } invoke)
            {
                return false;
            }

            invoke.Invoke();
            return true;
        }, "invoking the localized File menu Disconnect command");
    }

    private static ComboBox ReadDisconnectPicker(AppChooser chooser)
        => chooser.FindName("windowsComboBox") as ComboBox
           ?? throw new InvalidOperationException("Could not locate the launcher's target picker.");

    private static WindowInfo? FindDisconnectTarget(ComboBox picker, int fixtureId, IntPtr targetHandle)
        => picker.Items.OfType<WindowInfo>().SingleOrDefault(row => row.OwningProcessId == fixtureId && row.HWnd == targetHandle);

    private static string ReadDisconnectTheme(AutomationElement inspector)
        => ReadDisconnectPattern<SelectionPattern>(FindDisconnectControl(inspector, "ThemeComboBox"), SelectionPattern.Pattern) is { } theme
            ? theme.Current.GetSelection().SingleOrDefault()?.Current.Name ?? string.Empty
            : string.Empty;

    private static AutomationElement ReadDisconnectAutomationWindow(Process target, IntPtr handle)
    {
        if (target.HasExited || !NativeMethods.GetRootWindowsOfProcess(target.Id).Contains(handle))
        {
            throw new InvalidOperationException("The requested window must belong to the running, test-owned WPF fixture.");
        }

        var window = AutomationElement.FromHandle(handle);
        if (window.Current.ProcessId != target.Id)
        {
            throw new InvalidOperationException("UI Automation must remain scoped to the test-owned WPF fixture.");
        }

        return window;
    }

    private static AutomationElement? FindDisconnectControl(AutomationElement parent, string id)
        => parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));

    private static T? ReadDisconnectPattern<T>(AutomationElement? control, AutomationPattern pattern)
        where T : class
        => control is not null && control.TryGetCurrentPattern(pattern, out var result) ? result as T : null;

    private static void WaitForDisconnectAutomation(Func<bool> ready, string operation, Func<string>? describeWait = null)
    {
        // Use a background UI Automation client while the launcher's STA continues pumping messages.
        var request = Task.Run(() =>
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                try
                {
                    if (ready())
                    {
                        return;
                    }
                }
                catch (ElementNotAvailableException)
                {
                    // The control's peer can change as the workbench applies the selection or lays out a popup.
                }

                Thread.Sleep(40);
            }
            while (elapsed.Elapsed < disconnectUiBudget);

            var detail = describeWait is null ? "." : " (" + describeWait() + ").";
            throw new InvalidOperationException("Timed out " + operation + detail);
        });
        Await(() => request.IsCompleted, "UI Automation did not finish " + operation + ".",
            disconnectUiBudget + TimeSpan.FromSeconds(2));
        request.GetAwaiter().GetResult();
    }
}
