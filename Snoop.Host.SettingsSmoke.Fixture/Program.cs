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
        if (args.Length == 2 && args[1] == "--scroll-action")
        {
            ConfigureScrollFixture(window, save, cancel, buttons);
        }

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

    private static void ConfigureScrollFixture(Window window, Button save, Button cancel, StackPanel buttons)
    {
        buttons.Children.Clear();
        var panel = new StackPanel();
        panel.Children.Add(new Border { Height = 480 });
        panel.Children.Add(save);
        var viewport = new ScrollViewer
        {
            Name = "ScrollActionViewport",
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var status = new TextBlock();
        AutomationProperties.SetAutomationId(status, "ScrollActionStatus");
        var root = new DockPanel();
        DockPanel.SetDock(cancel, Dock.Top);
        DockPanel.SetDock(status, Dock.Top);
        root.Children.Add(cancel);
        root.Children.Add(status);
        root.Children.Add(viewport);
        window.Height = 190;
        window.Content = root;

        var requests = 0;
        void UpdateStatus()
        {
            var offset = viewport.VerticalOffset > 0 ? "scrolled" : "top";
            status.Text = FormattableString.Invariant($"{requests}:{offset}");
            AutomationProperties.SetName(status, status.Text);
        }

        save.RequestBringIntoView += (_, _) =>
        {
            requests++;
            UpdateStatus();
        };
        viewport.ScrollChanged += (_, _) => UpdateStatus();
        UpdateStatus();
    }
}
