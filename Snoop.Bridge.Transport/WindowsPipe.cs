namespace Snoop.Bridge.Transport;

using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

internal static class WindowsPipe
{
    private const uint Duplex = 0x00000003;
    private const uint FirstInstance = 0x00080000;
    private const uint Overlapped = 0x40000000;
    private const uint RejectRemoteClients = 0x00000008;
    private const uint BufferSize = 4096;

    public static NamedPipeServerStream CreateServer(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("The local pipe requires a Windows user SID.");
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        // NamedPipeClientStream opens with GENERIC_READ | GENERIC_WRITE, which includes CreateNewInstance.
        // The kernel's first-instance flag and a one-instance limit prevent a second server on this name.
        var access = PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions
                     | PipeAccessRights.Synchronize | PipeAccessRights.CreateNewInstance;
        security.AddAccessRule(new PipeAccessRule(user, access, AccessControlType.Allow));

        var descriptor = GCHandle.Alloc(security.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptor.AddrOfPinnedObject(),
            };
            var handle = NativeMethods.CreateNamedPipeW(@"\\.\pipe\" + name, Duplex | FirstInstance | Overlapped,
                RejectRemoteClients, 1, BufferSize, BufferSize, 0, ref attributes);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException("The local pipe could not be created.", new Win32Exception(error));
            }

            try
            {
                return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        finally
        {
            descriptor.Free();
        }
    }

    public static void GetProcessIds(PipeStream pipe, bool server, out uint clientPid, out uint serverPid)
    {
        var localPid = NativeMethods.GetCurrentProcessId();
        var handle = pipe.SafePipeHandle;
        uint peerSession = 0;
        var foundPeer = server
            ? NativeMethods.GetNamedPipeClientProcessId(handle, out var peerPid) && NativeMethods.GetNamedPipeClientSessionId(handle, out peerSession)
            : NativeMethods.GetNamedPipeServerProcessId(handle, out peerPid) && NativeMethods.GetNamedPipeServerSessionId(handle, out peerSession);
        if (!foundPeer || !NativeMethods.ProcessIdToSessionId(localPid, out var localSession))
        {
            throw new IOException("The local pipe peer could not be identified.");
        }

        if (localSession != peerSession)
        {
            throw new IOException("The local pipe peer is in a different Windows session.");
        }

        clientPid = server ? peerPid : localPid;
        serverPid = server ? localPid : peerPid;
    }

    public static SafeProcessHandle PinExpectedPeer(PipeStream pipe, bool server, BridgeProcessIdentity identity)
    {
        GetProcessIds(pipe, server, out var clientPid, out var serverPid);
        return identity.PinExpected(server ? clientPid : serverPid);
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode,
            uint maxInstances, uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes attributes);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;

        public IntPtr SecurityDescriptor;

        public int InheritHandle;
    }
}
