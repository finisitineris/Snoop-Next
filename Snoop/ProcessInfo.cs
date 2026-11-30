namespace Snoop;

using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Snoop.Data;
using Snoop.Infrastructure;
using Snoop.Next.Localization;

public class ProcessInfo
{
    private bool? isOwningProcessElevated;
    private TargetRuntime? targetRuntimes;
    private string? targetArchitecture;

    public ProcessInfo(int processId)
        : this(Process.GetProcessById(processId))
    {
    }

    public ProcessInfo(Process process)
        : this(process, null)
    {
    }

    internal ProcessInfo(Process process, long? targetCreationTime)
    {
        this.Process = process;
        this.TargetCreationTime = targetCreationTime;
    }

    public Process Process { get; }

    internal long? TargetCreationTime { get; }

    public bool IsProcessElevated => this.isOwningProcessElevated ??= NativeMethods.IsProcessElevated(this.Process);

    internal TargetRuntime TargetRuntimes => this.targetRuntimes ??= this.ReadTargetRuntimes();

    internal string TargetArchitecture => this.targetArchitecture ??= this.ReadTargetArchitecture();

    private TargetRuntime ReadTargetRuntimes()
    {
        var runtimes = TargetRuntime.None;
        foreach (var module in NativeMethods.GetModules(this.Process))
        {
            if (string.Equals(module.szModule, "coreclr.dll", StringComparison.OrdinalIgnoreCase))
            {
                runtimes |= TargetRuntime.CoreClr;
            }
            else if (string.Equals(module.szModule, "clr.dll", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(module.szModule, "mscorwks.dll", StringComparison.OrdinalIgnoreCase))
            {
                runtimes |= TargetRuntime.NetFramework;
            }
        }

        return runtimes;
    }

    private string ReadTargetArchitecture()
    {
        try
        {
            return NativeMethods.GetArchitecture(this.Process);
        }
        catch (Exception)
        {
            // A failed read (for example, an exited process) has no architecture to match.
            return string.Empty;
        }
    }

    public AttachResult Snoop(IntPtr targetHwnd) => this.Attach(targetHwnd, SnoopStartTarget.SnoopUI);

    public AttachResult Magnify(IntPtr targetHwnd) => this.Attach(targetHwnd, SnoopStartTarget.Zoomer);

    internal static Task<AttachResult> AttachAsync(
        int processId, IntPtr targetHwnd, long processCreationTime, SnoopStartTarget startTarget, Guid launcherReturnToken,
        Guid attachmentId = default, int hostProcessId = 0, long hostCreationTime = 0, CancellationToken cancellationToken = default)
    {
        if (processCreationTime == 0)
        {
            return Task.FromResult(TargetUnavailable());
        }

        try
        {
            // Capture mutable host settings and system language before leaving the dispatcher.
            var settings = CreateTransientSettingsData(startTarget, targetHwnd);
            settings.McpAttachmentId = attachmentId;
            settings.McpHostProcessId = hostProcessId;
            settings.McpHostCreationTime = hostCreationTime;
            if (launcherReturnToken != Guid.Empty)
            {
                using var launcher = Process.GetCurrentProcess();
                settings.LauncherReturnToken = launcherReturnToken;
                settings.LauncherProcessId = launcher.Id;
            }

            var completion = new TaskCompletionSource<AttachResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() => completion.SetResult(
                AttachOnWorker(processId, targetHwnd, processCreationTime, settings, cancellationToken)))
            {
                Name = "Snoop_AttachWorker",
                // An MCP helper may still read the guarded file after the chooser closes.
                IsBackground = attachmentId == Guid.Empty
            };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            return completion.Task;
        }
        catch (Exception ex)
        {
            return Task.FromResult(new AttachResult(ex));
        }
    }

    private static AttachResult AttachOnWorker(
        int processId, IntPtr targetHwnd, long processCreationTime, TransientSettingsData settings, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Keep the verified process object alive until the helper returns, so its PID cannot be reused.
            using var verifiedProcess = NativeMethods.OpenVerifiedWindowProcess(targetHwnd, processId, processCreationTime);
            if (verifiedProcess is null)
            {
                return TargetUnavailable();
            }

            using var process = Process.GetProcessById(processId);
            new ProcessInfo(process, processCreationTime).Launch(targetHwnd, settings, cancellationToken);
            return new AttachResult();
        }
        catch (Exception ex)
        {
            return new AttachResult(ex);
        }
    }

    internal static AttachResult TargetUnavailable()
        => new(new InvalidOperationException(LocalizationManager.Default["Chooser.TargetUnavailable"]));

    private AttachResult Attach(IntPtr targetHwnd, SnoopStartTarget startTarget)
    {
        var isUiThread = Application.Current?.CheckAccess() == true;
        if (isUiThread)
        {
            Mouse.OverrideCursor = Cursors.Wait;
        }

        try
        {
            this.Launch(targetHwnd, CreateTransientSettingsData(startTarget, targetHwnd));
        }
        catch (Exception e)
        {
            return new AttachResult(e);
        }
        finally
        {
            if (isUiThread)
            {
                Mouse.OverrideCursor = null;
            }
        }

        return new AttachResult();
    }

    private void Launch(IntPtr targetHwnd, TransientSettingsData settings, CancellationToken cancellationToken = default)
    {
        var entryPoint = settings.McpAttachmentId == Guid.Empty ? nameof(SnoopManager.StartSnoop) : nameof(SnoopManager.StartMcpSnoop);
        InjectorLauncherManager.Launch(this, targetHwnd, typeof(SnoopManager).GetMethod(entryPoint)!, settings, cancellationToken);
    }

    private static TransientSettingsData CreateTransientSettingsData(SnoopStartTarget startTarget, IntPtr targetWindowHandle)
    {
        var settings = Settings.Default;

        return new TransientSettingsData
        {
            StartTarget = startTarget,
            TargetWindowHandle = targetWindowHandle.ToInt64(),

            MultipleAppDomainMode = settings.MultipleAppDomainMode,
            MultipleDispatcherMode = settings.MultipleDispatcherMode,
            SetOwnerWindow = settings.SetOwnerWindow,
            ShowActivated = settings.ShowActivated,
            EnableDiagnostics = settings.EnableDiagnostics,
            // Resolve "system" in the Snoop host. The injected process must
            // not infer its UI language from the inspected app's thread culture.
            LanguageTag = settings.LanguageTag == "system"
                ? LanguageTagPolicy.GetResourceLanguageTag(CultureInfo.CurrentUICulture)
                : settings.LanguageTag,
            ILSpyPath = settings.ILSpyPath
        };
    }
}
