namespace Snoop;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Snoop.Core;
using Snoop.Infrastructure;
using Snoop.Next.Localization;
using Snoop.Windows;

internal sealed partial class UiaInspectorWindow : SnoopBaseWindow
{
    private readonly string targetTitle;
    private readonly UiaDesktopClient session;
    private readonly HashSet<CancellationTokenSource> treeReads = new();
    private CancellationTokenSource? selectionRead;
    private CancellationTokenSource? actionRequest;
    private UiaDesktopElement? selectedElement;
    private long treeGeneration;
    private bool connected = true;
    private bool refreshing;
    private bool closed;

    public UiaInspectorWindow(string targetTitle, UiaDesktopClient session)
    {
        this.targetTitle = targetTitle;
        this.session = session;

        this.InitializeComponent();
        this.ValueTextBox.MaxLength = UiaDesktopProtocol.MaximumActionValueLength;
        this.UpdateLocalizedContent();

        this.session.Disconnected += this.HandleSessionDisconnected;
        SystemEvents.UserPreferenceChanged += this.HandleSystemPreferenceChanged;
        LocalizationManager.Default.PropertyChanged += this.HandleLanguageChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        this.closed = true;
        this.ReleaseSession();
        SystemEvents.UserPreferenceChanged -= this.HandleSystemPreferenceChanged;
        LocalizationManager.Default.PropertyChanged -= this.HandleLanguageChanged;
        base.OnClosed(e);
    }

    private void HandleLoaded(object sender, RoutedEventArgs e)
    {
        this.Loaded -= this.HandleLoaded;
        if (this.connected)
        {
            this.ShowRoot(this.session.Root, focusTree: true);
        }
    }

    private async void HandleRefresh(object sender, RoutedEventArgs e) => await this.RefreshAsync();

    private void HandleDisconnect(object sender, RoutedEventArgs e) => this.Close();

    private void HandleNavigateTree(object sender, RoutedEventArgs e)
    {
        if (this.ControlViewTree.SelectedItem is TreeViewItem item)
        {
            item.BringIntoView();
            item.Focus();
        }
        else
        {
            this.ControlViewTree.Focus();
        }
    }

    private void HandleNavigateProperties(object sender, RoutedEventArgs e) => this.ElementDetails.Focus();

    private void HandleSetDensity(object sender, RoutedEventArgs e)
    {
        var settings = Core.Settings.Default;
        if (sender is MenuItem { Tag: string density } && settings.WorkbenchDensity != density)
        {
            settings.WorkbenchDensity = density;
            SaveAppearance(theme: null, density);
        }
    }

