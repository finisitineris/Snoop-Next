namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using Snoop;
using Snoop.Infrastructure;
using static Snoop.Host.SettingsSmoke.PropertyOriginFilterSmoke;

internal static partial class PackagedLauncherSmoke
{
    private static IntPtr VerifyNativeAttachment(AppChooser chooser, Process target, string targetTitle)
    {
        var inspectorHandle = AttachNativeInspector(chooser, target, targetTitle);
        var verification = Task.Run(() => VerifyInitialInspectorSelection(target.Id, inspectorHandle));
        Await(() => verification.IsCompleted, "The packaged Inspector must answer UI Automation.", TimeSpan.FromSeconds(12));
        verification.GetAwaiter().GetResult();
        Console.WriteLine("PASS: native Launcher Attach showed progress and opened a three-column workbench with SaveButton selected.");
        return inspectorHandle;
    }

    private static IntPtr AttachNativeInspector(AppChooser chooser, Process target, string targetTitle)
    {
        var targetId = target.Id;
        var targetHandle = IntPtr.Zero;
        Await(() => (targetHandle = FindOwnedVisibleWindows(targetId, targetTitle).SingleOrDefault()) != IntPtr.Zero,
            "The test-owned fixture must expose its exact titled window.", TimeSpan.FromSeconds(10));
        chooser.TargetSearch = targetTitle;
        chooser.Refresh();

        var picker = (ComboBox)chooser.FindName("windowsComboBox");
        var attach = (Button)chooser.FindName("InspectTargetButton");
        var progress = (ProgressBar)chooser.FindName("AttachProgress");
        WindowInfo? row = null;
        Await(() => (row = picker.Items.OfType<WindowInfo>().SingleOrDefault(window => window.OwningProcessId == targetId
                      && window.HWnd == targetHandle)) is not null,
            "The Launcher picker must discover the exact fixture process and window.", TimeSpan.FromSeconds(10));
        picker.SelectedItem = row;
        // The test selects programmatically, so there is no input event to refresh routed commands.
        CommandManager.InvalidateRequerySuggested();
        Await(() => ReferenceEquals(chooser.WindowInfos.CurrentItem, row) && attach.IsEnabled,
            "Selecting the fixture must enable the ordinary Launcher Attach button.");

        var inspectorTitle = targetTitle + " — Snoop Next";
        var existingInspectors = FindOwnedVisibleWindows(targetId, inspectorTitle).ToArray();
        var inspectorHandle = IntPtr.Zero;
        var sawProgress = false;
        void ObserveProgress(object sender, DependencyPropertyChangedEventArgs args)
            => sawProgress |= chooser.IsAttaching && progress.IsVisible;

        progress.IsVisibleChanged += ObserveProgress;
        try
        {
            var peer = UIElementAutomationPeer.CreatePeerForElement(attach);
            if (peer?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            {
                throw new InvalidOperationException("The Launcher Attach button must expose its normal invoke action.");
            }

            invoke.Invoke();
            Await(() => sawProgress, "Native attachment must briefly show the Launcher progress indicator.");
            Await(() => !chooser.IsAttaching && !progress.IsVisible && picker.IsEnabled && attach.IsEnabled
                        && ReferenceEquals(chooser.WindowInfos.CurrentItem, row)
                        && (inspectorHandle = FindOwnedVisibleWindows(targetId, inspectorTitle)
                            .SingleOrDefault(window => !existingInspectors.Contains(window))) != IntPtr.Zero,
                "Native attachment must finish and open a new Inspector in the selected fixture process.", TimeSpan.FromSeconds(20));
            return inspectorHandle;
        }
        finally
        {
            progress.IsVisibleChanged -= ObserveProgress;
        }
    }

    private static IEnumerable<IntPtr> FindOwnedVisibleWindows(int processId, string title)
        => NativeMethods.GetRootWindowsOfProcess(processId)
            .Where(window => NativeMethods.IsWindowVisible(window) && NativeMethods.GetText(window) == title);

    private static void VerifyInitialInspectorSelection(int targetId, IntPtr inspectorHandle)
    {
        // UI Automation can call back into WPF while the client reads a remote window.
        var elapsed = Stopwatch.StartNew();
        do
        {
            try
            {
                var inspector = AutomationElement.FromHandle(inspectorHandle);
                if (inspector.Current.ProcessId != targetId)
                {
                    throw new InvalidOperationException("The Inspector HWND must belong to the attached fixture process.");
                }

                var tree = FindVisibleAttachmentControl(inspector, "Tree");
                var preview = FindVisibleAttachmentControl(inspector, "WorkbenchPreviewPickerButton");
                var properties = FindVisibleAttachmentControl(inspector, "ListView");
                if (tree is not null && preview is not null && properties is not null
                    && tree.Current.BoundingRectangle.Left < preview.Current.BoundingRectangle.Left
                    && preview.Current.BoundingRectangle.Left < properties.Current.BoundingRectangle.Left
                    && FindVisibleAttachmentControl(tree, "SaveButton") is { } save
                    && save.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern)
                    && ((SelectionItemPattern)pattern).Current.IsSelected)
                {
                    return;
                }
            }
            catch (ElementNotAvailableException)
            {
                // WPF can rebuild the selected tree row while loading the new Inspector.
            }

            Thread.Sleep(50);
        }
        while (elapsed.Elapsed < TimeSpan.FromSeconds(8));

        throw new InvalidOperationException("The attached Inspector must show the tree, preview and properties columns with SaveButton already selected.");
    }

    private static AutomationElement? FindVisibleAttachmentControl(AutomationElement root, string automationId)
        => root.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, automationId),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
}
