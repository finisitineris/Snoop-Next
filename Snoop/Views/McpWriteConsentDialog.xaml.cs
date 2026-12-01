namespace Snoop.Views;

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Snoop.Next.Localization;

internal partial class McpWriteConsentDialog
{
    public McpWriteConsentDialog(McpWritePromptRequest request, string processName, WindowInfo? target)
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
        if (request.WindowHandle is { } hwnd && request.UiaAction is { } action && target is not null)
        {
            this.ShowUiaActionRequest(target, hwnd, action);
        }
        else if (request.IsScrollIntoView)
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

    private void ShowUiaActionRequest(WindowInfo target, long hwnd, string action)
    {
        this.SetBinding(TitleProperty, new LocExtension("Mcp.Uia.ActionTitle").CreateBinding());
        this.McpWritePrompt.SetBinding(TextBlock.TextProperty, new LocExtension("Mcp.Uia.ActionPrompt").CreateBinding());
        this.McpWriteOnceHint.SetBinding(TextBlock.TextProperty, new LocExtension("Mcp.Uia.ActionHint").CreateBinding());
        this.McpWriteActionLabel.Visibility = this.McpWriteAction.Visibility = Visibility.Visible;
        this.McpWriteAction.SetBinding(TextBlock.TextProperty, new LocExtension(action switch
        {
            "set_value" => "Mcp.Uia.SetValue",
            "toggle" => "Mcp.Uia.Toggle",
            _ => "Mcp.Uia.Invoke",
        }).CreateBinding());
        this.McpWritePropertyLabel.Visibility = this.McpWriteProperty.Visibility = Visibility.Collapsed;
        this.McpWriteValueTypeLabel.Visibility = this.McpWriteValueType.Visibility = Visibility.Collapsed;
        this.McpWriteModeLabel.Visibility = this.McpWriteMode.Visibility = Visibility.Collapsed;
        this.McpWriteValueLabel.Visibility = this.McpWriteValue.Visibility = action == "set_value" ? Visibility.Visible : Visibility.Collapsed;
        this.McpWriteValue.Text = this.Request.ValuePreview;
        if (this.Request.BeforePreview is { } before)
        {
            this.McpWriteBeforeValue.Text = before;
            this.McpWriteBeforeValue.Visibility = this.McpWriteBeforeValueLabel.Visibility = Visibility.Visible;
            if (this.Request.BeforePreviewTruncated)
            {
                this.McpWriteBeforeValueLabel.SetBinding(TextBlock.TextProperty, new LocExtension("Mcp.Uia.BeforeTruncated").CreateBinding());
            }
        }

        this.McpWriteWindowTitle.Text = McpUiaPrompts.EscapeLabel(target.WindowTitle);
        this.McpWriteWindowHandle.Text = hwnd.ToString(CultureInfo.InvariantCulture);
        this.McpWriteAutomationId.Text = this.Request.AutomationId is { Length: > 0 } id ? id : "—";
        this.McpWriteWindowTitle.Visibility = this.McpWriteWindowTitleLabel.Visibility = Visibility.Visible;
        this.McpWriteWindowHandle.Visibility = this.McpWriteWindowHandleLabel.Visibility = Visibility.Visible;
        this.McpWriteAutomationId.Visibility = this.McpWriteAutomationIdLabel.Visibility = Visibility.Visible;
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
