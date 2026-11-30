namespace Snoop.Views;

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Snoop.Next.Localization;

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
        this.McpWriteApproveOnceButton.IsEnabled = request.CanApproveOnce;
        this.McpWriteOnceHint.Visibility = this.McpWriteApproveOnceButton.Visibility =
            request.CanApproveOnce ? Visibility.Visible : Visibility.Collapsed;
        this.McpWriteApproveSessionButton.IsEnabled = request.CanApproveSession;
        this.McpWriteSessionHint.Visibility = this.McpWriteApproveSessionButton.Visibility =
            request.CanApproveSession ? Visibility.Visible : Visibility.Collapsed;
        if (request.IsScrollIntoView)
        {
            this.ShowScrollIntoViewRequest();
        }
        else
        {
            this.McpWriteProperty.Text = request.Property;
            this.McpWriteValueType.Text = request.ValueType;
            this.McpWriteValue.Text = request.ValuePreview;
            this.McpWriteMode.Text = request.Mode;
            if (request.BeforePreview is { } before)
            {
                this.McpWriteBeforeValue.Text = before;
                this.McpWriteBeforeValue.Visibility = Visibility.Visible;
                this.McpWriteBeforeValueLabel.Visibility = Visibility.Visible;
            }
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
        if ((decision == McpWriteDecision.ApprovedOnce && this.Request.CanApproveOnce)
            || (decision == McpWriteDecision.ApprovedSession && this.Request.CanApproveSession))
        {
            this.Decision = decision;
        }

        this.Close();
    }

    private void ShowScrollIntoViewRequest()
    {
        this.SetBinding(TitleProperty, new LocExtension("Mcp.Invoke.Title").CreateBinding());
        this.McpWritePrompt.SetBinding(TextBlock.TextProperty, new LocExtension("Mcp.Invoke.Prompt").CreateBinding());
        this.McpWriteOnceHint.SetBinding(TextBlock.TextProperty, new LocExtension("Mcp.Invoke.OnceHint").CreateBinding());
        this.McpWriteActionLabel.Visibility = this.McpWriteAction.Visibility = Visibility.Visible;
        this.McpWritePropertyLabel.Visibility = this.McpWriteProperty.Visibility = Visibility.Collapsed;
        this.McpWriteValueTypeLabel.Visibility = this.McpWriteValueType.Visibility = Visibility.Collapsed;
        this.McpWriteValueLabel.Visibility = this.McpWriteValue.Visibility = Visibility.Collapsed;
        this.McpWriteModeLabel.Visibility = this.McpWriteMode.Visibility = Visibility.Collapsed;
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
