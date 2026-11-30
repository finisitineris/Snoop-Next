namespace Snoop.Views;

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;

internal partial class McpWriteConsentDialog
{
    public McpWriteConsentDialog(McpWritePromptRequest request, string processName)
    {
        this.Request = request;
        this.InitializeComponent();
        this.McpWriteProcessName.Text = processName;
        this.McpWriteProcessId.Text = request.ProcessId.ToString(CultureInfo.InvariantCulture);
        this.McpWriteStartedUtc.Text = DateTime.FromFileTimeUtc(request.ProcessCreationTime)
            .ToString("yyyy-MM-dd HH:mm:ss.fffffff 'UTC'", CultureInfo.InvariantCulture);
        this.McpWriteClientId.Text = request.ClientId.ToString("D");
        this.McpWriteRequestId.Text = request.RequestId.ToString("D");
        this.McpWriteAttachmentId.Text = request.AttachmentId.ToString("D");
        this.McpWriteElementType.Text = request.ElementType;
        this.McpWriteElementName.Text = string.IsNullOrEmpty(request.ElementName) ? "—" : request.ElementName;
        this.McpWriteElementHandle.Text = request.ElementHandle;
        this.McpWriteProperty.Text = request.Property;
        this.McpWriteValueType.Text = request.ValueType;
        this.McpWriteValue.Text = request.ValuePreview;
        this.McpWriteMode.Text = request.Mode;
        if (request.BeforePreview is { } before)
        {
            this.McpWriteBeforeValue.Text = before;
            this.McpWriteBeforeValue.Visibility = Visibility.Visible;
            this.McpWriteBeforeValueLabel.Visibility = Visibility.Visible;
            this.McpWriteOnceHint.Visibility = Visibility.Visible;
            this.McpWriteSessionHint.Visibility = Visibility.Visible;
            this.McpWriteApproveOnceButton.Visibility = Visibility.Visible;
            this.McpWriteApproveSessionButton.Visibility = Visibility.Visible;
        }
    }

    public McpWritePromptRequest Request { get; }

    public McpWriteDecision Decision { get; private set; } = McpWriteDecision.Denied;

    private void HandleApproveOnce(object sender, RoutedEventArgs e)
        => this.Approve(McpWriteDecision.ApprovedOnce);

    private void HandleApproveSession(object sender, RoutedEventArgs e)
        => this.Approve(McpWriteDecision.ApprovedSession);

    private void Approve(McpWriteDecision decision)
    {
        if (this.Request.BeforePreview is not null)
        {
            this.Decision = decision;
        }

        this.Close();
    }

    private void HandleDeny(object sender, RoutedEventArgs e) => this.Close();

    private void HandlePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            this.Close();
        }
    }
}
