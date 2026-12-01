namespace Snoop;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

internal sealed record DiscoveryCandidate(int Pid, string Name, DateTimeOffset ProcessStartUtc, string Architecture);

internal sealed record DiscoverySnapshot(IReadOnlyList<DiscoveryCandidate> Candidates, bool Partial);

[SupportedOSPlatform("windows")]
internal sealed class WindowsTargetDiscovery
{
    private const int WindowLimit = 2048;
    private const int CandidateLimit = 512;
    private const int NameLimit = 128;
    private const uint QueryLimitedInformation = 0x00001000;
    private const uint Synchronize = 0x00100000;
    private const uint TokenQuery = 0x0008;
    private const uint WaitTimeout = 0x00000102;
    private const uint RootAncestor = 2;
    private const int DwmWindowAttributeCloaked = 14;
    private static readonly TimeSpan ScanBudget = TimeSpan.FromMilliseconds(750);
    private static readonly long MaximumFileTime = DateTime.MaxValue.ToFileTimeUtc();

    public DiscoveryCandidate? Find(int processId, long processCreationTime, CancellationToken cancellationToken)
    {
        var snapshot = this.Capture(string.Empty, cancellationToken, processId);
        var candidate = snapshot.Candidates.Count == 1 ? snapshot.Candidates[0] : null;
        return candidate?.ProcessStartUtc.UtcDateTime.ToFileTimeUtc() == processCreationTime ? candidate : null;
    }

