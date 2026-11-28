namespace Snoop;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Snoop.Data;
using Snoop.Infrastructure;

public class WindowInfo
{
    private static readonly ConcurrentDictionary<IntPtr, WindowInfo> windowInfoCache = new();

    // we have to match "HwndWrapper[{0};{1};{2}]" which is used at https://referencesource.microsoft.com/#WindowsBase/Shared/MS/Win32/HwndWrapper.cs,2a8e13c293bb3f8c
    private static readonly Regex windowClassNameRegex = new(@"^HwndWrapper\[.*;.*;.*\]$", RegexOptions.Compiled);

    private ProcessInfo? owningProcessInfo;
    private readonly long processCreationTime;

    private static readonly int snoopProcessId = Process.GetCurrentProcess().Id;

    private WindowInfo(IntPtr hwnd, int processId, long processCreationTime, Process? owningProcess)
    {
        this.HWnd = hwnd;
        this.OwningProcessId = processId;
        this.processCreationTime = processCreationTime;
        if (owningProcess is not null && owningProcess.Id == processId)
        {
            this.owningProcessInfo = new(owningProcess);
        }
    }

    public static WindowInfo GetWindowInfo(IntPtr hwnd, Process? owningProcess = null)
    {
        if (NativeMethods.GetWindowThreadProcessId(hwnd, out var processId) == 0 || processId <= 0)
        {
            return new WindowInfo(hwnd, 0, 0, null);
        }

        using var process = NativeMethods.OpenProcess(NativeMethods.ProcessAccessFlags.QueryLimitedInformation, false, processId);
        var creationTime = NativeMethods.GetProcessCreationFileTime(process);
        if (!IsOwnedByProcess(hwnd, processId))
        {
            return new WindowInfo(hwnd, 0, 0, null);
        }

        if (creationTime == 0)
        {
            return new WindowInfo(hwnd, processId, 0, owningProcess);
        }

        return windowInfoCache.AddOrUpdate(
            hwnd,
            _ => new WindowInfo(hwnd, processId, creationTime, owningProcess),
            (_, cached) => cached.OwningProcessId == processId && cached.processCreationTime == creationTime
                ? cached
                : new WindowInfo(hwnd, processId, creationTime, owningProcess));
    }

    public static void ClearCachedWindowHandleInfo()
    {
        windowInfoCache.Clear();
    }

    private bool? isValidProcess;

