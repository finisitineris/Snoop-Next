namespace Snoop;

using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;

internal static class UiaDesktopCommand
{
    private const int PageSize = 50;
    private static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan OutputDeadline = TimeSpan.FromSeconds(2);

    public static async Task<int> RunAsync(string[] args)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected)
        {
            return 1;
        }

        using var output = Console.OpenStandardOutput();
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return await FailAsync(output, BridgeErrorCodes.NotSupported);
            }

            if (args.Length != 5 || !UiaTarget.TryParseWindowHandle(args[1], out var window)
                || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var processId) || processId <= 0
                || !long.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var creationTime) || creationTime <= 0)
            {
                return await FailAsync(output, BridgeErrorCodes.InvalidValue);
            }

            var workerPath = args[4];
            if (!UiaTarget.IsWorkerPath(workerPath))
            {
                return await FailAsync(output, UiaDesktopProtocol.WorkerMissing);
            }

            return await RunSessionAsync(output, workerPath, window, processId, creationTime);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            // The launcher closed or stopped reading the private pipe.
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> RunSessionAsync(Stream output, string workerPath, long window, int processId, long creationTime)
    {
        using var target = TrySelectTarget(window, workerPath);
        if (target is null)
        {
            return await FailAsync(output, UiaDesktopProtocol.WindowNotFound);
        }

        if (target.ProcessId != processId || target.CreationTime != creationTime)
        {
            return await FailAsync(output, BridgeErrorCodes.TargetNotAttached);
        }

        using var shutdown = new CancellationTokenSource();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, target.Lifetime);
        var requests = Channel.CreateBounded<UiaDesktopRequest>(1);
        var inputCancellation = shutdown.Token;
        // Read ahead to observe EOF even when a provider call is in progress.
        _ = Task.Run(() => ReadRequestsAsync(requests.Writer, shutdown, inputCancellation));
        var windowLost = WatchWindowAsync(target, lifetime);
        var worker = default(UiaWorkerProcess);
        try
        {
            var opening = await OpenAsync();
            if (lifetime.IsCancellationRequested)
            {
                return await FinishAsync();
            }

            await WriteAsync(output, opening);
            if (opening.Terminal)
            {
                return 1;
            }

            while (await requests.Reader.WaitToReadAsync(lifetime.Token))
            {
                if (!requests.Reader.TryRead(out var request))
                {
                    continue;
                }

                var reply = await HandleAsync(request);
                if (lifetime.IsCancellationRequested && (shutdown.IsCancellationRequested || !UiaDesktopProtocol.IsAction(request.Operation)))
                {
                    break;
                }

                await WriteAsync(output, reply);
                if (reply.Terminal)
                {
                    return 1;
                }
            }

            return await FinishAsync();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return await FinishAsync();
        }
        finally
        {
            shutdown.Cancel();
            worker?.Dispose();
            await windowLost;
        }

        async Task<UiaDesktopReply> OpenAsync()
        {
            worker?.Dispose();
            var unavailable = CheckTarget(target);
            if (unavailable is not null)
            {
                return unavailable;
            }

            try
            {
                worker = target.StartWorker();
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or InvalidOperationException
                                              or UnauthorizedAccessException or Win32Exception)
            {
                return Failure(UiaDesktopProtocol.WorkerUnavailable, terminal: true);
            }

            var reply = await worker.ExchangeAsync(new UiaWorkerRequest("open", WindowHandle: window), lifetime.Token);
            unavailable = CheckTarget(target);
            if (unavailable is not null)
            {
                return unavailable;
            }

            if (worker.RuntimeUnavailable)
            {
                return Failure(UiaDesktopProtocol.RuntimeUnavailable, terminal: true);
            }

            return reply.Element is { ElementId.Length: > 0 } root && reply.Error is null
                ? new UiaDesktopReply { Element = ToDesktopElement(root) }
                : Failure(reply.Error ?? BridgeErrorCodes.InspectorError, terminal: true);
        }

        async Task<UiaDesktopReply> HandleAsync(UiaDesktopRequest request)
        {
            var isAction = UiaDesktopProtocol.IsAction(request.Operation);
            var unavailable = CheckTarget(target);
            if (unavailable is not null)
            {
                unavailable.ActionApplied = isAction ? false : null;
                return unavailable;
            }

            if (request.Operation == "refresh" && request.ElementId is null && request.Cursor is null && request.Value is null
                && request.ExpectedActionState is null)
            {
                return await OpenAsync();
            }

            var expectedState = request.ExpectedActionState;
            if (request.ElementId is not { Length: > 0 and <= 64 } elementId
                || request.Cursor is { Length: 0 or > 64 }
                || (isAction ? !UiaDesktopProtocol.IsValidActionState(expectedState) : expectedState is not null)
                || (request.Operation == "set_value"
                    ? request.Value is null or { Length: > UiaDesktopProtocol.MaximumActionValueLength } || request.Value.Contains('\0', StringComparison.Ordinal)
                    : request.Value is not null))
            {
                return Failure(BridgeErrorCodes.InvalidValue, actionApplied: isAction ? false : null);
            }

            if (isAction)
            {
                return request.Cursor is null
                    ? await ApplyAsync(worker!, request.Operation!, elementId, request.Value, expectedState!)
                    : Failure(BridgeErrorCodes.InvalidValue, actionApplied: false);
            }

            var command = request.Operation switch
            {
                "tree" => new UiaWorkerRequest("tree", ElementId: elementId, Depth: 1, PageSize: PageSize, Cursor: request.Cursor),
                "inspect" when request.Cursor is null => new UiaWorkerRequest("inspect", ElementId: elementId, IncludeSupportedPatterns: true),
                _ => null,
            };
            if (command is null)
            {
                return Failure(BridgeErrorCodes.InvalidValue);
            }

            var reply = await worker!.ExchangeAsync(command, lifetime.Token);
            return CheckTarget(target) ?? FromWorker(reply);
        }

        async Task<UiaDesktopReply> ApplyAsync(UiaWorkerProcess currentWorker, string operation, string elementId, string? value, string expectedState)
        {
            var prepared = await currentWorker.ExchangeAsync(
                new UiaWorkerRequest("prepare", ElementId: elementId, Value: value, Action: operation, ExpectedActionState: expectedState), lifetime.Token);
            if (CheckTarget(target) is { } unavailable)
            {
                unavailable.ActionApplied = false;
                return unavailable;
            }

            if (prepared.Error is { } error)
            {
                return FromWorkerError(error, actionApplied: false);
            }

            if (prepared.PreparationToken is not { Length: > 0 } token)
            {
                return Failure(BridgeErrorCodes.InspectorError, terminal: true, actionApplied: false);
            }

            var applied = await currentWorker.ExchangeAsync(
                new UiaWorkerRequest(operation, ElementId: elementId, Value: value, PreparationToken: token), lifetime.Token, mutation: true);
            return applied.Error switch
            {
                null => new UiaDesktopReply { ActionApplied = true },
                UiaDesktopProtocol.ActionOutcomeUnknown => Failure(UiaDesktopProtocol.ActionOutcomeUnknown, terminal: true),
                "OUTCOME_UNKNOWN" => Failure(UiaDesktopProtocol.ActionOutcomeUnknown),
                _ => FromWorkerError(applied.Error, actionApplied: false),
            };
        }

        async Task<int> FinishAsync()
        {
            if (!shutdown.IsCancellationRequested && CheckTarget(target) is { } failure)
            {
                await WriteAsync(output, failure);
            }

            return 0;
        }
    }

    [SupportedOSPlatform("windows")]
    private static UiaTarget? TrySelectTarget(long window, string workerPath)
    {
        try
        {
            return UiaTarget.SelectWindow(window, workerPath, allowActions: true);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or InvalidOperationException
                                          or SecurityException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    private static async Task ReadRequestsAsync(ChannelWriter<UiaDesktopRequest> requests,
        CancellationTokenSource shutdown, CancellationToken cancellationToken)
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        try
        {
            while (await input.ReadLineAsync(cancellationToken) is { } line)
            {
                var request = new UiaDesktopRequest();
                if (line.Length <= 4096)
                {
                    try
                    {
                        request = JsonSerializer.Deserialize<UiaDesktopRequest>(line) ?? request;
                    }
                    catch (JsonException)
                    {
                        // A malformed frame becomes an invalid request.
                    }
                }

                if (!requests.TryWrite(request))
                {
                    break;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            // Closing the private pipe cancels the outstanding Worker exchange.
        }
        finally
        {
            requests.TryComplete();
            try
            {
                shutdown.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A terminal reply can end the session while stdin is still open.
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task WatchWindowAsync(UiaTarget target, CancellationTokenSource lifetime)
    {
        try
        {
            while (CheckTarget(target) is null)
            {
                await Task.Delay(WatchInterval, lifetime.Token);
            }

            lifetime.Cancel();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
    }

    [SupportedOSPlatform("windows")]
    private static UiaDesktopReply? CheckTarget(UiaTarget target)
    {
        if (target.HasExited)
        {
            return Failure(BridgeErrorCodes.TargetExited, terminal: true);
        }

        if (!WindowsTargetDiscovery.IsSelectedWindowCurrent(new IntPtr(target.SelectedWindow!.Value), target.ProcessId))
        {
            return Failure(target.HasExited ? BridgeErrorCodes.TargetExited : UiaDesktopProtocol.WindowNotFound, terminal: true);
        }

        return null;
    }

    private static UiaDesktopReply FromWorker(UiaWorkerReply reply)
    {
        if (reply.Error is { } error)
        {
            return FromWorkerError(error);
        }

        return new UiaDesktopReply
        {
            Element = reply.Element is null ? null : ToDesktopElement(reply.Element),
            Nodes = reply.Nodes?.Where(node => node.Depth == 1).Select(ToDesktopElement).ToArray() ?? Array.Empty<UiaDesktopElement>(),
            NextCursor = reply.NextCursor,
            ForeignProcessSubtreeSkipped = reply.ForeignProcessSubtreeSkipped,
        };
    }

    private static UiaDesktopReply FromWorkerError(string error, bool? actionApplied = null)
        => Failure(error, terminal: error is BridgeErrorCodes.InspectorError or BridgeErrorCodes.TargetExited
            or BridgeErrorCodes.Timeout or BridgeErrorCodes.TargetNotAttached or UiaDesktopProtocol.WindowNotFound, actionApplied: actionApplied);

    private static UiaDesktopElement ToDesktopElement(UiaWorkerElement element) => new()
    {
        ElementId = element.ElementId,
        ParentId = element.ParentId,
        Depth = element.Depth,
        Name = element.Name,
        AutomationId = element.AutomationId,
        ClassName = element.ClassName,
        ControlType = element.ControlType,
        FrameworkId = element.FrameworkId,
        IsEnabled = element.IsEnabled,
        IsOffscreen = element.IsOffscreen,
        IsPassword = element.IsPassword,
        Patterns = element.Patterns,
        Value = element.IsPassword ? null : element.Value,
        IsReadOnly = element.IsPassword ? null : element.IsReadOnly,
        ToggleState = element.ToggleState,
        ValueTruncated = !element.IsPassword && element.ValueTruncated,
        InvokeActionState = element.InvokeActionState,
        SetValueActionState = element.SetValueActionState,
        ToggleActionState = element.ToggleActionState,
    };

    private static UiaDesktopReply Failure(string code, bool terminal = false, bool? actionApplied = null)
        => new() { Error = code, Terminal = terminal, ActionApplied = actionApplied };

    private static async Task<int> FailAsync(Stream output, string code)
    {
        await WriteAsync(output, Failure(code, terminal: true));
        return 1;
    }

    private static async Task WriteAsync(Stream output, UiaDesktopReply reply)
    {
        using var deadline = new CancellationTokenSource(OutputDeadline);
        var frame = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply) + '\n');
        await output.WriteAsync(frame.AsMemory(), deadline.Token).AsTask().WaitAsync(deadline.Token);
    }
}
