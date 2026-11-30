namespace Snoop.Next.Localization.Demo;

using System.Windows;

internal partial class DemoResetConfirmation : Window
{
    public DemoResetConfirmation() => this.InitializeComponent();

    private void OnCancelReset(object sender, RoutedEventArgs e) => this.DialogResult = false;

    private void OnConfirmReset(object sender, RoutedEventArgs e) => this.DialogResult = true;
}
