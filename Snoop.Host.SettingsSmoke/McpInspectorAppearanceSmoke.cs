namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.Linq;
using System.Windows.Automation;

internal static partial class McpDashboardSmoke
{
    private static void VerifyInspectorAppearanceWhileAttached(Process target, IntPtr inspectorWindow)
    {
        var searchedForSave = false;
        WaitForPackagedAutomation(() =>
        {
            var window = ReadOwnedAutomationWindow(target, inspectorWindow);
            var selection = ReadAppearancePattern<SelectionItemPattern>(FindAppearanceSaveRow(window), SelectionItemPattern.Pattern);
            if (selection is null)
            {
                // A new fixture can give logical focus to the Window, leaving SaveButton below collapsed rows.
                if (!searchedForSave && ReadAppearancePattern<ValuePattern>(
                        FindAutomationControl(window, "filterComboBox"), ValuePattern.Pattern) is { } treeFilter)
                {
                    treeFilter.SetValue(SaveButtonName);
                    searchedForSave = true;
                }

                return false;
            }

            if (!selection.Current.IsSelected)
            {
                selection.Select();
                return false;
            }

            return true;
        }, "the attached SaveButton to be selected in the Inspector's real tree");

        WaitForPackagedAutomation(() =>
        {
            var window = ReadOwnedAutomationWindow(target, inspectorWindow);
            var filter = ReadAppearancePattern<ValuePattern>(FindAutomationControl(window, "PropertiesFilter"), ValuePattern.Pattern);
            if (filter is null)
            {
                return false;
            }

            filter.SetValue("Content");
            return true;
        }, "the Inspector to filter the selected button's properties to Content");

        VerifyStableAppearance(chinese: false);
        InvokeAppearanceMenuItem(target, inspectorWindow, "WorkbenchLanguageMenu", "ChineseLanguageItem");
        VerifyStableAppearance(chinese: true);
        InvokeAppearanceMenuItem(target, inspectorWindow, "WorkbenchLanguageMenu", "EnglishLanguageItem");
        VerifyStableAppearance(chinese: false);

        foreach (var theme in new[] { (Value: "Light", Caption: "Light"), (Value: "Dark", Caption: "Dark"), (Value: "Auto", Caption: "System") })
        {
            SelectAppearanceTheme(target, inspectorWindow, theme.Value, theme.Caption);
            VerifyStableAppearance(chinese: false, window =>
            {
                var selected = ReadAppearancePattern<SelectionPattern>(
                    FindAutomationControl(window, "ThemeComboBox"), SelectionPattern.Pattern)?.Current.GetSelection().SingleOrDefault();
                return selected is not null && MatchesAppearanceTheme(selected, theme.Value, theme.Caption);
            }, " with theme " + theme.Caption);
        }

        InvokeAppearanceMenuItem(target, inspectorWindow, "WorkbenchDensityMenu", "ComfortableDensityItem");
        var comfortableHeight = 0d;
        VerifyStableAppearance(chinese: false, window =>
        {
            comfortableHeight = ReadAppearanceContentHeight(window);
            return comfortableHeight > 0;
        }, " with the comfortable row height");
        InvokeAppearanceMenuItem(target, inspectorWindow, "WorkbenchDensityMenu", "CompactDensityItem");
        VerifyStableAppearance(chinese: false, window =>
        {
            var height = ReadAppearanceContentHeight(window);
            return height > 0 && height < comfortableHeight - 1;
        }, " with a smaller compact property row");
        InvokeAppearanceMenuItem(target, inspectorWindow, "WorkbenchDensityMenu", "ComfortableDensityItem");
        VerifyStableAppearance(chinese: false, window => Math.Abs(ReadAppearanceContentHeight(window) - comfortableHeight) < 1,
            " with the original comfortable property row height restored");
        Console.WriteLine("MCP packaged smoke: the attached Inspector switched locale, theme and density without losing its selected button, property filter or Undo history.");

        void VerifyStableAppearance(bool chinese, Func<AutomationElement, bool>? verifyChangedControl = null, string detail = "")
        {
            var language = chinese ? "Chinese" : "English";
            var treeLabel = chinese ? "树模式" : "Tree mode";
            var undoLabel = chinese ? "撤销属性编辑" : "Undo property edit";
            var observed = "the Inspector controls were unavailable";
            var expected = "the selected SaveButton, untranslated Content filter and usable Undo in " + language + detail;
            try
            {
                WaitForPackagedAutomation(() =>
                {
                    var window = ReadOwnedAutomationWindow(target, inspectorWindow);
                    var undo = FindAutomationControl(window, "UndoPropertyEditButton");
                    var selection = ReadAppearancePattern<SelectionItemPattern>(FindAppearanceSaveRow(window), SelectionItemPattern.Pattern);
                    var filter = ReadAppearancePattern<ValuePattern>(FindAutomationControl(window, "PropertiesFilter"), ValuePattern.Pattern);
                    var content = FindAppearanceContentRow(window);
                    var selected = selection?.Current.IsSelected;
                    var undoEnabled = undo?.Current.IsEnabled;
                    var undoName = undo?.Current.Name;
                    var treeName = FindAutomationControl(window, "TreeTypeComboBox")?.Current.Name;
                    var filterText = filter?.Current.Value;
                    var propertyId = content?.Current.AutomationId;
                    var height = content?.Current.BoundingRectangle.Height;
                    observed = $"SaveButton selected={selected}, Undo enabled={undoEnabled}, Undo name='{undoName}', "
                               + $"tree label='{treeName}', filter='{filterText}', Content ID='{propertyId}', "
                               + $"name='{content?.Current.Name}', height={height}, offscreen={content?.Current.IsOffscreen}";
                    return selected == true && undoEnabled == true && undoName == undoLabel && treeName == treeLabel
                           && filterText == "Content" && propertyId == "Content" && height > 0
                           && (verifyChangedControl is null || verifyChangedControl(window));
                }, expected);
            }
            catch (TimeoutException ex)
            {
                throw new InvalidOperationException(ex.Message + " Observed " + observed + ".", ex);
            }
        }
    }

