namespace Snoop;

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

[SupportedOSPlatform("windows")]
internal static class UiaProcessJob
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x00002000;

    public static SafeWaitHandle Create()
    {
        // An unnamed and non-inheritable handle belongs only to the fixture Host.
        var job = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
        var limits = new ExtendedLimitInformation
        {
            BasicLimitInformation = new() { LimitFlags = KillOnJobClose },
        };
        if (!job.IsInvalid && NativeMethods.SetInformationJobObject(
                job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            return job;
        }

        var error = Marshal.GetLastPInvokeError();
        job.Dispose();
        throw new Win32Exception(error, "Could not create the UIA fixture job.");
    }

    public static void AddProcess(SafeWaitHandle job, SafeProcessHandle process)
    {
        if (!NativeMethods.AssignProcessToJobObject(job, process))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not assign a UIA child process to its Host job.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        public static extern SafeWaitHandle CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetInformationJobObject(
            SafeWaitHandle job, int informationClass, ref ExtendedLimitInformation information, uint length);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(SafeWaitHandle job, SafeProcessHandle process);
    }
}
