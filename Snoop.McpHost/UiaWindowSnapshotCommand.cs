namespace Snoop;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;

internal static class UiaWindowSnapshotCommand
{
    public const string Option = "--uia-snapshot";

    private const int DefaultDepth = 2;
    private const int MaxNodes = 200;
    private const int MaxPageSize = 50;
    private const string WindowNotFound = "WINDOW_NOT_FOUND";
    private const string AccessDenied = "ACCESS_DENIED";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    public static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            return WriteResult(null, BridgeErrorCodes.NotSupported, 1);
        }

        var depth = DefaultDepth;
        var maxNodes = MaxNodes;
        if (args.Length is < 3 or > 5
            || !UiaTarget.TryParseWindowHandle(args[1], out var windowHandle)
            || !UiaTarget.IsWorkerPath(args[2])
            || (args.Length >= 4 && (!int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out depth)
                                    || depth is < 0 or > UiaWorkerLimits.ReadOnlyTreeDepth))
            || (args.Length == 5 && (!int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out maxNodes)
                                    || maxNodes is < 1 or > MaxNodes)))
        {
            return WriteResult(null, BridgeErrorCodes.InvalidValue, 2);
        }

        WindowSnapshot? data;
        string? error;
        try
        {
            (data, error) = await CaptureAsync(windowHandle, args[2], depth, maxNodes);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException)
        {
            return WriteResult(null, AccessDenied, 1);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or InvalidOperationException or Win32Exception)
        {
            return WriteResult(null, BridgeErrorCodes.InspectorError, 1);
        }

        return WriteResult(data, error, error is null ? 0 : 1);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<(WindowSnapshot? Data, string? Error)> CaptureAsync(long windowHandle, string workerPath, int depth, int maxNodes)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var target = UiaTarget.SelectWindow(windowHandle, workerPath);
        if (target is null)
        {
            return (null, WindowNotFound);
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, target.Lifetime);
        using var worker = target.StartWorker();
        var discovery = await worker.ExchangeAsync(new("discover"), lifetime.Token);
        if (GetError(discovery) is { } discoveryError)
        {
            return (null, discoveryError);
        }

        if (discovery.Windows is { Length: 0 })
        {
            return (null, WindowNotFound);
        }

        if (discovery.Windows is not { Length: 1 } windows || windows[0] is not { } window || window.WindowHandle != windowHandle)
        {
            return (null, BridgeErrorCodes.InspectorError);
        }

        var open = await worker.ExchangeAsync(new("open", WindowHandle: windowHandle), lifetime.Token);
        if (GetError(open) is { } openError)
        {
            return (null, openError);
        }

        if (open.Element?.ElementId is not { Length: > 0 } rootId)
        {
            return (null, BridgeErrorCodes.InspectorError);
        }

        var nodes = new List<object>(maxNodes);
        var elementDepths = new Dictionary<string, int>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        // A continuation is valid only for the original page size, even when the remaining budget is smaller.
        var pageSize = Math.Min(MaxPageSize, maxNodes);
        string? cursor = null;
        bool? foreignProcessSubtreeSkipped = false;
        do
        {
            var page = await worker.ExchangeAsync(new("tree", ElementId: rootId, Depth: depth, PageSize: pageSize, Cursor: cursor), lifetime.Token);
            if (GetError(page) is { } pageError)
            {
                return (null, pageError);
            }

            cursor = page.NextCursor;
            if (page.Nodes is not { Length: > 0 } rows || rows.Length > pageSize
                || (cursor is not null && (rows.Length != pageSize || cursor.Length == 0 || !cursors.Add(cursor))))
            {
                return (null, BridgeErrorCodes.InspectorError);
            }

            var count = Math.Min(rows.Length, maxNodes - nodes.Count);
            for (var index = 0; index < count; index++)
            {
                var node = rows[index];
                if (node is null || string.IsNullOrEmpty(node.ElementId) || node.Depth < 0 || node.Depth > depth
                    || (nodes.Count == 0 ? node.ElementId != rootId || node.Depth != 0 || node.ParentId is not null
                                        : node.ParentId is null || !elementDepths.TryGetValue(node.ParentId, out var parentDepth) || node.Depth != parentDepth + 1)
                    || !elementDepths.TryAdd(node.ElementId, node.Depth))
                {
                    return (null, BridgeErrorCodes.InspectorError);
                }

                nodes.Add(new
                {
                    node.ElementId,
                    node.ParentId,
                    node.Depth,
                    node.Name,
                    node.AutomationId,
                    node.ClassName,
                    node.ControlType,
                    node.FrameworkId,
                    node.IsEnabled,
                    node.IsOffscreen,
                    node.IsPassword,
                    node.Patterns,
                });
            }

            // A missing report from an older Worker stays unknown unless a page confirms a skip.
            foreignProcessSubtreeSkipped |= page.ForeignProcessSubtreeSkipped;
            if (cursor is null || nodes.Count == maxNodes)
            {
                var truncated = count < rows.Length || cursor is not null;
                return (new WindowSnapshot(windowHandle.ToString(CultureInfo.InvariantCulture), target.ProcessId,
                    target.CreationTime.ToString(CultureInfo.InvariantCulture), window.Title, window.ClassName, depth, nodes, truncated,
                    foreignProcessSubtreeSkipped), null);
            }
        }
        while (true);

        string? GetError(UiaWorkerReply reply)
        {
            if (target.Lifetime.IsCancellationRequested)
            {
                return BridgeErrorCodes.TargetExited;
            }

            if (deadline.IsCancellationRequested)
            {
                return BridgeErrorCodes.Timeout;
            }

            return reply.Error switch
            {
                null or WindowNotFound or AccessDenied or BridgeErrorCodes.TargetExited or BridgeErrorCodes.Timeout or BridgeErrorCodes.StaleHandle => reply.Error,
                "RESOURCE_LIMIT" => BridgeErrorCodes.RateLimited,
                _ => BridgeErrorCodes.InspectorError,
            };
        }
    }

    private static int WriteResult(WindowSnapshot? data, string? code, int exitCode)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schemaVersion = "1.0",
            ok = code is null,
            data,
            error = code is null ? null : new { code, message = DescribeError(code) },
        }, JsonSerializerOptions.Web));
        return exitCode;
    }

    private static string DescribeError(string code) => code switch
    {
        BridgeErrorCodes.InvalidValue => $"Expected a decimal window handle, an absolute UIA Worker path, a depth from 0 to {UiaWorkerLimits.ReadOnlyTreeDepth}, and a node limit from 1 to 200.",
        BridgeErrorCodes.NotSupported => "UI Automation snapshots require Windows.",
        WindowNotFound => "The selected window is unavailable on the current desktop.",
        AccessDenied => "Access to the selected window was denied.",
        BridgeErrorCodes.TargetExited => "The selected process exited during the snapshot.",
        BridgeErrorCodes.Timeout => "The snapshot exceeded its time limit.",
        BridgeErrorCodes.StaleHandle => "The selected window tree changed during the snapshot.",
        BridgeErrorCodes.RateLimited => "The selected window tree exceeded the Worker resource limit.",
        _ => "The UI Automation Worker could not produce a valid snapshot.",
    };

    private sealed record WindowSnapshot(string WindowHandle, int ProcessId, string ProcessCreationTime,
        string Title, string ClassName, int Depth, IReadOnlyList<object> Nodes, bool Truncated, bool? ForeignProcessSubtreeSkipped);
}