    private static void InvokeAppearanceMenuItem(Process target, IntPtr inspectorWindow, string submenuId, string itemId)
    {
        WaitForPackagedAutomation(() =>
        {
            var window = ReadOwnedAutomationWindow(target, inspectorWindow);
            var settings = FindAutomationControl(window, "WorkbenchSettingsMenu");
            if (settings is null || !ExpandAppearanceMenu(settings))
            {
                return false;
            }

            var submenu = FindAutomationControl(settings, submenuId) ?? FindAutomationControl(window, submenuId);
            if (submenu is null || !ExpandAppearanceMenu(submenu))
            {
                return false;
            }

            var item = FindAutomationControl(submenu, itemId) ?? FindAutomationControl(window, itemId);
            var invoke = ReadAppearancePattern<InvokePattern>(item, InvokePattern.Pattern);
            if (item?.Current.IsEnabled != true || invoke is null)
            {
                return false;
            }

            invoke.Invoke();
            return true;
        }, "the Inspector's Settings menu action " + itemId);
    }

    private static bool ExpandAppearanceMenu(AutomationElement menu)
    {
        var expand = ReadAppearancePattern<ExpandCollapsePattern>(menu, ExpandCollapsePattern.Pattern);
        if (expand is null)
        {
            return false;
        }

        if (expand.Current.ExpandCollapseState != ExpandCollapseState.Expanded)
        {
            expand.Expand();
        }

        return true;
    }

    private static void SelectAppearanceTheme(Process target, IntPtr inspectorWindow, string value, string caption)
    {
        WaitForPackagedAutomation(() =>
        {
            var window = ReadOwnedAutomationWindow(target, inspectorWindow);
            var selector = FindAutomationControl(window, "ThemeComboBox");
            var dropdown = ReadAppearancePattern<ExpandCollapsePattern>(selector, ExpandCollapsePattern.Pattern);
            if (selector is null || dropdown is null)
            {
                return false;
            }

            if (dropdown.Current.ExpandCollapseState != ExpandCollapseState.Expanded)
            {
                dropdown.Expand();
            }

            var option = selector.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
                .Cast<AutomationElement>().FirstOrDefault(item => MatchesAppearanceTheme(item, value, caption));
            var selection = ReadAppearancePattern<SelectionItemPattern>(option, SelectionItemPattern.Pattern);
            if (selection is null)
            {
                return false;
            }

            selection.Select();
            dropdown.Collapse();
            return true;
        }, "the Inspector to select the " + caption + " theme");
    }

    private static bool MatchesAppearanceTheme(AutomationElement option, string value, string caption)
        => option.Current.Name == caption || option.Current.Name == value || option.Current.AutomationId == value;

    private static AutomationElement? FindAppearanceSaveRow(AutomationElement inspector)
        => FindAutomationControl(inspector, "Tree") is { } tree ? FindAutomationControl(tree, SaveButtonName) : null;

    private static AutomationElement? FindAppearanceContentRow(AutomationElement inspector)
        => FindAutomationControl(inspector, "ListView") is { } propertyList ? FindAutomationControl(propertyList, "Content") : null;

    private static double ReadAppearanceContentHeight(AutomationElement inspector)
        => FindAppearanceContentRow(inspector)?.Current.BoundingRectangle.Height ?? 0;

    private static T? ReadAppearancePattern<T>(AutomationElement? element, AutomationPattern pattern)
        where T : class
        => element is not null && element.TryGetCurrentPattern(pattern, out var result) ? result as T : null;
}