    public DiscoverySnapshot Capture(string query, CancellationToken cancellationToken, int? targetProcess = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (!Environment.UserInteractive
            || identity.User is not { } user
            || !NativeMethods.ProcessIdToSessionId(Environment.ProcessId, out var session))
        {
            return new DiscoverySnapshot(Array.Empty<DiscoveryCandidate>(), Partial: false);
        }

        var candidates = new List<DiscoveryCandidate>();
        var acceptedPids = new HashSet<int>();
        var className = new StringBuilder(256);
        var imageName = new StringBuilder(32768);
        var windowsVisited = 0;
        var elapsed = Stopwatch.StartNew();
        // NULL selects the calling thread's desktop without opening other desktops or window stations.
        var completed = NativeMethods.EnumDesktopWindows(IntPtr.Zero, CaptureWindow, IntPtr.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        candidates.Sort(static (left, right) => left.Pid.CompareTo(right.Pid));
        return new DiscoverySnapshot(candidates, Partial: !completed);

        bool CaptureWindow(IntPtr window, IntPtr parameter)
        {
            if (cancellationToken.IsCancellationRequested
                || windowsVisited >= WindowLimit
                || candidates.Count >= CandidateLimit
                || elapsed.Elapsed >= ScanBudget)
            {
                return false;
            }

            windowsVisited++;
            if (NativeMethods.GetWindowThreadProcessId(window, out var pid) == 0
                || pid <= 0
                || (targetProcess.HasValue && pid != targetProcess.GetValueOrDefault())
                || acceptedPids.Contains(pid)
                || !IsVisibleWpfWindow(window, className))
            {
                return true;
            }

            var candidate = Describe(window, pid, session, user, query, imageName, className);
            if (elapsed.Elapsed >= ScanBudget)
            {
                return false;
            }

            if (candidate is not null)
            {
                acceptedPids.Add(pid);
                candidates.Add(candidate);
            }

            return true;
        }
    }

    public static SafeProcessHandle? OpenSelectedWindow(IntPtr window, out int processId, out long creationTime)
    {
        processId = 0;
        creationTime = 0;
        if (!Environment.UserInteractive || !IsVisibleRoot(window) || !IsOnCurrentDesktop(window)
            || NativeMethods.GetWindowThreadProcessId(window, out processId) == 0 || processId <= 0
            || !NativeMethods.ProcessIdToSessionId(Environment.ProcessId, out var session)
            || !NativeMethods.ProcessIdToSessionId(processId, out var ownerSession) || ownerSession != session)
        {
            return null;
        }

        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (identity.User is not { } user)
        {
            return null;
        }

        SafeProcessHandle? process = NativeMethods.OpenProcess(QueryLimitedInformation | Synchronize, false, processId);
        try
        {
            if (process.IsInvalid || !IsSameUser(process, user)
                || !NativeMethods.GetProcessTimes(process, out var creation, out _, out _, out _)
                || NativeMethods.WaitForSingleObject(process, 0) != WaitTimeout
                || NativeMethods.GetWindowThreadProcessId(window, out var actualPid) == 0 || actualPid != processId
                || !IsVisibleRoot(window))
            {
                return null;
            }

            creationTime = ((long)creation.dwHighDateTime << 32) | (uint)creation.dwLowDateTime;
            if (creationTime <= 0 || creationTime > MaximumFileTime)
            {
                return null;
            }

            var selected = process;
            process = null;
            return selected;
        }
        finally
        {
            process?.Dispose();
        }
    }

    internal static bool IsSelectedWindowCurrent(IntPtr window, int processId)
        => NativeMethods.GetWindowThreadProcessId(window, out var owner) != 0 && owner == processId && IsVisibleRoot(window);

    private static DiscoveryCandidate? Describe(
        IntPtr window, int pid, uint session, SecurityIdentifier user, string query,
        StringBuilder imageName, StringBuilder className)
    {
        using var process = NativeMethods.OpenProcess(QueryLimitedInformation | Synchronize, false, pid);
        if (process.IsInvalid
            || !NativeMethods.ProcessIdToSessionId(pid, out var ownerSession)
            || ownerSession != session
            || !IsSameUser(process, user)
            || !NativeMethods.GetProcessTimes(process, out var creation, out _, out _, out _))
        {
            return null;
        }

        var created = ((long)creation.dwHighDateTime << 32) | (uint)creation.dwLowDateTime;
        if (created <= 0 || created > MaximumFileTime)
        {
            return null;
        }

        var length = imageName.Capacity;
        if (!NativeMethods.QueryFullProcessImageNameW(process, 0, imageName, ref length))
        {
            return null;
        }

        var name = GetExecutableName(imageName, length);
        if (name.Length == 0 || !name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var architecture = GetArchitecture(process);
        if (NativeMethods.WaitForSingleObject(process, 0) != WaitTimeout
            || NativeMethods.GetWindowThreadProcessId(window, out var actualPid) == 0
            || actualPid != pid
            || !IsVisibleWpfWindow(window, className))
        {
            return null;
        }

        return new DiscoveryCandidate(pid, name, new DateTimeOffset(DateTime.FromFileTimeUtc(created)), architecture);
    }

    private static bool IsVisibleWpfWindow(IntPtr window, StringBuilder className)
        => NativeMethods.IsWindowVisible(window)
           && NativeMethods.GetClassNameW(window, className, className.Capacity) > 0
           && WpfWindowClass.IsMatch(className.ToString())
           && NativeMethods.DwmGetWindowAttribute(window, DwmWindowAttributeCloaked, out var cloaked, sizeof(int)) >= 0
           && cloaked == 0;

    private static bool IsVisibleRoot(IntPtr window)
        => window != IntPtr.Zero
           && NativeMethods.GetAncestor(window, RootAncestor) == window
           && NativeMethods.IsWindowVisible(window)
           && NativeMethods.DwmGetWindowAttribute(window, DwmWindowAttributeCloaked, out var cloaked, sizeof(int)) >= 0
           && cloaked == 0;

    private static bool IsOnCurrentDesktop(IntPtr target)
    {
        var found = false;
        var remaining = WindowLimit;
        var elapsed = Stopwatch.StartNew();
        NativeMethods.EnumDesktopWindows(IntPtr.Zero, MatchWindow, IntPtr.Zero);
        return found;

        bool MatchWindow(IntPtr window, IntPtr parameter)
        {
            found = window == target;
            return !found && --remaining > 0 && elapsed.Elapsed < ScanBudget;
        }
    }

    private static bool IsSameUser(SafeProcessHandle process, SecurityIdentifier user)
    {
        if (!NativeMethods.OpenProcessToken(process, TokenQuery, out var token))
        {
            token?.Dispose();
            return false;
        }

        using (token)
        {
            try
            {
                using var owner = new WindowsIdentity(token.DangerousGetHandle());
                return owner.User is { } ownerUser && user.Equals(ownerUser);
            }
            catch (Exception exception) when (exception is ArgumentException or SecurityException or UnauthorizedAccessException)
            {
                // Inaccessible or vanished candidates do not enter the discovery snapshot.
                return false;
            }
        }
    }

    private static string GetExecutableName(StringBuilder path, int length)
    {
        var start = length;
        while (start > 0 && path[start - 1] is not ('\\' or '/'))
        {
            start--;
        }

        if (length - start >= 4 && path.ToString(length - 4, 4).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            length -= 4;
        }

        length = Math.Min(length - start, NameLimit);
        if (length > 0 && char.IsHighSurrogate(path[start + length - 1]))
        {
            length--;
        }

        return path.ToString(start, length);
    }

    private static string GetArchitecture(SafeProcessHandle process)
    {
        if (!NativeMethods.IsWow64Process2(process, out var processMachine, out var nativeMachine))
        {
            return "unknown";
        }

        return (processMachine == 0 ? nativeMachine : processMachine) switch
        {
            0x014c => "x86",
            0x8664 => "x64",
            0xaa64 => "arm64",
            _ => "unknown",
        };
    }

    private static class NativeMethods
    {
        [return: MarshalAs(UnmanagedType.Bool)]
        public delegate bool WindowCallback(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumDesktopWindows(IntPtr desktop, WindowCallback callback, IntPtr parameter);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern IntPtr GetAncestor(IntPtr window, uint flags);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr window, StringBuilder className, int capacity);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        public static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ProcessIdToSessionId(int processId, out uint sessionId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern SafeProcessHandle OpenProcess(
            uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessTimes(
            SafeProcessHandle process, out FILETIME creation, out FILETIME exit, out FILETIME kernel, out FILETIME user);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder name, ref int length);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWow64Process2(SafeProcessHandle process, out ushort processMachine, out ushort nativeMachine);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    }
}
