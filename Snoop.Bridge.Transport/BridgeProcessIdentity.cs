namespace Snoop.Bridge.Transport;

using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using FileTime = System.Runtime.InteropServices.ComTypes.FILETIME;

public readonly record struct BridgeProcessIdentity
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x100000;
    private const uint WaitTimeout = 0x102;

    public BridgeProcessIdentity(int processId, long creationTime)
    {
        if (processId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(processId));
        }

        if (creationTime <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(creationTime));
        }

        this.ProcessId = processId;
        this.CreationTime = creationTime;
    }

    public int ProcessId { get; }

    public long CreationTime { get; }

    public static BridgeProcessIdentity Current
    {
        get
        {
            var pid = NativeMethods.GetCurrentProcessId();
            using var process = NativeMethods.OpenProcess(QueryLimitedInformation, false, pid);
            var creation = ReadCreationTime(process);
            if (creation <= 0)
            {
                throw new InvalidOperationException("The local process instance could not be identified.");
            }

            return new BridgeProcessIdentity(checked((int)pid), creation);
        }
    }

    internal SafeProcessHandle PinExpected(uint peerProcessId)
    {
        if (this.ProcessId <= 0 || this.CreationTime <= 0 || peerProcessId != this.ProcessId)
        {
            throw new IOException("The local pipe peer is not the expected process.");
        }

        var process = NativeMethods.OpenProcess(QueryLimitedInformation | Synchronize, false, peerProcessId);
        if (ReadCreationTime(process) == this.CreationTime && NativeMethods.WaitForSingleObject(process, 0) == WaitTimeout)
        {
            return process;
        }

        process.Dispose();
        throw new IOException("The local pipe peer is not the expected process instance.");
    }

    private static long ReadCreationTime(SafeProcessHandle process)
        => !process.IsInvalid && NativeMethods.GetProcessTimes(process, out var creation, out _, out _, out _)
            ? ((long)creation.dwHighDateTime << 32) | (uint)creation.dwLowDateTime
            : 0;

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern SafeProcessHandle OpenProcess(
            uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessTimes(SafeProcessHandle process, out FileTime creation, out FileTime exit,
            out FileTime kernel, out FileTime user);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    }
}
