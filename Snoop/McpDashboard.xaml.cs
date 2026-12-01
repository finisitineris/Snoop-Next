namespace Snoop;

using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Snoop.Next.Localization;

internal partial class McpDashboard
{
    private readonly McpHostController controller;
    private string? clientMessageKey;
    private bool updatingWriteMode;
    private bool closed;

    public McpDashboard(McpHostController controller)
    {
        this.controller = controller;
        this.InitializeComponent();
        this.McpHostPort.Text = controller.Port.ToString(CultureInfo.InvariantCulture);
        this.McpHostPort.TextChanged += (_, _) => this.RefreshControls();
        this.controller.Changed += this.HandleHostChanged;
        this.controller.AuditChanged += this.HandleAuditChanged;
        LocalizationManager.Default.PropertyChanged += this.HandleLanguageChanged;
        this.RefreshClients();
        this.RefreshControls();
        this.RefreshAudit();
    }

    protected override void OnClosed(EventArgs e)
    {
        this.closed = true;
        this.controller.Changed -= this.HandleHostChanged;
        this.controller.AuditChanged -= this.HandleAuditChanged;
        LocalizationManager.Default.PropertyChanged -= this.HandleLanguageChanged;
        base.OnClosed(e);
    }

    private bool TryReadPort(out int port)
        => int.TryParse(this.McpHostPort.Text, NumberStyles.None, CultureInfo.InvariantCulture, out port)
           && port is > 0 and <= ushort.MaxValue;

    private async void HandleStart(object sender, RoutedEventArgs e)
    {
        if (this.McpHostStartButton.IsEnabled && this.TryReadPort(out var port))
        {
            await this.controller.StartAsync(port);
        }
    }

    private async void HandleStop(object sender, RoutedEventArgs e)
    {
        if (this.McpHostStopButton.IsEnabled)
        {
            await this.controller.StopAsync();
        }
    }

    private async void HandleWriteRequestModeChanged(object sender, RoutedEventArgs e)
    {
        if (this.McpAllowWriteRequests.IsEnabled)
        {
            this.updatingWriteMode = true;
            try
            {
                await this.controller.SetAllowWriteRequestsAsync(this.McpAllowWriteRequests.IsChecked == true);
            }
            finally
            {
                this.updatingWriteMode = false;
                if (!this.closed)
                {
                    this.RefreshControls();
                }
            }
        }
    }

    private async void HandleCopyConfiguration(object sender, RoutedEventArgs e)
    {
        if (!this.McpHostCopyButton.IsEnabled)
        {
            return;
        }

        var client = await this.controller.PairClientAsync();
        if (client is null)
        {
            this.ShowClientMessage("Mcp.Clients.PairFailed");
            return;
        }

        if (this.closed)
        {
            await this.controller.RevokeClientAsync(client.ClientId);
            return;
        }

        if (!this.controller.Clients.Contains(client.ClientId))
        {
            return;
        }

        try
        {
            using var excludeFromHistory = new MemoryStream(new byte[] { 1 }, writable: false);
            var data = new DataObject(DataFormats.UnicodeText, client.Configuration, autoConvert: false);
            // The registered Windows format also excludes this item from cloud sync.
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", excludeFromHistory, autoConvert: false);
            Clipboard.SetDataObject(data, copy: true);
            this.McpClientList.SelectedItem = client.ClientId;
            this.ShowClientMessage("Mcp.ConfigurationCopied");
        }
        catch (ExternalException)
        {
            await this.controller.RevokeClientAsync(client.ClientId);
            this.ShowClientMessage("Mcp.CopyFailed");
        }
    }

    private async void HandleRevokeClient(object sender, RoutedEventArgs e)
    {
        if (this.McpClientRevokeButton.IsEnabled && this.McpClientList.SelectedItem is Guid clientId)
        {
            var revoked = await this.controller.RevokeClientAsync(clientId);
            this.ShowClientMessage(revoked ? "Mcp.Clients.Revoked" : "Mcp.Clients.RevokeFailed");
        }
    }