    private void HandleThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        var settings = Core.Settings.Default;
        if (this.IsLoaded
            && sender is ComboBox { SelectedItem: ComboBoxItem { Tag: ThemeMode theme } }
            && settings.ThemeMode != theme)
        {
            settings.ThemeMode = theme;
            SaveAppearance(theme, density: null);
        }
    }

    private static void SaveAppearance(ThemeMode? theme, string? density)
    {
        try
        {
            Core.Settings.Default.SaveWorkbenchAppearance(theme, density);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogHelper.WriteError(exception);
        }
    }

    private async void HandlePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await this.RefreshAsync();
        }
    }

    private async Task RefreshAsync()
    {
        if (!this.connected || this.refreshing)
        {
            return;
        }

        this.refreshing = true;
        var focusTree = this.ControlViewTree.IsKeyboardFocusWithin;
        var generation = ++this.treeGeneration;
        this.CancelPendingReads();
        this.ClearTree();
        SetLocalizedText(this.InspectorStatus, "Refreshing");

        var reply = await this.session.RefreshAsync();
        if (!this.IsCurrent(generation))
        {
            return;
        }

        this.refreshing = false;
        if (this.HandleTerminalReply(reply))
        {
            return;
        }

        if (reply.Error is not null || reply.Element is null)
        {
            SetLocalizedText(this.InspectorStatus, ReadErrorKey(reply.Error));
            return;
        }

        this.ShowRoot(reply.Element, focusTree);
    }

    private void ShowRoot(UiaDesktopElement element, bool focusTree)
    {
        var root = CreateTreeItem(element);
        this.ControlViewTree.Items.Add(root);
        this.ControlViewTree.UpdateLayout();
        root.IsSelected = true;
        root.IsExpanded = true;
        if (focusTree)
        {
            root.Focus();
        }
    }

    private static TreeViewItem CreateTreeItem(UiaDesktopElement element)
    {
        var controlType = element.ControlType.StartsWith("ControlType.", StringComparison.Ordinal)
            ? element.ControlType.Substring("ControlType.".Length)
            : element.ControlType;
        var label = string.IsNullOrWhiteSpace(element.Name) ? element.AutomationId : element.Name;
        var header = string.IsNullOrWhiteSpace(label) ? controlType : $"{controlType} · {label.Replace('\r', ' ').Replace('\n', ' ')}";
        var item = new TreeViewItem
        {
            Header = header,
            Tag = new TreeNode(element.ElementId),
        };
        AutomationProperties.SetName(item, header);
        item.Items.Add(new TreeViewItem { Visibility = Visibility.Collapsed, Focusable = false, IsEnabled = false });
        return item;
    }

    private async void HandleExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { Tag: TreeNode { FirstPage: true } node } item)
        {
            await this.ReadPageAsync(item, node);
        }

        this.UpdateLoadMoreButton();
    }

    private void HandleCollapsed(object sender, RoutedEventArgs e) => this.UpdateLoadMoreButton();

    private async void HandleLoadMore(object sender, RoutedEventArgs e)
    {
        if (this.ControlViewTree.SelectedItem is TreeViewItem { IsExpanded: true, Tag: TreeNode { CanRead: true } node } item)
        {
            item.Focus();
            await this.ReadPageAsync(item, node);
        }
    }

    private async Task ReadPageAsync(TreeViewItem item, TreeNode node)
    {
        if (!this.connected || this.refreshing || !node.CanRead)
        {
            return;
        }

        var generation = this.treeGeneration;
        node.Loading = true;
        this.UpdateLoadMoreButton();
        SetLocalizedText(this.InspectorStatus, "ReadingChildren");

        using var cancellation = new CancellationTokenSource();
        this.treeReads.Add(cancellation);
        UiaDesktopReply reply;
        try
        {
            reply = await this.session.ReadChildrenAsync(node.ElementId, node.Cursor, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            this.treeReads.Remove(cancellation);
        }

        if (!this.IsCurrent(generation))
        {
            return;
        }

        node.Loading = false;
        if (this.HandleTerminalReply(reply))
        {
            return;
        }

        if (reply.Error is { } error)
        {
            node.ReadFailed = true;
            node.NeedsRefresh = error is "STALE_HANDLE" or "INVALID_CURSOR" or "RESOURCE_LIMIT";
            SetLocalizedText(this.InspectorStatus, ReadErrorKey(error));
            this.UpdateLoadMoreButton();
            return;
        }

        if (node.FirstPage)
        {
            item.Items.Clear();
            node.FirstPage = false;
        }

        // The first page may include the branch itself. Continuation pages contain its immediate children.
        foreach (var child in reply.Nodes)
        {
            if (string.Equals(child.ParentId, node.ElementId, StringComparison.Ordinal))
            {
                item.Items.Add(CreateTreeItem(child));
            }
        }

        node.ReadFailed = false;
        node.Cursor = reply.NextCursor;
        if (reply.ForeignProcessSubtreeSkipped == true)
        {
            this.ForeignSubtreeWarning.Visibility = Visibility.Visible;
        }

        SetLocalizedText(this.InspectorStatus, node.Cursor is null ? "Ready" : "Partial");
        this.UpdateLoadMoreButton();
    }

    private async void HandleSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        this.CancelSelectionRead();
        if (this.actionRequest is { } action)
        {
            action.Cancel();
        }
        else
        {
            this.ShowActionMessage(null);
        }

        this.UpdateLoadMoreButton();
        if (!this.connected || this.refreshing || e.NewValue is not TreeViewItem { Tag: TreeNode node })
        {
            this.ShowDetailsMessage(null);
            return;
        }

        await this.ReadSelectionAsync(node);
    }

    private async Task ReadSelectionAsync(TreeNode node)
    {
        this.ShowDetailsMessage("ReadingElement");
        var generation = this.treeGeneration;
        using var cancellation = new CancellationTokenSource();
        this.selectionRead = cancellation;
        UiaDesktopReply reply;
        try
        {
            reply = await this.session.InspectAsync(node.ElementId, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(this.selectionRead, cancellation))
            {
                this.selectionRead = null;
            }
        }

        if (!this.IsCurrent(generation))
        {
            return;
        }

        if (this.HandleTerminalReply(reply))
        {
            return;
        }

        if (cancellation.IsCancellationRequested)
        {
            return;
        }

        if (reply.Error is not null || reply.Element is null)
        {
            this.ShowDetailsMessage(ReadErrorKey(reply.Error));
            return;
        }

        this.selectedElement = reply.Element;
        this.UpdateLocalizedContent();
        this.UpdateActionControls();
        this.ValueTextBox.Text = this.ValueEditor.Visibility == Visibility.Visible && !reply.Element.ValueTruncated
            ? reply.Element.Value ?? string.Empty : string.Empty;
        this.DetailsStatus.Visibility = Visibility.Collapsed;
        this.MetadataPanel.Visibility = Visibility.Visible;
    }

    private async void HandleInvoke(object sender, RoutedEventArgs e) => await this.ApplyActionAsync("invoke");

    private async void HandleToggle(object sender, RoutedEventArgs e) => await this.ApplyActionAsync("toggle");

    private async void HandleApplyValue(object sender, RoutedEventArgs e) => await this.ApplyActionAsync("set_value", this.ValueTextBox.Text);

    private async Task ApplyActionAsync(string operation, string? value = null)
    {
        if (!this.connected || this.closed || this.refreshing || this.actionRequest is not null
            || this.selectedElement is not { } element || GetActionState(element, operation) is not { } expectedState
            || this.ControlViewTree.SelectedItem is not TreeViewItem { Tag: TreeNode node }
            || node.ElementId != element.ElementId)
        {
            return;
        }

        var generation = this.treeGeneration;
        using var cancellation = new CancellationTokenSource();
        this.actionRequest = cancellation;
        if (this.ActionPanel.IsKeyboardFocusWithin)
        {
            // The details pane remains focusable while the action controls are disabled and refreshed.
            this.ElementDetails.Focus();
        }

        this.UpdateActionControls();
        this.ShowActionMessage("ApplyingAction");
        UiaDesktopReply reply;
        try
        {
            reply = await this.session.ApplyActionAsync(operation, element.ElementId, expectedState, value, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            this.ShowActionMessage(null);
            return;
        }
        finally
        {
            this.actionRequest = null;
            this.UpdateActionControls();
        }

        if (this.closed)
        {
            return;
        }

        var isCurrentSelection = this.IsCurrent(generation) && ReferenceEquals(this.selectedElement, element);
        var terminal = this.HandleTerminalReply(reply);
        var actionError = reply.Error;
        this.ShowActionMessage(actionError == UiaDesktopProtocol.ActionOutcomeUnknown ? "ActionOutcomeUnknown"
            : isCurrentSelection ? ActionStatusKey(actionError) : null);
        if (terminal || !isCurrentSelection)
        {
            return;
        }

        await this.ReadSelectionAsync(node);
    }

    private void UpdateActionControls()
    {
        this.InvokeButton.Visibility = ToVisibility(GetActionState(this.selectedElement, "invoke") is not null);
        this.ToggleButton.Visibility = ToVisibility(GetActionState(this.selectedElement, "toggle") is not null);
        this.ValueEditor.Visibility = ToVisibility(GetActionState(this.selectedElement, "set_value") is not null);
        this.ActionPanel.Visibility = ToVisibility(this.InvokeButton.Visibility == Visibility.Visible
            || this.ToggleButton.Visibility == Visibility.Visible || this.ValueEditor.Visibility == Visibility.Visible);
        this.ActionPanel.IsEnabled = this.actionRequest is null;
    }

    private static string? GetActionState(UiaDesktopElement? element, string action)
    {
        if (element is not { IsEnabled: true, IsPassword: false })
        {
            return null;
        }

        var state = action switch
        {
            "invoke" when Array.IndexOf(element.Patterns, "Invoke") >= 0 => element.InvokeActionState,
            "toggle" when Array.IndexOf(element.Patterns, "Toggle") >= 0 => element.ToggleActionState,
            "set_value" when element.IsReadOnly == false && Array.IndexOf(element.Patterns, "Value") >= 0 => element.SetValueActionState,
            _ => null,
        };
        return UiaDesktopProtocol.IsValidActionState(state) ? state : null;
    }

    private void ShowActionMessage(string? key)
    {
        this.ActionStatus.Visibility = ToVisibility(key is not null);
        if (key is not null)
        {
            SetLocalizedText(this.ActionStatus, key);
        }
    }

    private void UpdateLoadMoreButton()
    {
        if (this.connected && !this.refreshing
            && this.ControlViewTree.SelectedItem is TreeViewItem { IsExpanded: true, Tag: TreeNode { CanRead: true } node })
        {
            var key = node.ReadFailed ? "RetryChildren" : "LoadMore";
            this.LoadMoreButton.SetBinding(ContentControl.ContentProperty, new LocExtension("UiaInspector." + key).CreateBinding());
            this.LoadMoreButton.Visibility = Visibility.Visible;
        }
        else
        {
            this.LoadMoreButton.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowDetailsMessage(string? key)
    {
        this.selectedElement = null;
        this.ValueTextBox.Clear();
        this.UpdateLocalizedContent();
        this.UpdateActionControls();
        this.MetadataPanel.Visibility = Visibility.Collapsed;
        this.DetailsStatus.Visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
        if (key is not null)
        {
            SetLocalizedText(this.DetailsStatus, key);
        }
    }

    private void UpdateLocalizedContent()
    {
        var localization = LocalizationManager.Default;
        this.Title = localization.Format("UiaInspector.WindowTitle", this.targetTitle);
        this.TargetHeading.Text = this.targetTitle;
        this.SelectionHeading.Text = this.ControlViewTree.SelectedItem is TreeViewItem { Header: string heading }
            ? heading : localization["UiaInspector.NoSelection"];
        var element = this.selectedElement;
        this.ElementNameValue.Text = FormatValue(element?.Name);
        this.ElementAutomationIdValue.Text = FormatValue(element?.AutomationId);
        this.ElementClassNameValue.Text = FormatValue(element?.ClassName);
        this.ElementControlTypeValue.Text = FormatValue(element?.ControlType);
        this.ElementFrameworkIdValue.Text = FormatValue(element?.FrameworkId);
        this.ElementIsEnabledValue.Text = FormatBoolean(element?.IsEnabled);
        this.ElementIsOffscreenValue.Text = FormatBoolean(element?.IsOffscreen);
        this.ElementIsPasswordValue.Text = FormatBoolean(element?.IsPassword);
        this.CurrentValueLabel.Visibility = this.CurrentValueText.Visibility = ToVisibility(element?.Value is not null);
        this.CurrentValueLabel.Text = localization[element?.ValueTruncated == true ? "UiaInspector.CurrentValuePreview" : "UiaInspector.CurrentValue"];
        this.CurrentValueText.Text = element?.Value is { Length: > 0 } value ? value : localization["UiaInspector.EmptyValue"];
        this.ReadOnlyLabel.Visibility = this.ReadOnlyText.Visibility = ToVisibility(element?.IsReadOnly.HasValue == true);
        this.ReadOnlyText.Text = FormatBoolean(element?.IsReadOnly);
        this.ToggleStateLabel.Visibility = this.ToggleStateText.Visibility = ToVisibility(element?.ToggleState is not null);
        this.ToggleStateText.Text = element?.ToggleState switch
        {
            "On" => localization["UiaInspector.ToggleOn"],
            "Off" => localization["UiaInspector.ToggleOff"],
            "Indeterminate" => localization["UiaInspector.ToggleIndeterminate"],
            _ => element?.ToggleState ?? string.Empty,
        };
        this.SupportedPatternsValue.Text = element is null ? string.Empty
            : element.Patterns.Length > 0 ? string.Join(", ", element.Patterns)
            : localization["UiaInspector.NoPatterns"];

        string FormatValue(string? value) => element is null ? string.Empty
            : string.IsNullOrWhiteSpace(value) ? localization["UiaInspector.EmptyValue"] : value!;

        string FormatBoolean(bool? value) => value.HasValue
            ? localization[value.Value ? "UiaInspector.Yes" : "UiaInspector.No"] : string.Empty;
    }

    private void HandleLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "Item[]")
        {
            this.UpdateLocalizedContent();
        }
    }

    private void HandleSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle
            && !this.Dispatcher.HasShutdownStarted)
        {
            this.Dispatcher.InvokeAsync(() =>
            {
                if (!this.closed && Core.Settings.Default.ThemeMode == Core.ThemeMode.Auto)
                {
                    ThemeManager.Current.ApplyTheme(Core.ThemeMode.Auto, this);
                }
            });
        }
    }

    private void HandleSessionDisconnected(object? sender, EventArgs e)
    {
        if (!this.Dispatcher.HasShutdownStarted)
        {
            this.Dispatcher.InvokeAsync(() => this.MarkDisconnected(DisconnectErrorKey(this.session.DisconnectionError)));
        }
    }

    private bool HandleTerminalReply(UiaDesktopReply reply)
    {
        if (reply.Terminal || reply.Error is "TARGET_EXITED" or UiaDesktopProtocol.WindowNotFound
                                      or "TARGET_NOT_ATTACHED" or UiaDesktopProtocol.HostUnavailable)
        {
            this.MarkDisconnected(DisconnectErrorKey(reply.Error));
            return true;
        }

        return false;
    }

    private static string DisconnectErrorKey(string? error) => error switch
    {
        "TARGET_EXITED" or UiaDesktopProtocol.WindowNotFound => "TargetUnavailable",
        UiaDesktopProtocol.Timeout => "DisconnectedTimeout",
        _ => "Disconnected",
    };

    private void MarkDisconnected(string key)
    {
        if (!this.connected || this.closed)
        {
            return;
        }

        this.ReleaseSession();
        this.ClearTree();
        this.RefreshButton.IsEnabled = false;
        SetLocalizedText(this.InspectorStatus, key);
    }

    private void ReleaseSession()
    {
        if (this.connected)
        {
            this.connected = false;
            this.CancelPendingReads();
            this.actionRequest?.Cancel();
            this.session.Disconnected -= this.HandleSessionDisconnected;
            this.session.Dispose();
        }
    }

    private void CancelPendingReads()
    {
        this.CancelSelectionRead();
        // A canceled read can leave the collection as its await completes.
        foreach (var cancellation in new List<CancellationTokenSource>(this.treeReads))
        {
            cancellation.Cancel();
        }
    }

    private void CancelSelectionRead()
    {
        var cancellation = this.selectionRead;
        this.selectionRead = null;
        cancellation?.Cancel();
    }

    private void ClearTree()
    {
        this.ControlViewTree.Items.Clear();
        this.ForeignSubtreeWarning.Visibility = Visibility.Collapsed;
        this.ShowDetailsMessage(null);
        this.UpdateLoadMoreButton();
    }

    private bool IsCurrent(long generation) => this.connected && !this.closed && generation == this.treeGeneration;

    private static void SetLocalizedText(TextBlock target, string key)
        => target.SetBinding(TextBlock.TextProperty, new LocExtension("UiaInspector." + key).CreateBinding());

    private static Visibility ToVisibility(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static string ActionStatusKey(string? error) => error switch
    {
        null => "ActionApplied",
        "TARGET_CHANGED" => "ActionTargetChanged",
        "ELEMENT_NOT_ENABLED" or "UNSUPPORTED" => "ActionUnavailable",
        "STALE_HANDLE" or "RESOURCE_LIMIT" or "ACCESS_DENIED" or "PERMISSION_DENIED" or UiaDesktopProtocol.Timeout => ReadErrorKey(error),
        _ => "ActionFailed",
    };

    private static string ReadErrorKey(string? error) => error switch
    {
        UiaDesktopProtocol.Timeout => "Timeout",
        "STALE_HANDLE" or "INVALID_CURSOR" => "StaleElement",
        "RESOURCE_LIMIT" => "ResourceLimit",
        "ACCESS_DENIED" or "PERMISSION_DENIED" => "AccessDenied",
        _ => "ReadFailed",
    };

    private sealed class TreeNode
    {
        public TreeNode(string elementId) => this.ElementId = elementId;

        public string ElementId { get; }

        public string? Cursor { get; set; }

        public bool FirstPage { get; set; } = true;

        public bool Loading { get; set; }

        public bool ReadFailed { get; set; }

        public bool NeedsRefresh { get; set; }

        public bool CanRead => !this.Loading && !this.NeedsRefresh && (this.FirstPage || this.Cursor is not null);
    }
}
