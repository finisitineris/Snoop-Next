namespace Snoop.Views;

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Snoop.Next.Localization;

internal partial class McpAttachConsentDialog
{
    public McpAttachConsentDialog(McpAttachRequest request, WindowInfo target, string processName, string? executablePath)
    {
        this.Request = request;
        this.Target = target;
        this.InitializeComponent();
        this.McpAttachProcessName.Text = processName;
        this.McpAttachProcessId.Text = request.ProcessId.ToString(CultureInfo.InvariantCulture);
        this.McpAttachStartedUtc.Text = DateTime.FromFileTimeUtc(request.ProcessCreationTime)
            .ToString("yyyy-MM-dd HH:mm:ss.fffffff 'UTC'", CultureInfo.InvariantCulture);
        this.McpAttachClientId.Text = request.ClientId.ToString("D");
        this.McpAttachRequestId.Text = request.RequestId.ToString("D");

        if (request.WindowHandle is { } hwnd)
        {
            this.SetBinding(TitleProperty, new LocExtension("Mcp.Uia.AttachTitle").CreateBinding());
            this.McpAttachPrompt.SetBinding(TextBlock.TextProperty, new LocExtension("Mcp.Uia.AttachPrompt").CreateBinding());
            this.McpAttachDecisionHint.SetBinding(TextBlock.TextProperty, new LocExtension("Mcp.Uia.AttachHint").CreateBinding());
            this.McpAttachWindowTitle.Text = McpUiaPrompts.EscapeLabel(target.WindowTitle);
            this.McpAttachWindowHandle.Text = hwnd.ToString(CultureInfo.InvariantCulture);
            this.McpAttachWindowTitle.Visibility = this.McpAttachWindowTitleLabel.Visibility = Visibility.Visible;
            this.McpAttachWindowHandle.Visibility = this.McpAttachWindowHandleLabel.Visibility = Visibility.Visible;
        }

        if (executablePath is null)
        {
            this.McpAttachProcessPath.Visibility = Visibility.Collapsed;
            this.McpAttachProcessPathLabel.Visibility = Visibility.Collapsed;
        }
        else
        {
            this.McpAttachProcessPath.Text = executablePath;
        }
    }

    public McpAttachRequest Request { get; }

    public WindowInfo Target { get; }

    public bool Approved { get; private set; }

    private void HandleApprove(object sender, RoutedEventArgs e)
    {
        this.Approved = true;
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
