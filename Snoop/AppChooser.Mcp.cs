namespace Snoop;

using System.Windows;

public partial class AppChooser
{
    private McpHostController? mcpHostController;
    private McpDashboard? mcpDashboard;

    private void HandleOpenMcpDashboard(object sender, RoutedEventArgs e)
    {
        if (this.mcpDashboard is { } dashboard)
        {
            if (dashboard.WindowState == WindowState.Minimized)
            {
                dashboard.WindowState = WindowState.Normal;
            }

            dashboard.Activate();
            return;
        }

        this.mcpHostController ??= new McpHostController();
        dashboard = new McpDashboard(this.mcpHostController) { Owner = this };
        this.mcpDashboard = dashboard;
        dashboard.Closed += (_, _) => this.mcpDashboard = null;
        dashboard.Show();
    }
}
