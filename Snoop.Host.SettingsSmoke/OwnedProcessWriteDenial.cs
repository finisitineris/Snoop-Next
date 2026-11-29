namespace Snoop.Host.SettingsSmoke;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

internal sealed class OwnedProcessWriteDenial : IDisposable
{
    private const uint DaclSecurityInformation = 0x00000004;
    private const int ProcessVmWrite = 0x00000020;
    private const int ErrorInsufficientBuffer = 122;
    private const uint TokenAdjustPrivileges = 0x00000020;
    private const uint PrivilegeRemoved = 0x00000004;
    private const int ErrorNotAllAssigned = 1300;

    private readonly SafeProcessHandle handle;
    private readonly int processId;
    private readonly byte[] originalDescriptor;
    private bool disposed;

    private OwnedProcessWriteDenial(SafeProcessHandle handle, int processId, byte[] originalDescriptor)
    {
        this.handle = handle;
        this.processId = processId;
        this.originalDescriptor = originalDescriptor;
    }

    internal static void RemoveTestDebugPrivilege()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges, out var token))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the packaged smoke process token.");
        }

        using (token)
        {
            if (!LookupPrivilegeValueW(null, "SeDebugPrivilege", out var debugPrivilege))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not identify the Windows debug privilege.");
            }

            // CLR4 enables SeDebugPrivilege on first process query if the token still has it.
            // Remove it from this dedicated smoke process so its native helper also honors the fixture DACL.
            var change = new TokenPrivileges { Count = 1, Privilege = debugPrivilege, Attributes = PrivilegeRemoved };
            var adjusted = AdjustTokenPrivileges(token, false, ref change, 0, IntPtr.Zero, IntPtr.Zero);
            var error = Marshal.GetLastWin32Error();
            if (!adjusted || error is not (0 or ErrorNotAllAssigned))
            {
                throw new Win32Exception(error, "Could not remove the debug privilege from the packaged smoke process.");
            }

            Console.WriteLine(error == ErrorNotAllAssigned
                ? "Native attach precondition: the packaged smoke process has no debug privilege."
                : "Native attach precondition: removed debug privilege from the packaged smoke process.");
        }
    }

    internal static OwnedProcessWriteDenial Apply(Process fixture)
    {
        var processId = fixture.Id;
        // Use the handle returned when the harness started the fixture. The scope ends before fixture disposal.
        var handle = fixture.SafeHandle;
        using var identity = WindowsIdentity.GetCurrent();
        var account = identity.User ?? throw new InvalidOperationException("The test account must have a Windows user SID.");

        var original = ReadDescriptor(handle, processId);
        var descriptor = new RawSecurityDescriptor(original, 0);
        var acl = descriptor.DiscretionaryAcl
                  ?? throw new InvalidOperationException($"The owned WPF fixture PID {processId} has no DACL to preserve.");
        // Preserve query and synchronization rights. Deny the memory write required for attachment.
        acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessDenied, ProcessVmWrite, account, false, null));
        var restricted = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(restricted, 0);

        if (!SetKernelObjectSecurity(handle, DaclSecurityInformation, restricted))
        {
            throw AccessError(Marshal.GetLastWin32Error(), processId, "apply the write denial");
        }

        return new OwnedProcessWriteDenial(handle, processId, original);
    }

    public void Dispose()
    {
        if (!this.disposed && !SetKernelObjectSecurity(this.handle, DaclSecurityInformation, this.originalDescriptor))
        {
            throw AccessError(Marshal.GetLastWin32Error(), this.processId, "restore the original DACL");
        }

        this.disposed = true;
    }

    private static byte[] ReadDescriptor(SafeProcessHandle process, int processId)
    {
        if (GetKernelObjectSecurity(process, DaclSecurityInformation, null, 0, out var length))
        {
            throw new InvalidOperationException($"Windows did not report the DACL buffer size for the owned WPF fixture PID {processId}.");
        }

        var error = Marshal.GetLastWin32Error();
        if (error != ErrorInsufficientBuffer || length <= 0)
        {
            throw AccessError(error, processId, "measure the original DACL");
        }

        var descriptor = new byte[length];
        if (!GetKernelObjectSecurity(process, DaclSecurityInformation, descriptor, descriptor.Length, out _))
        {
            throw AccessError(Marshal.GetLastWin32Error(), processId, "read the original DACL");
        }

        return descriptor;
    }

    private static Win32Exception AccessError(int error, int processId, string operation)
        => new(error, $"Could not {operation} for the owned WPF fixture PID {processId} (Windows error {error}).");

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out Luid luid);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(
        SafeProcessHandle process,
        uint securityInformation,
        [Out] byte[]? descriptor,
        int length,
        out int requiredLength);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(SafeProcessHandle process, uint securityInformation, byte[] descriptor);

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint Count;
        public Luid Privilege;
        public uint Attributes;
    }
}
