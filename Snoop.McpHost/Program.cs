namespace Snoop;

using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

internal static class Program
{
    private const string BearerPrefix = "Bearer ";

    private static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == UiaDesktopProtocol.Option)
        {
            return await UiaDesktopCommand.RunAsync(args);
        }

        if (args.Length > 0 && args[0] == UiaWindowSnapshotCommand.Option)
        {
            return await UiaWindowSnapshotCommand.RunAsync(args);
        }

        var uiaFixture = args.Length == 5 && args[1] == "--uia-fixture";
        var uiaReadOnly = args.Length == 4 && args[1] == "--uia-readonly";
        var uiaWindow = args.Length == 6 && args[1] == "--uia-window";
        if ((args.Length != 1 && !uiaFixture && !uiaReadOnly && !uiaWindow)
            || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535
            || !Console.IsInputRedirected)
        {
            return ReportStartupFailure(McpHostControl.StartFailed);
        }

        // The .NET Framework launcher may write an encoding preamble to redirected stdin.
        using var control = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? startup;
        try
        {
            startup = await Task.Run(control.ReadLine).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception exception) when (exception is IOException or TimeoutException)
        {
            return ReportStartupFailure(McpHostControl.StartFailed);
        }

        if (startup != McpHostControl.Start)
        {
            return ReportStartupFailure(McpHostControl.StartFailed);
        }

        UiaTarget? uiaTarget = null;
        if (uiaFixture || uiaReadOnly || uiaWindow)
        {
            if (!OperatingSystem.IsWindows())
            {
                return ReportStartupFailure(McpHostControl.StartFailed);
            }

            try
            {
                if (uiaFixture)
                {
                    uiaTarget = UiaTarget.StartFixture(args[2], args[3], args[4]);
                }
                else
                {
                    if (!UiaTarget.TryParseWindowHandle(args[2], out var window))
                    {
                        return ReportStartupFailure(McpHostControl.StartFailed);
                    }

                    if (uiaWindow)
                    {
                        if (!int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var processId) || processId <= 0
                            || !long.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out var creationTime) || creationTime <= 0)
                        {
                            return ReportStartupFailure(McpHostControl.StartFailed);
                        }

                        uiaTarget = UiaTarget.SelectWindow(window, args[5], allowActions: true);
                        if (uiaTarget is not null && (uiaTarget.ProcessId != processId || uiaTarget.CreationTime != creationTime || uiaTarget.HasExited))
                        {
                            uiaTarget.Dispose();
                            return ReportStartupFailure(McpHostControl.StartFailed);
                        }
                    }
                    else
                    {
                        uiaTarget = UiaTarget.SelectWindow(window, args[3]);
                    }

                    if (uiaTarget is null)
                    {
                        return ReportStartupFailure(McpHostControl.StartFailed);
                    }
                }
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException
                                               or InvalidOperationException or SecurityException or Win32Exception)
            {
                return ReportStartupFailure(McpHostControl.StartFailed);
            }
        }

        using var ownedUiaTarget = uiaTarget;
        var clients = new McpClientRegistry();
        using var output = new McpControlWriter();
        var consent = new McpAttachConsent(clients, output);
        if (uiaTarget is not null)
        {
            consent.EnableUiaTarget(uiaTarget);
        }

        clients.ClientRevoked += consent.Revoke;
        clients.ControlClosed += consent.Stop;
        await using var audit = new McpAuditWriter();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 64 * 1024;
            options.Limits.MaxConcurrentConnections = 16;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        });
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (rejection, _) =>
            {
                audit.Record(McpAuditAction.Request, McpAuditOutcome.RateLimited,
                    clientId: McpClientRegistry.GetClientId(rejection.HttpContext.User));
                return ValueTask.CompletedTask;
            };
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                RateLimitPartition.GetTokenBucketLimiter("loopback", _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = 16,
                    TokensPerPeriod = 16,
                    ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                    AutoReplenishment = true,
                }));
        });
        var mcp = builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation
            {
                Name = "snoop-next",
                Version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.0",
            };
        }).WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless);
        if (OperatingSystem.IsWindows())
        {
            RegisterWindowsTools(mcp, consent, clients, audit, uiaTarget);
        }

        await using var app = builder.Build();
        using var shutdown = app.Lifetime.ApplicationStopping.Register(consent.Stop);
        output.Failed += app.Lifetime.StopApplication;
        var authority = McpHostControl.GetAuthority(port);
        app.Use((context, next) => AuthorizeRequestAsync(context, next, authority, clients, audit));
        app.UseRateLimiter();
        app.MapMcp(McpHostControl.Path);

        try
        {
            await app.StartAsync();
        }
        catch (IOException exception) when (exception.InnerException is AddressInUseException)
        {
            return ReportStartupFailure(McpHostControl.PortInUse);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or InvalidOperationException)
        {
            return ReportStartupFailure(McpHostControl.StartFailed);
        }

        Console.WriteLine(McpHostControl.Ready);
        output.Start();
        audit.Start();
        // The launcher owns the only writer. EOF also stops the Host when the launcher exits unexpectedly.
        var controlClosed = Task.Run(() => clients.ReadCommands(control, output, consent));
        var stopped = app.WaitForShutdownAsync();
        if (await Task.WhenAny(controlClosed, stopped) == controlClosed)
        {
            app.Lifetime.StopApplication();
        }

        await stopped;
        return 0;
    }

    private static int ReportStartupFailure(string status)
    {
        Console.WriteLine(status);
        return 1;
    }

    [SupportedOSPlatform("windows")]
    private static void RegisterWindowsTools(IMcpServerBuilder mcp, McpAttachConsent consent, McpClientRegistry clients,
        McpAuditWriter audit, UiaTarget? uiaTarget)
    {
        if (uiaTarget is { SelectedWindow: not null })
        {
            var selected = new McpUiaTools(consent, audit);
            var selectedDefinitions = uiaTarget.AllowsActions ? McpUiaTools.Definitions : McpUiaTools.ReadOnlyDefinitions;
            mcp.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = selectedDefinitions }))
                .WithCallToolHandler(selected.CallAsync);
            return;
        }

        var listProcesses = new ListProcessesTool(audit);
        var requestAttach = new RequestAttachTool(consent, clients, audit);
        var probeTools = new McpProbeReadTools(consent, audit);
        var setProperty = new SetPropertyTool(consent, audit);
        var invokeElement = new InvokeElementTool(consent, audit);
        var uia = uiaTarget is not null ? new McpUiaTools(consent, audit) : null;
        var definitions = new[]
        {
            ListProcessesTool.Definition,
            RequestAttachTool.Definition,
            McpProbeReadTools.VisualTree,
            McpProbeReadTools.InspectElement,
            McpProbeReadTools.GetProperties,
            SetPropertyTool.Definition,
            InvokeElementTool.Definition,
        };
        if (uia is not null)
        {
            definitions = definitions.Concat(McpUiaTools.Definitions).ToArray();
        }

        mcp.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = definitions }))
            .WithCallToolHandler((context, cancellationToken) => context.Params?.Name switch
            {
                RequestAttachTool.Name => requestAttach.CallAsync(context, cancellationToken),
                SetPropertyTool.Name => setProperty.CallAsync(context, cancellationToken),
                InvokeElementTool.Name => invokeElement.CallAsync(context, cancellationToken),
                McpProbeReadTools.VisualTreeName or McpProbeReadTools.InspectElementName or McpProbeReadTools.GetPropertiesName
                    => probeTools.CallAsync(context, cancellationToken),
                var name when uia is not null && McpUiaTools.IsToolName(name) => uia.CallAsync(context, cancellationToken),
                _ => listProcesses.CallAsync(context, cancellationToken),
            });
    }

    private static Task AuthorizeRequestAsync(
        HttpContext context, RequestDelegate next, string authority, McpClientRegistry clients, McpAuditWriter audit)
    {
        var isMcpPath = string.Equals(context.Request.Path.Value, McpHostControl.Path, StringComparison.Ordinal);
        if (!string.Equals(context.Request.Host.Value, authority, StringComparison.Ordinal)
            || context.Request.Headers.ContainsKey("Origin"))
        {
            if (isMcpPath)
            {
                audit.Record(McpAuditAction.Request, McpAuditOutcome.Denied);
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        var header = context.Request.Headers.Authorization;
        if (header.Count != 1
            || header[0] is not { } authorization
            || !authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)
            || clients.Authenticate(authorization[BearerPrefix.Length..]) is not { } principal)
        {
            if (isMcpPath)
            {
                audit.Record(McpAuditAction.Request, McpAuditOutcome.Denied);
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return Task.CompletedTask;
        }

        if (!isMcpPath)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        context.User = principal;
        return next(context);
    }
}
