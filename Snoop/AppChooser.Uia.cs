namespace Snoop;

using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Snoop.Infrastructure;
using Snoop.Views;

public partial class AppChooser
{
    private const uint GetAncestorRoot = 2;

    private static readonly DependencyPropertyKey IsUiaTargetModePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsUiaTargetMode), typeof(bool), typeof(AppChooser), new PropertyMetadata(false));

    private static readonly DependencyPropertyKey HasUiaWindowUnavailableNoticePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasUiaWindowUnavailableNotice), typeof(bool), typeof(AppChooser), new PropertyMetadata(false));

    private CancellationTokenSource? uiaAttachCancellation;

    public bool IsUiaTargetMode => (bool)this.GetValue(IsUiaTargetModePropertyKey.DependencyProperty);

    public bool HasUiaWindowUnavailableNotice => (bool)this.GetValue(HasUiaWindowUnavailableNoticePropertyKey.DependencyProperty);

    private void HandleTargetKindChanged(object sender, SelectionChangedEventArgs e)
    {
        var uiaSelected = ((ComboBox)sender).SelectedIndex == 1;
        if (uiaSelected == this.IsUiaTargetMode || this.IsAttaching)
        {
            return;
        }

        this.SetValue(IsUiaTargetModePropertyKey, uiaSelected);
        this.SetValue(HasTargetExitNoticePropertyKey, false);
        this.SetValue(HasUiaWindowUnavailableNoticePropertyKey, false);
        this.windowsComboBox.IsDropDownOpen = false;
        this.WindowInfos.MoveCurrentToPosition(-1);
        this.ClearTargetFilters();
        this.Refresh(selectSingleTarget: false);
    }

    private void RefreshUiaTargets(WindowInfo? previousSelection)
    {
        foreach (var hwnd in NativeMethods.TopLevelWindows)
        {
            if (IsVisibleDesktopWindow(hwnd) && WindowInfo.TryGetUiaWindowInfo(hwnd) is { } target)
            {
                this.windowInfos.Add(target);
            }
        }

        var previousWindow = previousSelection is { IsUiaTarget: true }
            ? this.windowInfos.FirstOrDefault(previousSelection.MatchesWindowInstance)
            : null;
        if (previousWindow is not null && this.WindowInfos.Contains(previousWindow))
        {
            this.WindowInfos.MoveCurrentTo(previousWindow);
            return;
        }

        this.WindowInfos.MoveCurrentToPosition(-1);
        if (previousSelection is { IsUiaTarget: true } && previousWindow is null)
        {
            this.SetValue(HasUiaWindowUnavailableNoticePropertyKey, true);
        }
    }

    private async Task AttachUiaWindowAsync(WindowInfo target)
    {
        var description = target.Description;
        this.BeginAttachProgress();

        using var cancellation = new CancellationTokenSource();
        this.uiaAttachCancellation = cancellation;
        UiaDesktopClient? session = null;
        Exception? failure = null;
        try
        {
            session = await UiaDesktopClient.OpenAsync(target.HWnd, target.OwningProcessId, target.ProcessCreationTime, cancellation.Token);
            if (!this.closeAfterAttach)
            {
                if (!IsUiaWindowAvailable(target))
                {
                    throw new InvalidOperationException(UiaDesktopProtocol.WindowNotFound);
                }

                var inspector = new UiaInspectorWindow(description, session) { Owner = this };
                inspector.Show();
                session = null;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            session?.Dispose();
            this.uiaAttachCancellation = null;
            this.SetValue(IsAttachingPropertyKey, false);
            CommandManager.InvalidateRequerySuggested();
        }

        if (this.closeAfterAttach)
        {
            this.closeAfterAttach = false;
            this.Close();
            return;
        }

        var unavailableTarget = this.ReconcileSelectedTarget();
        if (failure is not null && !ReferenceEquals(unavailableTarget, target))
        {
            var guidanceKey = failure.Message switch
            {
                UiaDesktopProtocol.RuntimeUnavailable => "Chooser.UiaInstallRuntime",
                UiaDesktopProtocol.HostMissing or UiaDesktopProtocol.WorkerMissing => "Chooser.UiaReinstallPackage",
                _ => null
            };
            var dialog = new AttachFailureDialog("Chooser.UiaInspectFailed", description, failure, guidanceKey) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                this.Refresh(selectSingleTarget: false);
                ApplicationCommands.Find.Execute(null, this);
            }
        }

        this.TryReturnToTargetPicker();
    }

    private static bool IsUiaWindowAvailable(WindowInfo window)
        => NativeMethods.IsWindowOwnedByProcess(window.HWnd, window.OwningProcessId) && IsVisibleDesktopWindow(window.HWnd);

    internal static bool IsVisibleDesktopWindow(IntPtr hwnd)
        => NativeMethods.IsWindowVisible(hwnd)
           && GetAncestor(hwnd, GetAncestorRoot) == hwnd
           && DwmGetWindowAttribute(hwnd, DwmWindowAttributeCloaked, out var cloaked, sizeof(int)) >= 0
           && cloaked == 0;

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
}
