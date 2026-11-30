namespace Snoop;

using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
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
        if (args.Length != 1
            || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535
            || !Console.IsInputRedirected)
        {
            return ReportStartupFailure(McpHostControl.StartFailed);
        }

        // The .NET Framework launcher may write an encoding preamble to redirected stdin.
        using var control = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? credential;
        try
        {
            credential = await Task.Run(control.ReadLine).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception exception) when (exception is IOException or TimeoutException)
        {
            return ReportStartupFailure(McpHostControl.StartFailed);
        }

        if (!TryDecodeCredential(credential, out var key))
        {
            return ReportStartupFailure(McpHostControl.StartFailed);
        }

        // The launcher owns the only writer. EOF also stops the host when the launcher exits unexpectedly.
        var controlClosed = Task.Run(() => WaitForControlPipeToClose(control));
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
            options.OnRejected = (_, _) =>
            {
                audit.Record(McpAuditAction.Request, McpAuditOutcome.RateLimited);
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
            var listProcesses = new ListProcessesTool(audit);
            mcp.WithListToolsHandler(ListProcessesTool.ListAsync)
                .WithCallToolHandler(listProcesses.CallAsync);
        }

        await using var app = builder.Build();
        var authority = McpHostControl.GetAuthority(port);
        app.Use((context, next) => AuthorizeRequestAsync(context, next, authority, key, audit));
        app.UseRateLimiter();
        app.MapMcp(McpHostControl.Path);

        if (controlClosed.IsCompleted)
        {
            return ReportStartupFailure(McpHostControl.StartFailed);
        }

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

        if (!controlClosed.IsCompleted)
        {
            Console.WriteLine(McpHostControl.Ready);
            audit.Start();
        }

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

    private static void WaitForControlPipeToClose(TextReader control)
    {
        try
        {
            while (control.Read() != -1)
            {
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // A broken control pipe is equivalent to the launcher closing it.
        }
    }

    private static Task AuthorizeRequestAsync(
        HttpContext context, RequestDelegate next, string authority, byte[] key, McpAuditWriter audit)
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
            || !TryDecodeCredential(authorization[BearerPrefix.Length..], out var supplied)
            || !CryptographicOperations.FixedTimeEquals(supplied, key))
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

        return next(context);
    }

    private static bool TryDecodeCredential(string? credential, out byte[] key)
    {
        key = new byte[32];
        return credential is { Length: 64 }
               && Convert.FromHexString(credential, key, out _, out _) == OperationStatus.Done;
    }
}
