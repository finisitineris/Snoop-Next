namespace Snoop.Host.SettingsSmoke;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Snoop;
using Snoop.Infrastructure;
using Snoop.Next.Localization;
using Snoop.Views;
using static Snoop.Host.SettingsSmoke.PropertyOriginFilterSmoke;

internal static partial class PackagedLauncherSmoke
{
    private static void VerifyNativeAccessDenied(AppChooser chooser, string fixtureFramework)
    {
        var title = $"Snoop permission-denied fixture {Guid.NewGuid():N}";
        using var target = StartNativeFixture(fixtureFramework, title);
        try
        {
            var targetHandle = IntPtr.Zero;
            Await(() => (targetHandle = FindOwnedVisibleWindows(target.Id, title).SingleOrDefault()) != IntPtr.Zero,
                "The owned WPF target for the permission test must open its window.", TimeSpan.FromSeconds(12));
            using var restriction = OwnedProcessWriteDenial.Apply(target);
            VerifyAttachmentAccessIsDenied(target.Id);

            var picker = (ComboBox)chooser.FindName("windowsComboBox");
            var attach = (Button)chooser.FindName("InspectTargetButton");
            var magnify = (Button)chooser.FindName("MagnifyTargetButton");
            chooser.TargetSearch = title;
            chooser.Refresh();
            WindowInfo? FindTarget() => picker.Items.OfType<WindowInfo>().SingleOrDefault(window =>
                window.OwningProcessId == target.Id && window.HWnd == targetHandle);
            WindowInfo? row = null;
            Await(() => (row = FindTarget()) is not null, "Query access must keep the restricted WPF target discoverable.");
            picker.SelectedItem = row;
            CommandManager.InvalidateRequerySuggested();
            Await(() => ReferenceEquals(chooser.WindowInfos.CurrentItem, row) && attach.IsEnabled,
                "Selecting the restricted WPF target must enable the ordinary Attach action.");

            VerifyAccessDeniedDialog(chooser, attach, title);
            Await(() => picker.IsDropDownOpen && FindTarget() is not null
                        && picker.SelectedItem is null && chooser.WindowInfos.CurrentItem is null
                        && !attach.IsEnabled && !magnify.IsEnabled,
                "Retry must reopen the picker and keep Attach and Magnify disabled until explicit reselection.");
            if (target.HasExited || FindOwnedVisibleWindows(target.Id, title + " — Snoop Next").Any())
            {
                throw new InvalidOperationException("The denied attempt must leave the live WPF target without an Inspector.");
            }

            Console.WriteLine("PASS: Windows denied native attachment; the Launcher showed permission guidance, cleared the target, and reopened the picker on Retry.");
        }
        finally
        {
            StopNativeFixture(target);
        }
    }

    private static void VerifyAttachmentAccessIsDenied(int targetId)
    {
        using var query = NativeMethods.OpenProcess(NativeMethods.ProcessAccessFlags.QueryInformation
                                                    | NativeMethods.ProcessAccessFlags.Synchronize, false, targetId);
        if (query.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The owned fixture must still allow process queries.");
        }

        using var attachment = NativeMethods.OpenProcess(NativeMethods.ProcessAccessFlags.All, false, targetId);
        var error = Marshal.GetLastWin32Error();
        if (!attachment.IsInvalid)
        {
            throw new InvalidOperationException("Windows unexpectedly allowed attachment access to the restricted WPF fixture.");
        }

        if (error != NativeMethods.ERROR_ACCESS_DENIED)
        {
            throw new Win32Exception(error, $"Windows must reject attachment access with error 5. It returned {error}.");
        }

        Console.WriteLine("Native attach precondition: the owned WPF fixture allows queries and Windows rejected attachment access with error 5.");
    }

    private static void VerifyAccessDeniedDialog(AppChooser chooser, Button attach, string title)
    {
        var localization = LocalizationManager.Default;
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(25) };
        var elapsed = Stopwatch.StartNew();
        var verified = false;
        Exception? failure = null;
        timer.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<AttachFailureDialog>()
                                    .SingleOrDefault(window => window.Owner == chooser && window.IsVisible);
            if (dialog is null && elapsed.Elapsed < TimeSpan.FromSeconds(15))
            {
                return;
            }

            timer.Stop();
            try
            {
                if (dialog is null)
                {
                    throw new TimeoutException("The native permission-denied dialog did not appear.");
                }

                var message = (TextBlock)dialog.FindName("FailureGuidance");
                var caption = (TextBlock)dialog.FindName("FailureCaption");
                if (dialog.Title != localization["Chooser.InspectFailed"] || !caption.Text.Contains(title)
                    || message.Text != localization["Chooser.AttachAccessDenied"])
                {
                    throw new InvalidOperationException(
                        $"The native permission denial must show access-denied guidance for the selected target. Actual guidance: {message.Text}");
                }

                if (chooser.WindowInfos.CurrentItem is not null)
                {
                    throw new InvalidOperationException("The failed target must be cleared while the permission dialog is open.");
                }

                var retry = (Button)dialog.FindName("RetryButton");
                if (!retry.IsEnabled)
                {
                    throw new InvalidOperationException("Retry must be enabled after native permission denial.");
                }

                retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, retry));
                verified = true;
            }
            catch (Exception exception)
            {
                failure = exception;
                dialog?.Close();
            }
        };

        timer.Start();
        try
        {
            InvokeButton(attach);
            Await(() => verified || failure is not null, "The native permission-denied dialog must complete.", TimeSpan.FromSeconds(20));
            if (failure is not null)
            {
                throw new InvalidOperationException("The native permission-denied dialog did not meet its acceptance checks.", failure);
            }
        }
        finally
        {
            timer.Stop();
        }
    }

    private static void InvokeButton(Button button)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(button);
        if (peer?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider action)
        {
            throw new InvalidOperationException("The launcher action must expose its normal invoke behavior.");
        }

        action.Invoke();
    }
}
