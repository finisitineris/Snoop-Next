namespace Snoop;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

internal enum McpHostState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Failed,
}

internal enum McpHostError
{
    None,
    MissingExecutable,
    UnsupportedArchitecture,
    RuntimeUnavailable,
    PortInUse,
    StartFailed,
    UnexpectedExit,
    StopFailed,
    ClientControlFailed,
    UiaTargetUnavailable,
    UiaWorkerMissing,
}

internal sealed class McpClientConfiguration
{
    public McpClientConfiguration(Guid clientId, string configuration)
    {
        this.ClientId = clientId;
        this.Configuration = configuration;
    }

    public Guid ClientId { get; }

    public string Configuration { get; }
}

internal sealed partial class McpHostController : IDisposable
{
    public const int DefaultPort = McpHostControl.DefaultPort;
    private const int DotnetRuntimeNotFound = unchecked((int)0x80008083);
    private const int DotnetFrameworkNotFound = unchecked((int)0x80008096);
    private static readonly TimeSpan ClientCommandTimeout = TimeSpan.FromSeconds(5);

    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly List<Guid> clients = new();
    private readonly SemaphoreSlim controlWrite = new(1);
    private Process? host;
    private McpAuditReader? auditReader;
    private Process? clientOperation;
    private bool disposed;

    public event EventHandler? Changed;

    public event EventHandler? AuditChanged;

    public event EventHandler? AttachConsentChanged;

    public McpHostState State { get; private set; }

    public McpHostError Error { get; private set; }

    public int Port { get; private set; } = DefaultPort;

    public string Endpoint => GetEndpoint(this.Port);

    public IReadOnlyList<McpAuditEntry> AuditEntries => this.auditReader?.Snapshot() ?? Array.Empty<McpAuditEntry>();

    public IReadOnlyList<Guid> Clients => this.clients.ToArray();

    public McpAttachRequest? PendingAttach { get; private set; }

    public bool IsClientOperationPending => this.clientOperation is not null;

    public bool CanPairClient => this.HasClientControl && this.clients.Count < McpHostControl.MaximumClients;

    private bool HasClientControl => !this.disposed && !this.IsClientOperationPending
                                     && this.State == McpHostState.Running && this.Error == McpHostError.None;

    public static string GetEndpoint(int port) => McpHostControl.GetEndpoint(port);

    public async Task StartAsync(int port)
    {
        this.dispatcher.VerifyAccess();
        if (this.disposed || this.host is not null || this.State is not (McpHostState.Stopped or McpHostState.Failed))
        {
            return;
        }

        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        this.Port = port;
        this.SetState(McpHostState.Starting);
        if (this.disposed)
        {
            return;
        }

        this.SetAuditReader(null);
        var architecture = GetNativeArchitecture();
        if (architecture is null)
        {
            this.SetState(McpHostState.Failed, McpHostError.UnsupportedArchitecture);
            return;
        }

        var executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "McpHost", architecture, "Snoop.McpHost.exe");
        if (!File.Exists(executable))
        {
            this.SetState(McpHostState.Failed, McpHostError.MissingExecutable);
            return;
        }

        var arguments = port.ToString(CultureInfo.InvariantCulture);
        using var selectedProcess = this.UiaWindow is { } window ? OpenUiaTarget(window) : null;
        if (this.IsUiaScope)
        {
            if (selectedProcess is null || this.UiaWindow is not { } target)
            {
                this.UiaWindow = null;
                this.SetState(McpHostState.Failed, McpHostError.UiaTargetUnavailable);
                return;
            }

            var worker = UiaDesktopClient.GetPackagedWorkerPath(architecture);
            if (!File.Exists(worker))
            {
                this.SetState(McpHostState.Failed, McpHostError.UiaWorkerMissing);
                return;
            }

            arguments = FormattableString.Invariant(
                $"{port} --uia-window {target.HWnd.ToInt64()} {target.OwningProcessId} {target.ProcessCreationTime} \"{worker}\"");
        }

