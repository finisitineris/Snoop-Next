namespace Snoop;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Snoop.Core;
using Snoop.Next.Localization;

internal sealed partial class UiaInspectorWindow : Window
{
    private readonly string targetTitle;
    private readonly UiaDesktopClient session;
    private readonly HashSet<CancellationTokenSource> treeReads = new();
    private CancellationTokenSource? selectionRead;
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
        this.UpdateLocalizedContent();
        ThemeManager.Current.ApplyTheme(Core.ThemeMode.Auto, this);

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
        this.UpdateLoadMoreButton();
        if (!this.connected || this.refreshing || e.NewValue is not TreeViewItem { Tag: TreeNode node })
        {
            this.ShowDetailsMessage(null);
            return;
        }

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
        this.DetailsStatus.Visibility = Visibility.Collapsed;
        this.MetadataPanel.Visibility = Visibility.Visible;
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
        this.UpdateLocalizedContent();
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
        var element = this.selectedElement;
        this.ElementNameValue.Text = FormatValue(element?.Name);
        this.ElementAutomationIdValue.Text = FormatValue(element?.AutomationId);
        this.ElementClassNameValue.Text = FormatValue(element?.ClassName);
        this.ElementControlTypeValue.Text = FormatValue(element?.ControlType);
        this.ElementFrameworkIdValue.Text = FormatValue(element?.FrameworkId);
        this.ElementIsEnabledValue.Text = FormatBoolean(element?.IsEnabled);
        this.ElementIsOffscreenValue.Text = FormatBoolean(element?.IsOffscreen);
        this.ElementIsPasswordValue.Text = FormatBoolean(element?.IsPassword);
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
                if (!this.closed)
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
