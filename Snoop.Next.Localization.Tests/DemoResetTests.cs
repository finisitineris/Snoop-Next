namespace Snoop.Next.Localization.Tests;

using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NUnit.Framework;
using Snoop.Next.Localization.Demo;

[TestFixture]
[NonParallelizable]
public sealed class DemoResetTests
{
    [TestCase("en-US", "Reset demo data", "Cancel")]
    [TestCase("zh-CN", "重置演示数据", "取消")]
    [Apartment(ApartmentState.STA)]
    public void CancelAndConfirmResetPreserveTheDemoLanguage(string language, string resetText, string cancelText)
    {
        var manager = LocalizationManager.Default;
        var originalLanguage = manager.LanguageTag;
        var originalCulture = CultureInfo.CurrentUICulture;
        var window = new MainWindow { ShowActivated = false, Width = 520, Height = 380 };
        window.Show();
        try
        {
            var reset = Find<Button>(window, "ResetDemoButton");
            var selector = Find<ComboBox>(window, "LanguageSelector");
            selector.SelectedItem = selector.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, language));
            window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            var draft = Find<TextBox>(window, "SampleButtonText");
            var preview = Find<Button>(window, "SampleSaveButton");
            var apply = Find<Button>(window, "ApplySampleButton");
            var undo = Find<Button>(window, "UndoSampleButton");
            var redo = Find<Button>(window, "RedoSampleButton");
            var viewTitle = window.Title;
            var viewWidth = window.Width;
            var viewHeight = window.Height;

            Assert.That(preview.Content, Is.EqualTo("Save"));
            draft.Text = "First edit";
            Click(apply);
            draft.Text = "Second edit";
            Click(apply);
            Click(undo);
            draft.Text = "Unapplied draft";
            Assert.That(preview.Content, Is.EqualTo("First edit"));
            Assert.That(undo.IsEnabled && redo.IsEnabled && reset.IsEnabled, Is.True);

            RespondToReset(window, reset, resetText, cancelText, confirm: false);
            Assert.That(preview.Content, Is.EqualTo("First edit"));
            Assert.That(draft.Text, Is.EqualTo("Unapplied draft"));
            Assert.That(undo.IsEnabled && redo.IsEnabled, Is.True);
            Click(redo);
            Assert.That(preview.Content, Is.EqualTo("Second edit"));
            Click(undo);
            Assert.That(preview.Content, Is.EqualTo("First edit"));
            draft.Text = "Unapplied draft";

            RespondToReset(window, reset, resetText, cancelText, confirm: true);
            Assert.That(preview.Content, Is.EqualTo("Save"));
            Assert.That(draft.Text, Is.EqualTo("Save"));
            Assert.That(undo.IsEnabled || redo.IsEnabled, Is.False);
            Assert.That(((ComboBoxItem)selector.SelectedItem).Tag, Is.EqualTo(language));
            Assert.That(manager.LanguageTag, Is.EqualTo(language));
            Assert.That(window.Title, Is.EqualTo(viewTitle));
            Assert.That(window.Width, Is.EqualTo(viewWidth));
            Assert.That(window.Height, Is.EqualTo(viewHeight));
            Assert.That(CultureInfo.CurrentUICulture, Is.EqualTo(originalCulture));

            draft.Text = "Edit after reset";
            Click(apply);
            Click(undo);
            Assert.That(preview.Content, Is.EqualTo("Save"));
            Assert.That(draft.Text, Is.EqualTo("Save"));
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(redo.IsEnabled, Is.True);
        }
        finally
        {
            window.Close();
            manager.SetLanguage(originalLanguage);
        }
    }

    private static void RespondToReset(Window owner, Button reset, string resetText, string cancelText, bool confirm)
    {
        Exception? failure = null;
        var handled = false;
        var operation = owner.Dispatcher.InvokeAsync(() =>
        {
            var dialogs = owner.OwnedWindows.OfType<Window>().ToArray();
            try
            {
                var dialog = dialogs.Single(window => window.IsVisible);
                var cancel = Find<Button>(dialog, "CancelDemoResetButton");
                var accept = Find<Button>(dialog, "ConfirmDemoResetButton");
                Assert.That(dialog.Title, Is.EqualTo(resetText));
                Assert.That(cancel.Content, Is.EqualTo(cancelText));
                Assert.That(cancel.IsDefault && cancel.IsCancel && !accept.IsDefault, Is.True);
                Assert.That(accept.Content, Is.EqualTo(resetText));
                Click(confirm ? accept : cancel);
                handled = true;
            }
            catch (Exception exception)
            {
                failure = exception;
                foreach (var dialog in dialogs)
                {
                    dialog.Close();
                }
            }
        }, DispatcherPriority.ApplicationIdle);

        try
        {
            Click(reset);
            if (failure is not null)
            {
                throw new AssertionException("The owned reset confirmation could not be exercised.", failure);
            }

            Assert.That(handled, Is.True, "Reset must wait for the user to confirm or cancel.");
        }
        finally
        {
            operation.Abort();
        }
    }

    private static T Find<T>(FrameworkElement root, string name)
        where T : FrameworkElement
        => root.FindName(name) as T ?? throw new AssertionException($"The demo must provide {name}.");

    private static void Click(Button button)
    {
        Assert.That(button.IsEnabled, Is.True);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }
}