        var candidate = new Process
        {
            StartInfo = new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                WorkingDirectory = Path.GetDirectoryName(executable),
            },
        };
        candidate.StartInfo.EnvironmentVariables["DOTNET_DISABLE_GUI_ERRORS"] = "1";

        var error = McpHostError.StartFailed;
        try
        {
            if (candidate.Start())
            {
                this.host = candidate;
                candidate.StandardInput.WriteLine(McpHostControl.Start);
                candidate.StandardInput.Flush();
                var readiness = candidate.StandardOutput.ReadLineAsync();
                if (await Task.WhenAny(readiness, Task.Delay(TimeSpan.FromSeconds(12))) == readiness)
                {
                    var status = await readiness;
                    if (this.disposed)
                    {
                        return;
                    }

                    if (status == McpHostControl.Ready && !candidate.HasExited)
                    {
                        candidate.Exited += this.HandleUnexpectedExit;
                        candidate.EnableRaisingEvents = true;
                        var reader = new McpAuditReader(this.dispatcher);
                        this.SetAuditReader(reader);
                        reader.Start(candidate.StandardOutput);
                        this.SetState(McpHostState.Running);
                        return;
                    }

                    if (status == McpHostControl.PortInUse)
                    {
                        error = McpHostError.PortInUse;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException)
        {
            // The dashboard reports only a known startup error, without command output or credentials.
        }

        if (this.disposed)
        {
            return;
        }

        if (this.host is not null)
        {
            await this.StopCandidateAsync(candidate, McpHostState.Failed, error);
        }
        else
        {
            candidate.Dispose();
            this.SetState(McpHostState.Failed, error);
        }
    }

    public Task StopAsync()
    {
        this.dispatcher.VerifyAccess();
        return this.State == McpHostState.Running && this.host is { } current
            ? this.StopCandidateAsync(current, McpHostState.Stopped, McpHostError.None)
            : Task.CompletedTask;
    }

    public async Task<McpClientConfiguration?> PairClientAsync()
    {
        this.dispatcher.VerifyAccess();
        if (!this.CanPairClient || this.host is not { } current || this.auditReader is not { } reader)
        {
            return null;
        }

        var clientId = Guid.NewGuid();
        var key = new byte[32];
        using (var random = RandomNumberGenerator.Create())
        {
            random.GetBytes(key);
        }

        var token = BitConverter.ToString(key).Replace("-", string.Empty).ToLowerInvariant();
        Array.Clear(key, 0, key.Length);
        this.BeginClientOperation(current);
        try
        {
            var command = string.Join("\t", McpHostControl.AddClient, clientId.ToString("N"), token);
            if (!await this.SendClientCommandAsync(current, reader, clientId, command, McpClientResult.Added))
            {
                return null;
            }

            this.clients.Add(clientId);
            return new McpClientConfiguration(clientId, string.Join(
                Environment.NewLine,
                "{",
                "  \"transport\": \"streamable-http\",",
                $"  \"url\": \"{this.Endpoint}\",",
                $"  \"headers\": {{ \"Authorization\": \"Bearer {token}\" }}",
                "}"));
        }
        finally
        {
            this.EndClientOperation(current);
        }
    }

    public async Task<bool> RevokeClientAsync(Guid clientId)
    {
        this.dispatcher.VerifyAccess();
        if (!this.HasClientControl || !this.clients.Contains(clientId)
            || this.host is not { } current || this.auditReader is not { } reader)
        {
            return false;
        }

        this.BeginClientOperation(current);
        try
        {
            var command = string.Join("\t", McpHostControl.RemoveClient, clientId.ToString("N"));
            if (!await this.SendClientCommandAsync(current, reader, clientId, command, McpClientResult.Removed))
            {
                return false;
            }

            if (this.PendingAttach?.ClientId == clientId)
            {
                this.SetPendingAttach(null);
            }

            if (this.PendingWrite?.ClientId == clientId)
            {
                this.SetPendingWrite(null);
            }

            if (this.activeAttach?.Request.ClientId == clientId)
            {
                this.activeAttach = null;
                this.SetActiveWriteGrant(null);
            }

            if (this.approvedAttach?.Request.ClientId == clientId)
            {
                this.ClearApprovedAttach();
            }

            return this.clients.Remove(clientId);
        }
        finally
        {
            this.EndClientOperation(current);
        }
    }

    public async Task<bool> CompleteAttachConsentAsync(McpAttachRequest request, McpAttachOutcome outcome, WindowInfo? approvedTarget = null)
    {
        this.dispatcher.VerifyAccess();
        if (!ReferenceEquals(this.PendingAttach, request) || this.host is not { } current
            || this.State != McpHostState.Running || !this.clients.Contains(request.ClientId)
            || outcome is not (McpAttachOutcome.Approved or McpAttachOutcome.Denied or McpAttachOutcome.TargetExited
                or McpAttachOutcome.Cancelled or McpAttachOutcome.Busy or McpAttachOutcome.Unavailable))
        {
            return false;
        }

        if (outcome == McpAttachOutcome.Approved)
        {
            if (approvedTarget is null)
            {
                return false;
            }

            if (request.WindowHandle is { } hwnd)
            {
                var target = this.FindUiaTarget(request.ProcessId, request.ProcessCreationTime, hwnd);
                using var process = ReferenceEquals(target, approvedTarget) ? OpenUiaTarget(approvedTarget) : null;
                if (process is null)
                {
                    outcome = McpAttachOutcome.TargetExited;
                }
            }
            else
            {
                this.approvedAttach = new ApprovedAttach(request, approvedTarget);
            }
        }

        this.SetPendingAttach(null);
        if (await this.TryWriteControlAsync(current, McpAttachRequest.FormatDecision(request.RequestId, outcome)))
        {
            return true;
        }

        if (this.approvedAttach?.Request.RequestId == request.RequestId)
        {
            this.ClearApprovedAttach();
        }

        return false;
    }

    public void Dispose()
    {
        this.dispatcher.VerifyAccess();
        this.disposed = true;
        this.SetAuditReader(null);
        this.ClearClients();
        if (this.host is { } current)
        {
            this.host = null;
            // The stop task already owns the process and closes its control pipe.
            if (this.State != McpHostState.Stopping)
            {
                current.Exited -= this.HandleUnexpectedExit;
                CloseControlPipe(current);
                current.Dispose();
            }
        }
    }

    private async Task StopCandidateAsync(Process candidate, McpHostState nextState, McpHostError error)
    {
        this.ClearClients();
        this.SetState(McpHostState.Stopping);
        var exited = await Task.Run(() => TryStop(candidate));
        if (exited || this.disposed)
        {
            if (!this.disposed
                && error == McpHostError.StartFailed
                && candidate.ExitCode is DotnetRuntimeNotFound or DotnetFrameworkNotFound)
            {
                error = McpHostError.RuntimeUnavailable;
            }

            candidate.Exited -= this.HandleUnexpectedExit;
            candidate.Dispose();
            this.host = null;
            if (!this.disposed)
            {
                this.SetState(nextState, error);
            }

            return;
        }

        candidate.Exited -= this.HandleUnexpectedExit;
        candidate.Exited += this.HandleUnexpectedExit;
        candidate.EnableRaisingEvents = true;
        this.SetState(McpHostState.Running, McpHostError.StopFailed);
        if (candidate.HasExited)
        {
            this.HandleUnexpectedExit(candidate, EventArgs.Empty);
        }
    }

    private static bool TryStop(Process process)
    {
        CloseControlPipe(process);
        try
        {
            if (process.WaitForExit(5000))
            {
                return true;
            }

            process.Kill();
            return process.WaitForExit(2000);
        }
        catch (InvalidOperationException)
        {
            // The process exited before Kill could act on it.
            return true;
        }
        catch (Win32Exception)
        {
            return process.HasExited;
        }
    }

    private static void CloseControlPipe(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            // The host already closed its side of the pipe.
        }
    }

    private void HandleUnexpectedExit(object sender, EventArgs e)
    {
        this.dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(this.host, sender) && this.State == McpHostState.Running && this.host is { } stopped)
            {
                stopped.Exited -= this.HandleUnexpectedExit;
                stopped.Dispose();
                this.host = null;
                this.ClearClients();
                this.SetState(McpHostState.Failed, McpHostError.UnexpectedExit);
            }
        }));
    }

    private async Task<bool> SendClientCommandAsync(
        Process current, McpAuditReader reader, Guid clientId, string command, McpClientResult expected)
    {
        McpClientResult? reply = null;
        var response = reader.ExpectClientReply(clientId);
        if (await this.TryWriteControlAsync(current, command)
            && await Task.WhenAny(response, Task.Delay(ClientCommandTimeout)) == response)
        {
            reply = await response;
        }

        if (!ReferenceEquals(this.host, current) || !ReferenceEquals(this.clientOperation, current)
            || this.State != McpHostState.Running || this.Error != McpHostError.None)
        {
            return false;
        }

        if (reply != expected)
        {
            // An unconfirmed change leaves the client registry's state unknown.
            await this.StopCandidateAsync(current, McpHostState.Failed, McpHostError.ClientControlFailed);
            return false;
        }

        return true;
    }

    private async Task<bool> TryWriteControlAsync(Process current, string line)
    {
        await this.controlWrite.WaitAsync();
        try
        {
            if (!ReferenceEquals(this.host, current) || this.State != McpHostState.Running
                || this.Error != McpHostError.None || this.disposed)
            {
                return false;
            }

            await current.StandardInput.WriteLineAsync(line);
            await current.StandardInput.FlushAsync();
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            this.controlWrite.Release();
        }
    }

    private void BeginClientOperation(Process current)
    {
        this.clientOperation = current;
        this.Changed?.Invoke(this, EventArgs.Empty);
    }

    private void EndClientOperation(Process current)
    {
        if (ReferenceEquals(this.clientOperation, current))
        {
            this.clientOperation = null;
            this.Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ClearClients()
    {
        this.clientOperation = null;
        this.clients.Clear();
        this.SetPendingAttach(null);
        this.ClearApprovedAttach();
        this.activeAttach = null;
        this.enablingWriteMode = null;
        this.WriteRequestsAllowed = false;
        this.SetPendingWrite(null);
        this.SetActiveWriteGrant(null);
    }

    private void SetPendingAttach(McpAttachRequest? request)
    {
        if (!ReferenceEquals(this.PendingAttach, request))
        {
            this.PendingAttach = request;
            this.AttachConsentChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async void HandleAttachRequested(McpAuditReader reader, McpAttachRequest request)
    {
        if (!ReferenceEquals(this.auditReader, reader) || this.host is not { } current
            || this.State != McpHostState.Running || this.Error != McpHostError.None)
        {
            return;
        }

        if (!this.clients.Contains(request.ClientId))
        {
            await this.TryWriteControlAsync(current, McpAttachRequest.FormatDecision(request.RequestId, McpAttachOutcome.Cancelled));
        }
        else if (!this.IsValidRequestScope(request.ProcessId, request.ProcessCreationTime, request.WindowHandle))
        {
            await this.TryWriteControlAsync(current, McpAttachRequest.FormatDecision(request.RequestId, McpAttachOutcome.Unavailable));
        }
        else if (this.PendingAttach is not null || this.approvedAttach is not null || this.PendingWrite is not null)
        {
            await this.TryWriteControlAsync(current, McpAttachRequest.FormatDecision(request.RequestId, McpAttachOutcome.Busy));
        }
        else
        {
            this.SetPendingAttach(request);
        }
    }

    private void HandleAttachCancelled(McpAuditReader reader, Guid requestId)
    {
        if (!ReferenceEquals(this.auditReader, reader))
        {
            return;
        }

        if (this.PendingAttach?.RequestId == requestId)
        {
            this.SetPendingAttach(null);
        }

        if (this.approvedAttach?.Request.RequestId == requestId)
        {
            this.ClearApprovedAttach();
        }
    }

    private void SetAuditReader(McpAuditReader? reader)
    {
        if (this.auditReader is { } previous)
        {
            previous.Changed -= this.HandleAuditReaderChanged;
            previous.AttachRequested -= this.HandleAttachRequested;
            previous.AttachCancelled -= this.HandleAttachCancelled;
            previous.AttachLaunchRequested -= this.HandleAttachLaunchRequested;
            previous.AttachmentReady -= this.HandleAttachmentReady;
            previous.WriteRequested -= this.HandleWriteRequested;
            previous.WriteCancelled -= this.HandleWriteCancelled;
            previous.WriteGrantActivated -= this.HandleWriteGrantActivated;
            previous.WriteGrantCleared -= this.HandleWriteGrantCleared;
        }

        this.auditReader = reader;
        if (reader is not null)
        {
            reader.Changed += this.HandleAuditReaderChanged;
            reader.AttachRequested += this.HandleAttachRequested;
            reader.AttachCancelled += this.HandleAttachCancelled;
            reader.AttachLaunchRequested += this.HandleAttachLaunchRequested;
            reader.AttachmentReady += this.HandleAttachmentReady;
            reader.WriteRequested += this.HandleWriteRequested;
            reader.WriteCancelled += this.HandleWriteCancelled;
            reader.WriteGrantActivated += this.HandleWriteGrantActivated;
            reader.WriteGrantCleared += this.HandleWriteGrantCleared;
        }

        if (!this.disposed)
        {
            this.AuditChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void HandleAuditReaderChanged(object? sender, EventArgs e)
        => this.AuditChanged?.Invoke(this, EventArgs.Empty);

    private void SetState(McpHostState state, McpHostError error = McpHostError.None)
    {
        this.State = state;
        this.Error = error;
        this.Changed?.Invoke(this, EventArgs.Empty);
    }

    internal static string? GetNativeArchitecture()
    {
        try
        {
            if (IsWow64Process2(GetCurrentProcess(), out _, out var nativeMachine))
            {
                return nativeMachine switch
                {
                    0x014c => "x86",
                    0x8664 => "x64",
                    0xaa64 => "arm64",
                    _ => null,
                };
            }

            return null;
        }
        catch (EntryPointNotFoundException)
        {
            // ARM64 Windows supplies IsWow64Process2. Older desktop versions supported x86 and x64.
            return Environment.Is64BitOperatingSystem ? "x64" : "x86";
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
}
