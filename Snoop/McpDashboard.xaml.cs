namespace Snoop;

using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Snoop.Next.Localization;

internal partial class McpDashboard
{
    private readonly McpHostController controller;
    private string? copyMessageKey;

    public McpDashboard(McpHostController controller)
    {
        this.controller = controller;
        this.InitializeComponent();
        this.McpHostPort.Text = controller.Port.ToString(CultureInfo.InvariantCulture);
        this.McpHostPort.TextChanged += (_, _) => this.RefreshControls();
        this.controller.Changed += this.HandleHostChanged;
        this.controller.AuditChanged += this.HandleAuditChanged;
        LocalizationManager.Default.PropertyChanged += this.HandleLanguageChanged;
        this.RefreshControls();
        this.RefreshAudit();
    }

    protected override void OnClosed(EventArgs e)
    {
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

    private void HandleCopyConfiguration(object sender, RoutedEventArgs e)
    {
        if (this.McpHostCopyButton.IsEnabled && this.controller.GetConfiguration() is { } configuration)
        {
            try
            {
                using var excludeFromHistory = new MemoryStream(new byte[] { 1 }, writable: false);
                var data = new DataObject(DataFormats.UnicodeText, configuration, autoConvert: false);
                // The registered Windows format also excludes this item from cloud sync.
                data.SetData("ExcludeClipboardContentFromMonitorProcessing", excludeFromHistory, autoConvert: false);
                Clipboard.SetDataObject(data, copy: true);
                this.copyMessageKey = "Mcp.ConfigurationCopied";
            }
            catch (ExternalException)
            {
                this.copyMessageKey = "Mcp.CopyFailed";
            }

            this.RefreshControls();
        }
    }

    private void HandleHostChanged(object? sender, EventArgs e)
    {
        this.copyMessageKey = null;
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
            var action = text[entry.Action == McpAuditAction.ListProcesses ? "Mcp.Audit.ListProcesses" : "Mcp.Audit.Request"];
            var outcome = text[entry.Outcome switch
            {
                McpAuditOutcome.Succeeded => "Mcp.Audit.Succeeded",
                McpAuditOutcome.Denied => "Mcp.Audit.Denied",
                McpAuditOutcome.InvalidValue => "Mcp.Audit.InvalidValue",
                McpAuditOutcome.StaleCursor => "Mcp.Audit.StaleCursor",
                McpAuditOutcome.RateLimited => "Mcp.Audit.RateLimited",
                McpAuditOutcome.InspectorError => "Mcp.Audit.InspectorError",
                McpAuditOutcome.Cancelled => "Mcp.Audit.Cancelled",
                _ => "Mcp.Audit.UnknownOutcome",
            }];
            var requestId = entry.RequestId.ToString("D");
            var row = new AuditRow(time, action, outcome, requestId, text.Format("Mcp.Audit.RowName", time, action, outcome, requestId));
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
        this.McpHostStartButton.IsEnabled = canEdit && validPort;
        this.McpHostStartButton.Content = text[state == McpHostState.Failed ? "Mcp.Retry" : "Mcp.Start"];
        this.McpHostStopButton.IsEnabled = running;
        this.McpHostCopyButton.IsEnabled = running && error == McpHostError.None;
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
            _ => null,
        };
        this.McpHostErrorMessage.Text = errorKey is null ? string.Empty : text[errorKey];
        this.McpHostErrorMessage.Visibility = errorKey is null ? Visibility.Collapsed : Visibility.Visible;
        this.McpHostCopyMessage.Text = this.copyMessageKey is null ? string.Empty : text[this.copyMessageKey];
        this.McpHostCopyMessage.Visibility = this.copyMessageKey is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed class AuditRow
    {
        public AuditRow(string time, string action, string outcome, string requestId, string accessibleName)
        {
            this.Time = time;
            this.Action = action;
            this.Outcome = outcome;
            this.RequestId = requestId;
            this.AccessibleName = accessibleName;
        }

        public string Time { get; }

        public string Action { get; }

        public string Outcome { get; }

        public string RequestId { get; }

        public string AccessibleName { get; }
    }
}
