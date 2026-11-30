namespace Snoop.Windows;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Snoop.Data;
using Snoop.Infrastructure;
using Snoop.Localization;

public sealed partial class SnoopUI
{
    public static readonly RoutedCommand OpenCommandPaletteCommand = new(
        nameof(OpenCommandPaletteCommand),
        typeof(SnoopUI),
        new InputGestureCollection { new KeyGesture(Key.K, ModifierKeys.Control) });

    private static readonly KeyValuePair<WorkbenchDestination, string>[] paletteCommands =
    {
        new(WorkbenchDestination.Tree, "Workbench.ShowTree"),
        new(WorkbenchDestination.Properties, "Tab.Properties"),
        new(WorkbenchDestination.Diagnostics, "Tab.Diagnostics"),
        new(WorkbenchDestination.Events, "Tab.Events"),
        new(WorkbenchDestination.Preview, "Tab.Preview"),
        new(WorkbenchDestination.Output, "Tab.Output"),
        new(WorkbenchDestination.McpDashboard, "CommandPalette.McpDashboard"),
        new(WorkbenchDestination.Settings, "CommandPalette.Settings"),
    };

    private IInputElement? focusBeforeCommandPalette;

    protected override void OnDeactivated(EventArgs e)
    {
        this.ClosePreviewPicker(restoreFocus: false);
        this.WorkbenchCommandPalette.IsOpen = false;
        base.OnDeactivated(e);
    }

    private void HandleOpenCommandPalette(object sender, ExecutedRoutedEventArgs e)
    {
        if (this.WorkbenchCommandPalette.IsOpen)
        {
            this.WorkbenchCommandQuery.Focus();
            return;
        }

        this.focusBeforeCommandPalette = Keyboard.FocusedElement;
        this.WorkbenchCommandQuery.Clear();
        this.FilterWorkbenchCommands();
        this.WorkbenchCommandPalette.IsOpen = true;
    }

    private void FilterWorkbenchCommands()
    {
        var query = this.WorkbenchCommandQuery.Text.Trim();
        var localization = InspectorLocalization.Default;
        this.WorkbenchCommandResults.ItemsSource = paletteCommands
            .Select(command => new WorkbenchCommandMatch(command.Key, localization[command.Value]))
            .Where(command => command.Caption.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                && this.IsWorkbenchCommandAvailable(command.Destination))
            .ToArray();
        this.WorkbenchCommandResults.SelectedIndex = this.WorkbenchCommandResults.HasItems ? 0 : -1;
    }

    private void HandleCommandPaletteOpened(object? sender, EventArgs e)
    {
        // A Popup has a separate visual tree. Exclude its controls from target picking.
        SnoopPartsRegistry.AddSnoopVisualTreeRoot(this.CommandPaletteSurface);
        this.WorkbenchCommandQuery.Focus();
    }

    private void HandleCommandPaletteClosed(object? sender, EventArgs e)
    {
        SnoopPartsRegistry.RemoveSnoopVisualTreeRoot(this.CommandPaletteSurface);
        this.focusBeforeCommandPalette = null;
    }

    private void HandleCommandPalettePreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                var previousFocus = this.focusBeforeCommandPalette;
                this.WorkbenchCommandPalette.IsOpen = false;
                if (previousFocus is not null)
                {
                    Keyboard.Focus(previousFocus);
                }

                break;
            case Key.Enter:
                e.Handled = true;
                this.ExecuteWorkbenchCommand(this.WorkbenchCommandResults.SelectedItem);
                break;
            case Key.Down or Key.Up when this.WorkbenchCommandQuery.IsKeyboardFocusWithin:
                e.Handled = true;
                var results = this.WorkbenchCommandResults;
                if (results.HasItems)
                {
                    var step = e.Key == Key.Down ? 1 : -1;
                    results.SelectedIndex = Math.Min(results.Items.Count - 1, Math.Max(0, results.SelectedIndex + step));
                    results.ScrollIntoView(results.SelectedItem);
                }

                break;
        }
    }

    private void HandleCommandPaletteItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item)
        {
            e.Handled = true;
            this.ExecuteWorkbenchCommand(item.Content);
        }
    }

    private void ExecuteWorkbenchCommand(object? item)
    {
        if (item is not WorkbenchCommandMatch command)
        {
            return;
        }

        if (!IsLauncherDestination(command.Destination))
        {
            this.WorkbenchCommandPalette.IsOpen = false;
            this.NavigateToWorkbench(command.Destination);
            return;
        }

        using var launcherEvent = this.OpenLauncherCommandEvent(command.Destination);
        if (launcherEvent is null)
        {
            // The origin can close after the palette has listed its commands.
            this.FilterWorkbenchCommands();
            return;
        }

        if (this.IsActive)
        {
            NativeMethods.AllowSetForegroundWindow(this.LauncherProcessId);
        }

        this.WorkbenchCommandPalette.IsOpen = false;
        try
        {
            launcherEvent.Set();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogHelper.WriteWarning(ex);
        }
    }

    private static bool IsLauncherDestination(WorkbenchDestination destination)
        => destination is WorkbenchDestination.McpDashboard or WorkbenchDestination.Settings;

    private bool IsWorkbenchCommandAvailable(WorkbenchDestination destination)
    {
        if (!IsLauncherDestination(destination))
        {
            return true;
        }

        using var launcherEvent = this.OpenLauncherCommandEvent(destination);
        return launcherEvent is not null;
    }

    private EventWaitHandle? OpenLauncherCommandEvent(WorkbenchDestination destination)
    {
        if (this.LauncherReturnToken == Guid.Empty || this.LauncherProcessId <= 0)
        {
            return null;
        }

        var eventName = destination switch
        {
            WorkbenchDestination.McpDashboard => TransientSettingsData.GetLauncherMcpDashboardEventName(this.LauncherReturnToken),
            WorkbenchDestination.Settings => TransientSettingsData.GetLauncherSettingsEventName(this.LauncherReturnToken),
            _ => throw new ArgumentOutOfRangeException(nameof(destination)),
        };
        try
        {
            return EventWaitHandle.TryOpenExisting(eventName, out var launcherEvent) ? launcherEvent : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogHelper.WriteWarning(ex);
            return null;
        }
    }

    private enum WorkbenchDestination
    {
        Tree,
        Properties,
        Diagnostics,
        Events,
        Preview,
        Output,
        McpDashboard,
        Settings
    }

    private sealed class WorkbenchCommandMatch
    {
        public WorkbenchCommandMatch(WorkbenchDestination destination, string caption)
        {
            this.Destination = destination;
            this.Caption = caption;
        }

        public WorkbenchDestination Destination { get; }

        public string Caption { get; }
    }
}
