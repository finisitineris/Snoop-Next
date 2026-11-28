namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Controls;
using Snoop.Data;
using static Snoop.Host.SettingsSmoke.PropertyOriginFilterSmoke;

internal static class LauncherProcessInstanceSmoke
{
    internal static void Verify(AppChooser chooser, ComboBox picker, WindowInfo staleRow, Process target,
        Action prepareHelper, Func<bool> helperWasStarted, Action<int> verifyAttempt)
    {
        target.Refresh();
        var handle = target.MainWindowHandle;
        Require(!target.HasExited && handle != IntPtr.Zero && staleRow.HWnd == handle && staleRow.OwningProcessId == target.Id,
            "The discovered row must identify the live WPF fixture's PID and window handle.");

        var attach = typeof(WindowInfo).GetMethod("AttachAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("WindowInfo must expose the GUI attachment entry point.");
        var identity = typeof(WindowInfo).GetField("processCreationTime", BindingFlags.Instance | BindingFlags.NonPublic);
        var creationTime = target.StartTime.ToFileTimeUtc();
        if (identity is not null)
        {
            Require(Equals(identity.GetValue(staleRow), creationTime),
                "Discovery must capture the fixture's actual process creation time.");
            // Simulate an older process instance while the real PID and HWND stay the same.
            identity.SetValue(staleRow, creationTime - 1);
        }

        try
        {
            VerifyRejected(staleRow, "A stale process instance with the same PID and HWND must be rejected.");
            var currentIdentity = identity ?? throw new InvalidOperationException("The discovered row must contain a process creation time.");
            var currentRow = WindowInfo.GetWindowInfo(handle);
            Require(!ReferenceEquals(currentRow, staleRow) && currentRow.OwningProcessId == target.Id,
                "Discovering the same HWND with a new process instance must replace its cached row.");
            Require(Equals(currentIdentity.GetValue(currentRow), creationTime),
                "The refreshed row must carry the live process creation time.");

            currentIdentity.SetValue(staleRow, 0L);
            VerifyRejected(staleRow, "An unknown process instance must be rejected.");

            currentIdentity.SetValue(staleRow, creationTime - 1);
            picker.SelectedItem = staleRow;
            Await(() => chooser.WindowInfos.CurrentItem is null && picker.SelectedItem is null
                        && FindFixtureRow() is { } freshRow && !ReferenceEquals(freshRow, staleRow)
                        && !AppChooser.InspectCommand.CanExecute(null, chooser)
                        && !AppChooser.MagnifyCommand.CanExecute(null, chooser),
                "Selection observation must remove a stale instance and require the user to select the current one.");
            Require(!chooser.HasTargetExitNotice && !helperWasStarted(),
                "Replacing a stale selection must not report the live fixture as exited or start the helper.");

            var refreshedRow = FindFixtureRow() ?? throw new InvalidOperationException("The current fixture row must be available.");
            Require(InvokeAttach(refreshedRow).Success, "A row for the current process instance must attach successfully.");
            verifyAttempt(target.Id);
            Console.WriteLine("PASS: launcher blocks stale and unknown process identities before starting the helper and accepts a fresh row for the same PID and HWND.");
        }
        finally
        {
            identity?.SetValue(staleRow, creationTime);
        }

        WindowInfo? FindFixtureRow()
            => picker.Items.OfType<WindowInfo>().SingleOrDefault(row => row.OwningProcessId == target.Id && row.HWnd == handle);

        AttachResult InvokeAttach(WindowInfo row)
        {
            prepareHelper();
            var attempt = attach.Invoke(row, new object[] { SnoopStartTarget.SnoopUI, Guid.Empty }) as Task<AttachResult>
                ?? throw new InvalidOperationException("The GUI attachment entry point must return an attach task.");
            Await(() => attempt.IsCompleted, "The process-instance attachment check must complete.", TimeSpan.FromSeconds(10));
            return attempt.GetAwaiter().GetResult();
        }

        void VerifyRejected(WindowInfo row, string message)
        {
            var result = InvokeAttach(row);
            Require(!helperWasStarted(), "A stale or unknown process instance must be rejected before starting the helper.");
            Require(!result.Success && result.AttachException is not null, message);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
