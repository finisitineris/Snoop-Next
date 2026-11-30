namespace Snoop.Infrastructure;

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Snoop.Bridge.Contracts;
using Snoop.Bridge.Probe;
using Snoop.Bridge.Transport;
using Snoop.Data;
using Snoop.Infrastructure.Helpers;
using Snoop.Windows;

internal sealed class McpTargetProbe
{
    private readonly VisualTreeProbe probe;
    private readonly Window target;
    private readonly SnoopMainBaseWindow inspector;
    private readonly object gate = new();
    private CancellationTokenSource? lifetime;
    private int servedTree;

    private McpTargetProbe(Window target, SnoopMainBaseWindow inspector, VisualTreeProbe probe, CancellationTokenSource lifetime)
    {
        this.target = target;
        this.inspector = inspector;
        this.probe = probe;
        this.lifetime = lifetime;

        target.Closed += this.RequestStop;
        inspector.Closed += this.RequestStop;
        target.Dispatcher.ShutdownStarted += this.RequestStop;
    }

    public static bool TrySchedule(TransientSettingsData settings, Func<Window, SnoopMainBaseWindow> createInspector)
    {
        if (settings.McpAttachmentId == Guid.Empty || settings.McpHostProcessId <= 0 || settings.McpHostCreationTime <= 0
            || settings.StartTarget != SnoopStartTarget.SnoopUI || settings.TargetWindowHandle == 0)
        {
            return false;
        }

        var handle = new IntPtr(settings.TargetWindowHandle);
        var source = HwndSource.FromHwnd(handle);
        if (source is null || source.Dispatcher.HasShutdownStarted)
        {
            return false;
        }

        var host = new BridgeProcessIdentity(settings.McpHostProcessId, settings.McpHostCreationTime);
        _ = RunAsync(settings.McpAttachmentId, handle, source, host, createInspector);
        return true;
    }

    private static async Task RunAsync(
        Guid attachmentId, IntPtr handle, HwndSource source, BridgeProcessIdentity host, Func<Window, SnoopMainBaseWindow> createInspector)
    {
        var dispatcher = source.Dispatcher;
        using var lifetime = new CancellationTokenSource();
        try
        {
            using var connection = await BridgeBootstrapConnection.ConnectAsync(attachmentId, host, lifetime.Token).ConfigureAwait(false);
            using var server = new BridgePipeServer(BridgeBootstrapConnection.GetProbePipeName(attachmentId), connection.SessionKey);
            var lease = MonitorLeaseAsync(connection, lifetime);
            McpTargetProbe? attachment = null;
            try
            {
                attachment = await dispatcher.InvokeAsync(
                    () => CreateOnDispatcher(attachmentId, handle, source, createInspector, lifetime),
                    DispatcherPriority.Normal, lifetime.Token).Task.ConfigureAwait(false);
                if (attachment is not null)
                {
                    await server.ServeAsync(attachment.ReadAsync, host, lifetime.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                lifetime.Cancel();
                try
                {
                    await lease.ConfigureAwait(false);
                }
                finally
                {
                    if (attachment is not null)
                    {
                        await attachment.CleanUpAsync().ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested || dispatcher.HasShutdownStarted)
        {
            // The launcher or either WPF window ended this attachment.
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
                                           or UnauthorizedAccessException or TypeLoadException or System.ComponentModel.Win32Exception)
        {
            LogHelper.WriteWarning($"The MCP Probe attachment ended with {exception.GetType().Name}.");
        }
    }

    private static McpTargetProbe? CreateOnDispatcher(
        Guid attachmentId, IntPtr handle, HwndSource source, Func<Window, SnoopMainBaseWindow> createInspector,
        CancellationTokenSource lifetime)
    {
        if (lifetime.IsCancellationRequested || !ReferenceEquals(HwndSource.FromHwnd(handle), source)
            || WindowHelper.GetVisibleWindow(handle, source.Dispatcher) is not { } target)
        {
            return null;
        }

        var probe = new VisualTreeProbe(attachmentId, target);
        try
        {
            var inspector = createInspector(target);
            if (!lifetime.IsCancellationRequested && inspector.IsVisible
                && ReferenceEquals(WindowHelper.GetVisibleWindow(handle, source.Dispatcher), target))
            {
                return new McpTargetProbe(target, inspector, probe, lifetime);
            }

            if (inspector.IsVisible)
            {
                inspector.Close();
            }
        }
        catch
        {
            probe.Dispose();
            throw;
        }

        probe.Dispose();
        return null;
    }

    private static async Task MonitorLeaseAsync(BridgeBootstrapConnection connection, CancellationTokenSource lifetime)
    {
        try
        {
            await connection.WaitForCloseAsync(lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
        }
    }

    private async Task<byte[]> ReadAsync(byte[] frame, CancellationToken cancellationToken)
    {
        if (ElementActionRequestCodec.IsActionOperation(frame))
        {
            var action = await this.probe.InvokeElementAsync(frame, cancellationToken).ConfigureAwait(false);
            return ElementActionResponseCodec.Encode(action);
        }

        if (ButtonContentRequestCodec.IsContentOperation(frame))
        {
            var change = this.inspector is SnoopUI workbench
                ? await this.probe.ChangeButtonContentAsync(frame, workbench.CanApplyMcpButtonContent,
                    workbench.TryApplyMcpButtonContent, cancellationToken).ConfigureAwait(false)
                : ButtonContentResult.Failure(null, Guid.Empty, BridgeErrorCodes.NotSupported);
            return ButtonContentResponseCodec.Encode(change);
        }

        if (ElementInspectRequestCodec.IsInspectOperation(frame))
        {
            var inspection = await this.probe.InspectAsync(frame, cancellationToken).ConfigureAwait(false);
            return ElementInspectResponseCodec.Encode(inspection);
        }

        if (PropertiesReadRequestCodec.IsPropertiesOperation(frame))
        {
            var properties = await this.probe.ReadPropertiesAsync(frame, cancellationToken).ConfigureAwait(false);
            return PropertiesReadResponseCodec.Encode(properties);
        }

        var result = await this.probe.ReadAsync(frame, cancellationToken).ConfigureAwait(false);
        var response = VisualTreeResponseCodec.Encode(result);
        if (result.IsSuccess && !cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref this.servedTree, 1);
        }

        return response;
    }

    private void RequestStop(object? sender, EventArgs args)
    {
        lock (this.gate)
        {
            this.lifetime?.Cancel();
        }
    }

    private async Task CleanUpAsync()
    {
        lock (this.gate)
        {
            this.lifetime = null;
        }

        this.probe.Dispose();
        if (!this.target.Dispatcher.HasShutdownStarted)
        {
            await this.target.Dispatcher.InvokeAsync(() =>
            {
                this.target.Closed -= this.RequestStop;
                this.inspector.Closed -= this.RequestStop;
                this.target.Dispatcher.ShutdownStarted -= this.RequestStop;
                if (Volatile.Read(ref this.servedTree) == 0 && this.inspector.IsVisible)
                {
                    this.inspector.Close();
                }
            }).Task.ConfigureAwait(false);
        }
    }
}
