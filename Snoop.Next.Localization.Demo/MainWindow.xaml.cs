namespace Snoop.Next.Localization.Demo;

using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

public partial class MainWindow : Window
{
    private const string DefaultSampleText = "Save";

    private readonly Stack<string> undoHistory = new();
    private readonly Stack<string> redoHistory = new();
    private string sampleText = DefaultSampleText;

    public MainWindow()
    {
        this.InitializeComponent();
        this.ShowSampleText(DefaultSampleText);
        this.UpdateCultureLabel();
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo
            && combo.SelectedItem is ComboBoxItem item
            && item.Tag is string language)
        {
            LocalizationManager.Default.SetLanguage(language);
            this.UpdateCultureLabel();
        }
    }

    private void OnSampleDraftChanged(object sender, TextChangedEventArgs e)
    {
        if (this.ApplySampleButton is not null)
        {
            this.ApplySampleButton.IsEnabled = this.SampleButtonText.Text != this.sampleText;
        }
    }

    private void OnApplySample(object sender, RoutedEventArgs e)
    {
        var draft = this.SampleButtonText.Text;
        if (draft != this.sampleText)
        {
            this.undoHistory.Push(this.sampleText);
            this.redoHistory.Clear();
            this.ShowSampleText(draft);
        }
    }

    private void OnUndoSample(object sender, RoutedEventArgs e)
    {
        if (this.undoHistory.TryPop(out var previous))
        {
            this.redoHistory.Push(this.sampleText);
            this.ShowSampleText(previous);
        }
    }

    private void OnRedoSample(object sender, RoutedEventArgs e)
    {
        if (this.redoHistory.TryPop(out var next))
        {
            this.undoHistory.Push(this.sampleText);
            this.ShowSampleText(next);
        }
    }

    private void OnResetDemo(object sender, RoutedEventArgs e)
    {
        var confirmation = new DemoResetConfirmation { Owner = this };
        if (confirmation.ShowDialog() == true)
        {
            this.undoHistory.Clear();
            this.redoHistory.Clear();
            this.ShowSampleText(DefaultSampleText);
        }
    }

    private void ShowSampleText(string value)
    {
        this.sampleText = value;
        this.SampleSaveButton.Content = value;
        this.SampleButtonText.Text = value;
        this.ApplySampleButton.IsEnabled = false;
        this.UndoSampleButton.IsEnabled = this.undoHistory.Count > 0;
        this.RedoSampleButton.IsEnabled = this.redoHistory.Count > 0;
    }

    private void UpdateCultureLabel()
    {
        if (this.CultureLabel != null)
        {
            this.CultureLabel.Text =
                "Current thread UI Culture (unchanged): "
                + Thread.CurrentThread.CurrentUICulture.Name;
        }
    }
}