    public bool IsValidProcess
    {
        get
        {
            if (this.isValidProcess is not null)
            {
                return this.isValidProcess.Value;
            }

            this.isValidProcess = false;

            try
            {
                if (this.HWnd == IntPtr.Zero)
                {
                    return this.isValidProcess.Value;
                }

                if (this.OwningProcessId <= 0)
                {
                    this.isValidProcess = false;
                    return this.isValidProcess.Value;
                }

                // else determine the process validity and cache it.
                if (this.OwningProcessId == snoopProcessId)
                {
                    this.isValidProcess = false;

                    // the above line stops the user from snooping on snoop, since we assume that ... that isn't their goal.
                    // to get around this, the user can bring up two snoops and use the second snoop ... to snoop the first snoop.
                    // well, that let's you snoop the app chooser. in order to snoop the main snoop ui, you have to bring up three snoops.
                    // in this case, bring up two snoops, as before, and then bring up the third snoop, using it to snoop the first snoop.
                    // since the second snoop inserted itself into the first snoop's process, you can now spy the main snoop ui from the
                    // second snoop (bring up another main snoop ui to do so). pretty tricky, huh! and useful!
                }
                else
                {
                    // WPF-Windows have a defined class name
                    if (windowClassNameRegex.IsMatch(this.ClassName))
                    {
                        this.isValidProcess = true;
                    }

                    if (this.isValidProcess == false)
                    {
                        // a process is valid to snoop if it contains a dependency on milcore (wpfgfx).
                        // this includes the files:
                        // wpfgfx_v0300.dll (WPF 3.0/3.5 Full)
                        // wpfgrx_v0400.dll (WPF 4.0 Full)
                        // wpfgfx_cor3.dll (WPF 3.0/3.1 Core)
                        // wpfgfx_cor3.dll (WPF 5.0 Core)
                        // wpfgfx_net6.dll (WPF 6.0 Core)
                        foreach (var module in NativeMethods.GetModulesFromWindowHandle(this.HWnd))
                        {
                            if (module.szModule.StartsWith("wpfgfx_", StringComparison.OrdinalIgnoreCase))
                            {
                                this.isValidProcess = true;
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                // ignored
            }

            return this.isValidProcess.Value;
        }
    }

    public int OwningProcessId { get; }

    internal long ProcessCreationTime => this.processCreationTime;

    public ProcessInfo? OwningProcessInfo
    {
        get
        {
            if (this.owningProcessInfo is not null)
            {
                return this.owningProcessInfo;
            }

            try
            {
                var windowProcess = Process.GetProcessById(this.OwningProcessId);

                return this.owningProcessInfo = new(windowProcess);
            }
            catch
            {
                return null;
            }
        }
    }

    public IntPtr HWnd { get; }

    public string Description
    {
        get
        {
            try
            {
                return $"{this.WindowTitle} - {this.ProcessName ?? string.Empty} [{this.OwningProcessId}]";
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // The PID remains useful if the process exits before the failure message is shown.
                return $"PID {this.OwningProcessId}";
            }
        }
    }

    internal AttachResult Attach(Func<ProcessInfo, IntPtr, AttachResult> action)
    {
        using var verifiedProcess = OpenVerifiedProcess(this.HWnd, this.OwningProcessId, this.processCreationTime);
        if (verifiedProcess is null)
        {
            return ProcessInfo.TargetUnavailable();
        }

        try
        {
            using var process = Process.GetProcessById(this.OwningProcessId);
            return action(new ProcessInfo(process), this.HWnd);
        }
        catch (ArgumentException)
        {
            return ProcessInfo.TargetUnavailable();
        }
    }

    internal Task<AttachResult> AttachAsync(SnoopStartTarget startTarget, Guid launcherReturnToken)
        => ProcessInfo.AttachAsync(this.OwningProcessId, this.HWnd, this.processCreationTime, startTarget, launcherReturnToken);

    internal static bool IsOwnedByProcess(IntPtr hwnd, int expectedProcessId)
        => NativeMethods.GetWindowThreadProcessId(hwnd, out var processId) != 0 && processId == expectedProcessId;

    internal static NativeMethods.ProcessHandle? OpenVerifiedProcess(IntPtr hwnd, int processId, long expectedCreationTime)
    {
        if (expectedCreationTime == 0 || !IsOwnedByProcess(hwnd, processId))
        {
            return null;
        }

        var process = NativeMethods.OpenProcess(
            NativeMethods.ProcessAccessFlags.QueryLimitedInformation | NativeMethods.ProcessAccessFlags.Synchronize, false, processId);
        if (NativeMethods.GetProcessCreationFileTime(process) != expectedCreationTime
            || NativeMethods.WaitForSingleObject(process, 0) != NativeMethods.WaitResult.WAIT_TIMEOUT
            || !IsOwnedByProcess(hwnd, processId))
        {
            process.Dispose();
            return null;
        }

        return process;
    }

    #region UI Binding sources

    public string WindowTitle
    {
        get
        {
            var windowTitle = NativeMethods.GetText(this.HWnd);

            if (string.IsNullOrEmpty(windowTitle) || windowTitle == "CiceroUIWndFrame")
            {
                try
                {
                    windowTitle = this.OwningProcessInfo?.Process.MainWindowTitle;
                }
                catch (InvalidOperationException)
                {
                    // The process closed while we were trying to evaluate it
                    return string.Empty;
                }
            }

            return windowTitle ?? string.Empty;
        }
    }

    public string? ProcessName => this.OwningProcessInfo?.Process.ProcessName;

    #endregion

    public string ClassName => NativeMethods.GetClassName(this.HWnd);

    public string TraceInfo => $"{this.Description} [{this.HWnd.ToInt64():X8}] {this.ClassName}";

    public override string ToString()
    {
        return this.Description;
    }
}
