namespace Snoop;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
}

internal sealed class McpHostController : IDisposable
{
    public const int DefaultPort = McpHostControl.DefaultPort;
    private const int DotnetRuntimeNotFound = unchecked((int)0x80008083);
    private const int DotnetFrameworkNotFound = unchecked((int)0x80008096);

    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private Process? host;
    private McpAuditReader? auditReader;
    private string? credential;
    private bool disposed;

    public event EventHandler? Changed;

    public event EventHandler? AuditChanged;

    public McpHostState State { get; private set; }

    public McpHostError Error { get; private set; }

    public int Port { get; private set; } = DefaultPort;

    public string Endpoint => GetEndpoint(this.Port);

    public IReadOnlyList<McpAuditEntry> AuditEntries => this.auditReader?.Snapshot() ?? Array.Empty<McpAuditEntry>();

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

        using var random = RandomNumberGenerator.Create();
        var key = new byte[32];
        random.GetBytes(key);
        var token = BitConverter.ToString(key).Replace("-", string.Empty).ToLowerInvariant();
        var candidate = new Process
        {
            StartInfo = new ProcessStartInfo(executable, port.ToString(CultureInfo.InvariantCulture))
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
                candidate.StandardInput.WriteLine(token);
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
                        this.credential = token;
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

    public string? GetConfiguration()
    {
        this.dispatcher.VerifyAccess();
        return this.State == McpHostState.Running && this.credential is { } token
            ? string.Join(
                Environment.NewLine,
                "{",
                "  \"transport\": \"streamable-http\",",
                $"  \"url\": \"{this.Endpoint}\",",
                $"  \"headers\": {{ \"Authorization\": \"Bearer {token}\" }}",
                "}")
            : null;
    }

    public void Dispose()
    {
        this.dispatcher.VerifyAccess();
        this.disposed = true;
        this.SetAuditReader(null);
        this.credential = null;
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
        this.credential = null;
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
        catch (IOException)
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
                this.credential = null;
                this.SetState(McpHostState.Failed, McpHostError.UnexpectedExit);
            }
        }));
    }

    private void SetAuditReader(McpAuditReader? reader)
    {
        if (this.auditReader is { } previous)
        {
            previous.Changed -= this.HandleAuditReaderChanged;
        }

        this.auditReader = reader;
        if (reader is not null)
        {
            reader.Changed += this.HandleAuditReaderChanged;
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

    private static string? GetNativeArchitecture()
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