    private async void HandleRevokeWriteGrant(object sender, RoutedEventArgs e)
    {
        if (this.McpRevokeWriteGrantButton.IsEnabled && this.McpRevokeWriteGrantButton.Tag is Guid grantId
            && await this.controller.RevokeWriteGrantAsync(grantId))
        {
            this.ShowClientMessage("Mcp.Write.GrantRevoked");
        }
    }

    private void ShowClientMessage(string key)
    {
        if (!this.closed && this.controller.State == McpHostState.Running && this.controller.Error == McpHostError.None)
        {
            this.clientMessageKey = key;
            this.RefreshControls();
        }
    }

    private void HandleHostChanged(object? sender, EventArgs e)
    {
        this.clientMessageKey = null;
        this.RefreshClients();
        this.RefreshControls();
    }

    private void HandleLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalizationManager.EffectiveLanguageTag))
        {
            this.RefreshControls();
            this.RefreshAudit();
        }
    }

    private void HandleAuditChanged(object? sender, EventArgs e) => this.RefreshAudit();

    private void HandleClientSelectionChanged(object sender, SelectionChangedEventArgs e) => this.RefreshRevokeButton();

    private void RefreshClients()
    {
        var clients = this.controller.Clients;
        if (!this.McpClientList.Items.Cast<Guid>().SequenceEqual(clients))
        {
            var selected = this.McpClientList.SelectedItem;
            this.McpClientList.ItemsSource = clients.ToArray();
            this.McpClientList.SelectedItem = selected;
        }

        this.McpClientEmpty.Visibility = clients.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        this.McpClientList.Visibility = clients.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        this.McpClientLimit.Visibility = clients.Count >= McpHostControl.MaximumClients ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshRevokeButton()
    {
        this.McpClientRevokeButton.IsEnabled = this.controller.State == McpHostState.Running
                                              && this.controller.Error == McpHostError.None
                                              && !this.controller.IsClientOperationPending
                                              && this.McpClientList.SelectedItem is Guid;
    }

    private void RefreshAudit()
    {
        var text = LocalizationManager.Default;
        var entries = this.controller.AuditEntries;
        var rows = new AuditRow[entries.Count];
        var selectedId = (this.McpAuditList.SelectedItem as AuditRow)?.RequestId;
        AuditRow? selection = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var time = entry.TimestampUtc.UtcDateTime.ToString("G", text.UICulture) + " UTC";
            var action = text[entry.Action switch
            {
                McpAuditAction.ListProcesses => "Mcp.Audit.ListProcesses",
                McpAuditAction.RequestAttach => "Mcp.Audit.RequestAttach",
                McpAuditAction.GetVisualTree => "Mcp.Audit.GetVisualTree",
                McpAuditAction.InspectElement => "Mcp.Audit.InspectElement",
                McpAuditAction.GetProperties => "Mcp.Audit.GetProperties",
                McpAuditAction.SetProperty => "Mcp.Audit.SetProperty",
                McpAuditAction.InvokeElement => "Mcp.Audit.InvokeElement",
                McpAuditAction.ListUiaWindows => "Mcp.Uia.AuditList",
                McpAuditAction.RequestUiaAttach => "Mcp.Uia.AuditAttach",
                McpAuditAction.GetAutomationTree => "Mcp.Uia.AuditTree",
                McpAuditAction.InspectUiaElement => "Mcp.Uia.AuditInspect",
                McpAuditAction.InvokeUiaElement => "Mcp.Uia.AuditAction",
                _ => "Mcp.Audit.Request",
            }];
            var outcome = text[entry.Outcome switch
            {
                McpAuditOutcome.Succeeded => entry.Action is McpAuditAction.RequestAttach or McpAuditAction.RequestUiaAttach
                    ? "Mcp.Audit.Attached"
                    : "Mcp.Audit.Succeeded",
                McpAuditOutcome.Denied => "Mcp.Audit.Denied",
                McpAuditOutcome.InvalidValue => "Mcp.Audit.InvalidValue",
                McpAuditOutcome.StaleCursor => "Mcp.Audit.StaleCursor",
                McpAuditOutcome.StaleHandle => "Mcp.Audit.StaleHandle",
                McpAuditOutcome.TargetChanged => "Mcp.Audit.TargetChanged",
                McpAuditOutcome.RateLimited => "Mcp.Audit.RateLimited",
                McpAuditOutcome.InspectorError when entry.Action == McpAuditAction.RequestAttach => "Mcp.Audit.ConsentUnavailable",
                McpAuditOutcome.InspectorError when entry.Action == McpAuditAction.GetVisualTree => "Mcp.Audit.TreeUnavailable",
                McpAuditOutcome.InspectorError when entry.Action == McpAuditAction.InspectElement => "Mcp.Audit.ElementUnavailable",
                McpAuditOutcome.InspectorError when entry.Action == McpAuditAction.GetProperties => "Mcp.Audit.PropertiesUnavailable",
                McpAuditOutcome.InspectorError => "Mcp.Audit.InspectorError",
                McpAuditOutcome.Cancelled => "Mcp.Audit.Cancelled",
                McpAuditOutcome.Approved => "Mcp.Audit.Approved",
                McpAuditOutcome.ConsentBusy => "Mcp.Audit.ConsentBusy",
                McpAuditOutcome.TargetExited => "Mcp.Audit.TargetExited",
                McpAuditOutcome.TargetNotAttached => "Mcp.Audit.TargetNotAttached",
                McpAuditOutcome.TimedOut => "Mcp.Audit.TimedOut",
                _ => "Mcp.Audit.UnknownOutcome",
            }];
            var requestId = entry.RequestId.ToString("D");
            var clientId = entry.ClientId?.ToString("D") ?? text["Mcp.Audit.UnverifiedClient"];
            var row = new AuditRow(time, action, outcome, requestId, clientId,
                text.Format("Mcp.Audit.RowName", time, action, outcome, requestId, clientId));
            rows[i] = row;
            if (requestId == selectedId)
            {
                selection = row;
            }
        }

        this.McpAuditList.ItemsSource = rows;
        this.McpAuditList.SelectedItem = selection;
        this.McpAuditList.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        this.McpAuditEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshControls()
    {
        var text = LocalizationManager.Default;
        var state = this.controller.State;
        var error = this.controller.Error;
        var canEdit = state is McpHostState.Stopped or McpHostState.Failed;
        var running = state == McpHostState.Running;
        var validPort = this.TryReadPort(out var port);
        this.McpHostPort.IsEnabled = canEdit;
        this.McpHostPortError.Visibility = canEdit && !validPort ? Visibility.Visible : Visibility.Collapsed;
        this.McpHostEndpoint.Text = canEdit && validPort ? McpHostController.GetEndpoint(port) : this.controller.Endpoint;
        this.McpHostStartButton.IsEnabled = canEdit && validPort && (!this.controller.IsUiaScope || this.controller.UiaWindow is not null);
        this.McpHostStartButton.Content = text[state == McpHostState.Failed ? "Mcp.Retry" : "Mcp.Start"];
        this.McpHostStopButton.IsEnabled = running;
        this.McpAllowWriteRequests.IsEnabled = this.controller.CanChangeWriteRequestMode;
        this.McpAllowWriteRequests.IsChecked = this.controller.WriteRequestsAllowed;
        this.McpAllowWriteRequests.ToolTip = text[this.controller.IsUiaScope ? "Mcp.Uia.WriteModeHint" : "Mcp.Write.ModeTooltip"];
        this.RefreshUiaTarget(text);
        var grant = this.controller.ActiveWriteGrant;
        this.McpWriteGrantStatus.Text = grant is null
            ? string.Empty
            : string.Format(CultureInfo.CurrentCulture, text["Mcp.Write.ActiveGrant"], grant.ClientId, grant.AttachmentId,
                grant.ElementHandle, grant.ExpiresUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        this.McpWriteGrantStatus.Visibility = grant is null ? Visibility.Collapsed : Visibility.Visible;
        this.McpRevokeWriteGrantButton.Tag = grant?.GrantId;
        this.McpRevokeWriteGrantButton.Visibility = this.controller.IsUiaScope ? Visibility.Collapsed : Visibility.Visible;
        this.McpRevokeWriteGrantButton.IsEnabled = this.controller.CanRevokeWriteGrant;
        this.McpHostCopyButton.IsEnabled = this.controller.CanPairClient;
        this.RefreshRevokeButton();
        this.McpHostStatus.Text = text[state switch
        {
            McpHostState.Starting => "Mcp.StateStarting",
            McpHostState.Running => "Mcp.StateRunning",
            McpHostState.Stopping => "Mcp.StateStopping",
            McpHostState.Failed => "Mcp.StateFailed",
            _ => "Mcp.StateStopped",
        }];

        var errorKey = error switch
        {
            McpHostError.MissingExecutable => "Mcp.ErrorMissingExecutable",
            McpHostError.PortInUse => "Mcp.ErrorPortInUse",
            McpHostError.RuntimeUnavailable => "Mcp.ErrorRuntimeUnavailable",
            McpHostError.StartFailed => "Mcp.ErrorStartFailed",
            McpHostError.StopFailed => "Mcp.ErrorStopFailed",
            McpHostError.UnexpectedExit => "Mcp.ErrorUnexpectedExit",
            McpHostError.UnsupportedArchitecture => "Mcp.ErrorUnsupportedArchitecture",
            McpHostError.ClientControlFailed => "Mcp.ErrorClientControlFailed",
            McpHostError.UiaTargetUnavailable => "Mcp.Uia.ErrorTargetUnavailable",
            McpHostError.UiaWorkerMissing => "Mcp.Uia.ErrorWorkerMissing",
            _ => null,
        };
        this.McpHostErrorMessage.Text = errorKey is null ? string.Empty : text[errorKey];
        this.McpHostErrorMessage.Visibility = errorKey is null ? Visibility.Collapsed : Visibility.Visible;
        var clientStatus = this.controller.IsClientOperationPending
            ? (this.updatingWriteMode ? "Mcp.Write.Updating" : "Mcp.Clients.Updating")
            : this.clientMessageKey;
        this.McpHostCopyMessage.Text = clientStatus is null ? string.Empty : text[clientStatus];
        this.McpHostCopyMessage.Visibility = clientStatus is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshUiaTarget(LocalizationManager text)
    {
        var target = this.controller.UiaWindow;
        this.McpUiaScope.Visibility = this.controller.IsUiaScope ? Visibility.Visible : Visibility.Collapsed;
        this.McpUiaBoundTarget.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        this.McpUiaTargetUnavailable.Visibility = target is null ? Visibility.Visible : Visibility.Collapsed;
        this.McpUiaScopeHint.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        this.McpUiaBoundTarget.Text = target is null ? string.Empty
            : string.Format(CultureInfo.InvariantCulture, text["Mcp.Uia.TargetIdentity"], McpUiaPrompts.EscapeLabel(target.WindowTitle),
                target.OwningProcessId, target.HWnd.ToInt64(), DateTime.FromFileTimeUtc(target.ProcessCreationTime));
    }

    private sealed class AuditRow
    {
        public AuditRow(string time, string action, string outcome, string requestId, string clientId, string accessibleName)
        {
            this.Time = time;
            this.Action = action;
            this.Outcome = outcome;
            this.RequestId = requestId;
            this.ClientId = clientId;
            this.AccessibleName = accessibleName;
        }

        public string Time { get; }

        public string Action { get; }

        public string Outcome { get; }

        public string RequestId { get; }

        public string ClientId { get; }

        public string AccessibleName { get; }
    }
}
