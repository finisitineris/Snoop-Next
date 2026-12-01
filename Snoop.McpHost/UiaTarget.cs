namespace Snoop;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Snoop.Bridge.Contracts;

[SupportedOSPlatform("windows")]
internal sealed class UiaTarget : IDisposable
{
    private static readonly TimeSpan WindowCheckInterval = TimeSpan.FromMilliseconds(250);
    private readonly Process? fixtureProcess;
    private readonly WaitHandle? selectedProcess;
    private readonly RegisteredWaitHandle? selectedProcessExit;
    private readonly Timer? selectedWindowCheck;
    private readonly string workerPath;
    private readonly SafeWaitHandle job;
    private readonly CancellationTokenSource lifetime = new();
    private int discovering;
    private int disposed;

    private UiaTarget(string workerPath, SafeWaitHandle job, int processId, long creationTime, long? selectedWindow, bool allowActions)
    {
        this.workerPath = workerPath;
        this.job = job;
        this.ProcessId = processId;
        this.CreationTime = creationTime;
        this.SelectedWindow = selectedWindow;
        this.AllowsActions = allowActions;
        this.Lifetime = this.lifetime.Token;
    }

    private UiaTarget(Process process, string workerPath, SafeWaitHandle job)
        : this(workerPath, job, process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc(), selectedWindow: null, allowActions: true)
    {
        this.fixtureProcess = process;
        process.Exited += this.OnExited;
        process.EnableRaisingEvents = true;
    }

    private UiaTarget(SafeProcessHandle process, string workerPath, SafeWaitHandle job, int processId, long creationTime,
        long selectedWindow, bool allowActions)
        : this(workerPath, job, processId, creationTime, selectedWindow, allowActions)
    {
        this.selectedProcess = new ProcessWaitHandle(process);
        try
        {
            this.selectedProcessExit = ThreadPool.RegisterWaitForSingleObject(this.selectedProcess,
                (_, _) => this.CancelTargetLifetime(), null, Timeout.Infinite, executeOnlyOnce: true);
            if (allowActions)
            {
                this.selectedWindowCheck = new Timer(_ =>
                {
                    if (!this.Lifetime.IsCancellationRequested && this.SelectedWindowIsGone)
                    {
                        this.CancelTargetLifetime();
                    }
                }, null, WindowCheckInterval, WindowCheckInterval);
            }
        }
        catch
        {
            this.selectedProcessExit?.Unregister(null);
            this.selectedProcess.Dispose();
            this.lifetime.Dispose();
            throw;
        }
    }

    public int ProcessId { get; }

    public long CreationTime { get; }

    public long? SelectedWindow { get; }

    public bool AllowsActions { get; }

    public CancellationToken Lifetime { get; }

    internal bool HasExited => this.Lifetime.IsCancellationRequested || this.selectedProcess?.WaitOne(0) == true
        || this.SelectedWindowIsGone;

    private bool SelectedWindowIsGone => this.AllowsActions && this.SelectedWindow is { } window
        && !WindowsTargetDiscovery.IsSelectedWindowCurrent(new IntPtr(window), this.ProcessId);

