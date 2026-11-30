namespace Snoop.Host.SettingsSmoke.Fixture;

using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Console.Error.WriteLine("Entered the WPF fixture.");
        var window = new Window { Title = args[0], Width = 240, Height = 100, ShowActivated = false };
        var save = new Button { Name = "SaveButton", Content = "Save" };
        var cancel = new Button { Name = "CancelButton", Content = "Cancel" };
        AutomationProperties.SetAutomationId(save, "SaveButton");
        AutomationProperties.SetAutomationId(cancel, "CancelButton");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        window.Content = buttons;
        window.SetBinding(UIElement.OpacityProperty, new Binding
        {
            Source = 0.75,
            Mode = BindingMode.OneWay,
        });
        if (args.Length == 2 && args[1] == "--focus-save")
        {
            save.IsEnabled = true;
            window.Loaded += (_, _) => FocusManager.SetFocusedElement(window, save);
        }

        window.SourceInitialized += (_, _) => Console.Error.WriteLine("Created the WPF window handle.");
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        timeout.Tick += (_, _) => window.Close();
        timeout.Start();
        window.ShowDialog();
        timeout.Stop();
    }
}