    public static UiaTarget StartFixture(string fixturePath, string workerPath, string runDirectory)
    {
        if (!Path.IsPathFullyQualified(fixturePath) || !IsWorkerPath(workerPath)
            || !Path.IsPathFullyQualified(runDirectory)
            || !string.Equals(Path.GetFileName(fixturePath), "Snoop.Uia.Fixture.exe", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(fixturePath) || !Directory.Exists(runDirectory))
        {
            throw new ArgumentException("Expected absolute paths to the built prototype executables and run directory.");
        }

        var readyPath = Path.Combine(runDirectory, "ready.json");
        var statePath = Path.Combine(runDirectory, "state.json");
        if (File.Exists(readyPath) || File.Exists(statePath))
        {
            throw new ArgumentException("The prototype run directory already contains fixture output.");
        }

        var info = new ProcessStartInfo(fixturePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(fixturePath)!,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        info.ArgumentList.Add("--ready-file");
        info.ArgumentList.Add(readyPath);
        info.ArgumentList.Add("--state-file");
        info.ArgumentList.Add(statePath);
        var job = UiaProcessJob.Create();
        Process? process = null;
        try
        {
            process = StartOwnedProcess(info, job);
            using (var startup = process.StandardInput)
            {
                startup.WriteLine("START1");
            }

            return new UiaTarget(process, workerPath, job);
        }
        catch
        {
            job.Dispose();
            process?.Dispose();
            throw;
        }
    }

    public static bool TryParseWindowHandle(string value, out long windowHandle)
    {
        windowHandle = 0;
        if (!IntPtr.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var handle)
            || handle == IntPtr.Zero || value != handle.ToInt64().ToString(CultureInfo.InvariantCulture))
        {
            return false;
        }

        windowHandle = handle.ToInt64();
        return true;
    }

    public static UiaTarget? SelectWindow(long windowHandle, string workerPath, bool allowActions = false)
    {
        if (windowHandle == 0 || (IntPtr.Size == 4 && windowHandle is < int.MinValue or > int.MaxValue)
            || !IsWorkerPath(workerPath))
        {
            throw new ArgumentException("Expected a window handle and an absolute path to the UIA Worker executable.");
        }

        using var process = WindowsTargetDiscovery.OpenSelectedWindow(new IntPtr(windowHandle), out var processId, out var creationTime);
        if (process is null)
        {
            return null;
        }

        var job = UiaProcessJob.Create();
        try
        {
            // The selected process is observed through its pinned handle. Only our Workers join this job.
            return new UiaTarget(process, workerPath, job, processId, creationTime, windowHandle, allowActions);
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    public UiaWorkerProcess StartWorker()
    {
        var info = new ProcessStartInfo(this.workerPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(this.workerPath)!,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        info.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
        info.ArgumentList.Add(this.ProcessId.ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add(this.CreationTime.ToString(CultureInfo.InvariantCulture));
        if (this.SelectedWindow is { } selectedWindow)
        {
            info.ArgumentList.Add(selectedWindow.ToString(CultureInfo.InvariantCulture));
            if (this.AllowsActions)
            {
                info.ArgumentList.Add("--allow-actions");
            }
        }

        // The Worker waits for its first request, which is sent only after job assignment.
        return new UiaWorkerProcess(StartOwnedProcess(info, this.job));
    }

    public async Task<UiaWorkerReply> DiscoverAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref this.discovering, 1) != 0)
        {
            return new(Error: BridgeErrorCodes.RateLimited);
        }

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.Lifetime);
        try
        {
            if (this.HasExited)
            {
                return new(Error: BridgeErrorCodes.TargetExited);
            }

            if (caller.IsCancellationRequested)
            {
                return new(Error: BridgeErrorCodes.Cancelled);
            }

            using var worker = this.StartWorker();
            var result = await worker.ExchangeAsync(new("discover"), caller.Token);
            return this.HasExited ? new(Error: BridgeErrorCodes.TargetExited) : result;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception)
        {
            return new(Error: BridgeErrorCodes.InspectorError);
        }
        finally
        {
            Volatile.Write(ref this.discovering, 0);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            if (this.fixtureProcess is not null)
            {
                this.fixtureProcess.Exited -= this.OnExited;
            }

            this.selectedWindowCheck?.Dispose();
            this.selectedProcessExit?.Unregister(null);
            this.job.Dispose();
            try
            {
                this.lifetime.Cancel();
            }
            finally
            {
                this.fixtureProcess?.Dispose();
                this.selectedProcess?.Dispose();
                this.lifetime.Dispose();
            }
        }
    }

    public static bool IsWorkerPath(string path) => Path.IsPathFullyQualified(path)
        && string.Equals(Path.GetFileName(path), "Snoop.Uia.Worker.exe", StringComparison.OrdinalIgnoreCase)
        && File.Exists(path);

    internal static void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            // The child may have exited concurrently.
        }
        finally
        {
            process.Dispose();
        }
    }

    private static Process StartOwnedProcess(ProcessStartInfo info, SafeWaitHandle job)
    {
        var process = Process.Start(info) ?? throw new InvalidOperationException("The UIA child process did not start.");
        try
        {
            UiaProcessJob.AddProcess(job, process.SafeHandle);
            return process;
        }
        catch
        {
            StopProcess(process);
            throw;
        }
    }

    private void OnExited(object? sender, EventArgs args) => this.CancelTargetLifetime();

    private void CancelTargetLifetime()
    {
        if (Volatile.Read(ref this.disposed) == 0)
        {
            try
            {
                this.lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Host shutdown can race with the exit notification.
            }
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process)
        {
            this.SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: true);
            process.SetHandleAsInvalid();
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class UiaWorkerProcess : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private readonly Process process;
    private readonly StreamWriter input;
    private readonly StreamReader output;
    private int busy;
    private int disposed;

    public UiaWorkerProcess(Process process)
    {
        this.process = process;
        this.input = process.StandardInput;
        this.output = process.StandardOutput;
    }

    private bool IsClosed => Volatile.Read(ref this.disposed) != 0;

    internal bool RuntimeUnavailable { get; private set; }

    public async Task<UiaWorkerReply> ExchangeAsync(UiaWorkerRequest request, CancellationToken cancellationToken, bool mutation = false)
    {
        if (Interlocked.Exchange(ref this.busy, 1) != 0)
        {
            return new(Error: BridgeErrorCodes.RateLimited);
        }

        var sendStarted = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Deadline);
        try
        {
            if (this.IsClosed)
            {
                return new(Error: BridgeErrorCodes.TargetNotAttached);
            }

            timeout.Token.ThrowIfCancellationRequested();
            var line = JsonSerializer.Serialize(request);
            sendStarted = true;
            await this.input.WriteLineAsync(line.AsMemory(), timeout.Token).WaitAsync(timeout.Token);
            await this.input.FlushAsync(timeout.Token).WaitAsync(timeout.Token);
            var reply = await this.output.ReadLineAsync(timeout.Token).AsTask().WaitAsync(timeout.Token);
            if (reply is null && this.process.WaitForExit(200))
            {
                this.RuntimeUnavailable = UiaDesktopProtocol.IsRuntimeUnavailableExitCode(this.process.ExitCode);
            }

            if (reply is not { Length: > 0 and <= 1024 * 1024 }
                || JsonSerializer.Deserialize<UiaWorkerReply>(reply) is not { } result)
            {
                throw new IOException("The UIA worker returned an invalid reply.");
            }

            if (mutation && (result.Error is null
                ? request.PreparationToken is not { Length: > 0 }
                    || !string.Equals(result.AppliedPreparationToken, request.PreparationToken, StringComparison.Ordinal)
                : result.AppliedPreparationToken is not null))
            {
                throw new IOException("The UIA worker returned an invalid action receipt.");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            if (sendStarted)
            {
                this.Dispose();
            }

            return new(Error: mutation && sendStarted ? "ACTION_OUTCOME_UNKNOWN"
                : cancellationToken.IsCancellationRequested ? BridgeErrorCodes.Cancelled : BridgeErrorCodes.Timeout);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException)
        {
            this.Dispose();
            return new(Error: mutation && sendStarted ? "ACTION_OUTCOME_UNKNOWN" : BridgeErrorCodes.InspectorError);
        }
        finally
        {
            Volatile.Write(ref this.busy, 0);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            UiaTarget.StopProcess(this.process);
            try
            {
                // Close the accessed pipes explicitly. Do not flush a pending write to an exited worker.
                this.input.BaseStream.Dispose();
            }
            catch (IOException)
            {
                // A terminated worker may leave a broken pipe.
            }
            finally
            {
                this.output.Dispose();
            }
        }
    }
}
