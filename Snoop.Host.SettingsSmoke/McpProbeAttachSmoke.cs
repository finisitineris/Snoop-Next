namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using Snoop;
using Snoop.Data;
using Snoop.Infrastructure;
using Snoop.Next.Localization;

internal static partial class McpDashboardSmoke
{
    internal const string ProbeAttachArgument = "--mcp-probe-attach-smoke";
    internal const string ScrollActionArgument = "--mcp-scroll-action-smoke";
    internal const string InspectionProbeAttachArgument = "--mcp-inspect-only-probe-smoke";
    internal const string LegacyProbeAttachArgument = "--mcp-legacy-probe-smoke";
    private const int ErrorFileNotFound = 2;
    private const int ErrorSemTimeout = 121;

    internal static int RunProbeAttach(string fixtureFramework, string mode)
    {
        if (fixtureFramework is not ("net462" or "net10.0-windows"))
        {
            Console.Error.WriteLine("Choose the repo-owned net462 or net10.0-windows WPF fixture.");
            return 1;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var localization = LocalizationManager.Default;
        var originalLanguage = localization.LanguageTag;
        var originalLanguagePreference = Settings.Default.LanguageTag;
        var chooser = new AppChooser();
        var reservation = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        try
        {
            VerifyProbeStartupRequiresBootstrap();
            Settings.Default.LanguageTag = "en-US";
            localization.SetLanguage("en-US");
            Settings.Default.GlobalHotKey = null;
            chooser.Show();
            var dashboard = OpenDashboard(chooser, Find<Button>(chooser, "McpDashboardButton"));
            var status = Find<TextBlock>(dashboard, "McpHostStatus");
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            Find<TextBox>(dashboard, "McpHostPort").Text = port.ToString(CultureInfo.InvariantCulture);
            Click(Find<Button>(dashboard, "McpHostStartButton"));
            WaitFor(() => status.Text == localization["Mcp.StateRunning"], "the portable MCP Host");

            var expectedCapabilities = mode switch
            {
                LegacyProbeAttachArgument => new[] { "visual_tree" },
                InspectionProbeAttachArgument => new[] { "visual_tree", "inspect_element" },
                _ => new[] { "visual_tree", "inspect_element", "get_properties" },
            };
            var endpoint = $"http://127.0.0.1:{port}/mcp";
            if (mode == ScrollActionArgument)
            {
                VerifyCrossToolWriteScope(chooser, dashboard, endpoint, fixtureFramework, expectedCapabilities);
            }
            else
            {
                VerifyPackagedProbeAttach(chooser, dashboard, endpoint, fixtureFramework, expectedCapabilities);
                if (mode == ProbeAttachArgument)
                {
                    VerifyPendingButtonWriteOnHostStop(chooser, dashboard, endpoint, fixtureFramework, expectedCapabilities);
                }
            }

            chooser.Close();
            WaitFor(() => !IsListening(port), "the launcher to stop its packaged MCP Host");
            Console.WriteLine(mode switch
            {
                ProbeAttachArgument => $"PASS: approved MCP attach opens the packaged inspector for the exact {fixtureFramework} WPF target, reads its Probe tree and properties, applies and undoes approved writes, retires revoked attachments, and cancels pending writes on target exit or Host stop",
                ScrollActionArgument => $"PASS: on {fixtureFramework}, invoke_element needs its own approval for the same button and attachment with a property grant, scrolls once and never redispatches a replay",
                InspectionProbeAttachArgument => $"PASS: approved MCP attach supports an element-inspection Probe for the {fixtureFramework} WPF target and returns NOT_SUPPORTED for property reads",
                _ => $"PASS: approved MCP attach supports a legacy tree-only Probe for the {fixtureFramework} WPF target and returns NOT_SUPPORTED for element inspection and property reads",
            });
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"FAIL: packaged MCP attach and Probe: {exception.Message}");
            return 1;
        }
        finally
        {
            reservation.Stop();
            if (chooser.IsVisible)
            {
                chooser.Close();
            }

            Settings.Default.LanguageTag = originalLanguagePreference;
            localization.SetLanguage(originalLanguage);
            app.Shutdown();
        }
    }

    private static void VerifyProbeStartupRequiresBootstrap()
    {
        var settings = new TransientSettingsData().WriteToFile();
        try
        {
            Require(SnoopManager.StartMcpSnoop(settings) == 2, "the MCP startup entry point requires a Host bootstrap");
        }
        finally
        {
            File.Delete(settings);
        }
    }

    private static void VerifyPackagedProbeAttach(
        AppChooser chooser, Window dashboard, string endpoint, string fixtureFramework, string[] expectedCapabilities)
    {
        var inspectAvailable = expectedCapabilities.Contains("inspect_element");
        var propertiesAvailable = expectedCapabilities.Contains("get_properties");
        var client = new AuditRequest(chooser, endpoint);
        var audit = Find<ItemsControl>(dashboard, "McpAuditList");
        var clients = Find<ListBox>(dashboard, "McpClientList");
        var revoke = Find<Button>(dashboard, "McpClientRevokeButton");
        var selectedTitle = $"Probe fixture before {Guid.NewGuid():N}";
        var targetTitle = $"Probe fixture target {Guid.NewGuid():N}";
        using var selected = StartPackagedProbeFixture(fixtureFramework, selectedTitle);
        try
        {
            using var target = StartPackagedProbeFixture(fixtureFramework, targetTitle);
            Process? recoveryTarget = null;
            try
            {
                WaitFor(() => HasWindow(selected) && HasWindow(target), "the two test-owned WPF windows");
                var targetId = target.Id;
                var targetStart = target.StartTime.ToUniversalTime();
                chooser.TargetSearch = "Probe fixture";
                chooser.Refresh();
                WaitFor(() => chooser.WindowInfos.Cast<WindowInfo>().Any(window => window.OwningProcessId == selected.Id)
                              && chooser.WindowInfos.Cast<WindowInfo>().Any(window => window.OwningProcessId == targetId),
                    "both owned processes in the launcher picker");
                var original = chooser.WindowInfos.Cast<WindowInfo>().Single(window => window.OwningProcessId == selected.Id);
                chooser.WindowInfos.MoveCurrentTo(original);

                var denied = BeginConsent(client, target, out var denyCallerId);
                var denyPrompt = WaitForConsentWindow(chooser, denied);
                var deniedId = VerifyConsentWindow(denyPrompt, client, target, denyCallerId);
                Click(Find<Button>(denyPrompt, "McpAttachDenyButton"));
                VerifyConsentError(ReadConsentResult(denied), "PERMISSION_DENIED", deniedId);
                VerifyConsentAudit(audit, client, deniedId, "Mcp.Audit.Denied");
                Require(ReferenceEquals(chooser.WindowInfos.CurrentItem, original) && !HasPackagedInspector(targetId, targetTitle),
                    "denial leaves the selected process and the owned target unchanged");

                var attached = BeginConsent(client, target, out var approveCallerId);
                var approvePrompt = WaitForConsentWindow(chooser, attached);
                var attachedId = VerifyConsentWindow(approvePrompt, client, target, approveCallerId);
                Click(Find<Button>(approvePrompt, "McpAttachApproveButton"));
                var attachmentId = VerifyAttachedProbe(ReadConsentResult(attached), targetId, targetStart, attachedId, expectedCapabilities);
                Console.WriteLine("MCP packaged smoke: authenticated attachment ready.");
                VerifyConsentAudit(audit, client, attachedId, "Mcp.Audit.Attached");
                WaitFor(() => HasPackagedInspector(targetId, targetTitle)
                              && chooser.WindowInfos.CurrentItem is WindowInfo current && current.OwningProcessId == targetId
                              && !chooser.IsAttaching,
                    "the packaged inspector in the target process and the selected WPF instance");
                WaitFor(() => ProbePipeExists(attachmentId), "the owned Probe endpoint to remain live after readiness");
                var otherClient = new AuditRequest(chooser, endpoint);
                var root = VerifyPackagedVisualTree(attachmentId, client, otherClient, audit, out var child);
                WaitForMcpRateLimitRefill();
                var rootHandle = ReadNodeHandle(root);
                if (!inspectAvailable)
                {
                    var unsupported = RequireProbeReadError(ReadElementInspection(client, attachmentId, rootHandle),
                        "NOT_SUPPORTED", attachmentId, out _);
                    Require(Equals(unsupported["retryable"], false), "a legacy Probe's capabilities do not change within the attachment");
                }

                var foreignInspection = inspectAvailable
                    ? VerifyPackagedElementInspection(attachmentId, client, otherClient, audit, root, child, targetTitle)
                    : RequireProbeReadError(ReadElementInspection(otherClient, attachmentId, rootHandle),
                        "TARGET_NOT_ATTACHED", null, out _);
                WaitForMcpRateLimitRefill();
                if (!propertiesAvailable)
                {
                    var unsupported = RequireProbeReadError(ReadProperties(client, attachmentId, rootHandle),
                        "NOT_SUPPORTED", attachmentId, out _);
                    Require(Equals(unsupported["retryable"], false), "an older Probe's property capability remains unavailable");
                }

                var foreignProperties = propertiesAvailable
                    ? VerifyPackagedPropertyQuery(attachmentId, client, otherClient, audit, rootHandle, targetTitle)
                    : RequireProbeReadError(ReadProperties(otherClient, attachmentId, rootHandle),
                        "TARGET_NOT_ATTACHED", null, out _);
                var activeAttachmentId = attachmentId;
                if (propertiesAvailable)
                {
                    WaitForMcpRateLimitRefill();
                    Console.WriteLine("MCP packaged smoke: testing the default read-only policy.");
                    VerifyReadOnlyPropertyWrites(chooser, audit, client, otherClient, attachmentId, rootHandle);
                    WaitForMcpRateLimitRefill();
                    VerifyWriteRequestConsent(chooser, dashboard, endpoint, target, client, otherClient, attachmentId, root);
                    WaitForMcpRateLimitRefill();
                    VerifyOneShotPropertyWrite(chooser, dashboard, target, targetTitle, client, attachmentId);
                    WaitForMcpRateLimitRefill();
                    var grantedHandle = VerifySessionPropertyWrite(chooser, dashboard, target, targetTitle, client,
                        otherClient, attachmentId);
                    WaitForMcpRateLimitRefill();
                    activeAttachmentId = VerifySessionGrantTargetReplacement(chooser, dashboard, selected, selectedTitle,
                        client, attachmentId, grantedHandle, expectedCapabilities);
                    WaitForMcpRateLimitRefill();
                    var retired = VerifyPendingWriteOnTargetExit(chooser, dashboard, selected, selectedTitle,
                        client, activeAttachmentId);
                    WaitForMcpRateLimitRefill();
                    var recoveryTitle = $"Probe fixture recovery {Guid.NewGuid():N}";
                    recoveryTarget = StartPackagedProbeFixture(fixtureFramework, recoveryTitle);
                    activeAttachmentId = VerifyReplacementAfterPendingWriteTargetExit(chooser, dashboard, recoveryTarget,
                        recoveryTitle, client, retired, expectedCapabilities);
                    WaitForMcpRateLimitRefill();
                }

                clients.SelectedItem = client.ClientId;
                WaitFor(() => revoke.IsEnabled, "revocation for the paired client with the active Probe");
                Click(revoke);
                WaitFor(() => !clients.Items.Contains(client.ClientId) && !ProbePipeExists(activeAttachmentId),
                    "revocation to retire the owned Probe endpoint");
                Require(!target.HasExited && !(recoveryTarget ?? selected).HasExited,
                    "revocation leaves the test-owned target processes running");
                client.SendRevoked();
                RequireProbeReadError(ReadVisualTree(otherClient, attachmentId, 0, 1), "TARGET_NOT_ATTACHED", null, out _);
                var retiredInspection = RequireProbeReadError(ReadElementInspection(otherClient, attachmentId, rootHandle),
                    "TARGET_NOT_ATTACHED", null, out _);
                Require(Equals(foreignInspection["message"], retiredInspection["message"])
                        && Equals(foreignInspection["retryable"], retiredInspection["retryable"]),
                    "inspection treats an attachment owned by another pairing as unavailable, like a retired attachment");
                var retiredProperties = RequireProbeReadError(ReadProperties(otherClient, attachmentId, rootHandle),
                    "TARGET_NOT_ATTACHED", null, out _);
                Require(Equals(foreignProperties["message"], retiredProperties["message"])
                        && Equals(foreignProperties["retryable"], retiredProperties["retryable"]),
                    "property reads treat an attachment owned by another pairing as unavailable, like a retired attachment");

                StopConsentFixture(target);
                Require(target.HasExited, "the owned WPF target process to exit");
                var stale = Task.Run(() => otherClient.SendAttachConsent(targetId, targetStart, Guid.NewGuid()));
                var staleResponse = ReadConsentResult(stale);
                var staleId = AuditRequest.ReadCorrelation(staleResponse);
                VerifyConsentError(staleResponse, "TARGET_EXITED", staleId);
                VerifyConsentAudit(audit, otherClient, staleId, "Mcp.Audit.TargetExited");
                Require(FindConsentWindow(chooser) is null, "the exited WPF instance is refused before prompting");
                otherClient.SendSuccess();
            }
            finally
            {
                if (recoveryTarget is not null)
                {
                    using (recoveryTarget)
                    {
                        StopConsentFixture(recoveryTarget);
                    }
                }

                StopConsentFixture(target);
            }
        }
        finally
        {
            StopConsentFixture(selected);
        }
    }

    private static void WaitForMcpRateLimitRefill()
    {
        // The test groups share the Host's loopback bucket.
        var refill = Stopwatch.StartNew();
        WaitFor(() => refill.Elapsed >= TimeSpan.FromMilliseconds(1100), "the Host's next rate-limit period");
    }

    private static Process StartPackagedProbeFixture(string fixtureFramework, string title, string? option = null)
    {
        var executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixtures", fixtureFramework,
            "Snoop.Host.SettingsSmoke.Fixture.exe");
        if (!File.Exists(executable))
        {
            throw new FileNotFoundException("Stage the repo-owned WPF fixture alongside the portable smoke.", executable);
        }

        var arguments = option is null ? $"\"{title}\"" : $"\"{title}\" {option}";
        return Process.Start(new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start the repo-owned WPF fixture.");
    }

    private static bool HasPackagedInspector(int processId, string targetTitle)
        => HasVisibleOwnedWindow(processId, $"{targetTitle} — Snoop Next");

    private static bool HasVisibleOwnedWindow(int processId, string title)
        => NativeMethods.GetRootWindowsOfProcess(processId)
                        .Any(handle => NativeMethods.IsWindowVisible(handle) && NativeMethods.GetText(handle) == title);

    private static Guid VerifyAttachedProbe(
        string response, int targetId, DateTime targetStart, Guid correlationId, string[] expectedCapabilities)
    {
        var structured = ReadPackagedToolResult(response);
        if (!structured.TryGetValue("attachmentId", out var attachmentValue) || attachmentValue is not string attachmentId
            || !Guid.TryParseExact(attachmentId, "D", out var attached) || attached == Guid.Empty || attachmentId != attached.ToString("D")
            || !structured.TryGetValue("ok", out var ok) || !Equals(ok, true)
            || !structured.TryGetValue("error", out var error) || error is not null
            || !structured.TryGetValue("data", out var dataValue) || dataValue is not IDictionary<string, object> data
            || !data.TryGetValue("state", out var state) || !Equals(state, "attached")
            || !data.TryGetValue("processId", out var processId) || !Equals(processId, targetId)
            || !data.TryGetValue("processStartUtc", out var startedValue) || startedValue is not string startedUtc
            || !DateTimeOffset.TryParse(startedUtc, CultureInfo.InvariantCulture, DateTimeStyles.None, out var started)
            || started.UtcDateTime != targetStart
            || !data.TryGetValue("architecture", out var architecture) || architecture is not ("x64" or "x86" or "arm64")
            || !data.TryGetValue("capabilities", out var capabilityValue) || capabilityValue is not IEnumerable capabilities
            || !capabilities.Cast<object>().SequenceEqual(expectedCapabilities))
        {
            throw new InvalidOperationException("Approval must establish an authenticated visual-tree Probe session for the exact WPF process instance.");
        }

        Require(AuditRequest.ReadCorrelation(response) == correlationId, "the Probe session result matches the approval's request ID");
        return attached;
    }

    private static IDictionary<string, object> ReadPackagedToolResult(string response)
    {
        var json = response.TrimStart();
        if (!json.StartsWith("{", StringComparison.Ordinal))
        {
            json = json.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                       .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal))?.Substring("data:".Length)
                   ?? throw new InvalidOperationException("Missing MCP response data.");
        }

        var message = new JavaScriptSerializer().DeserializeObject(json) as IDictionary<string, object>;
        if (message is null
            || !message.TryGetValue("result", out var resultValue) || resultValue is not IDictionary<string, object> result
            || !result.TryGetValue("structuredContent", out var structuredValue) || structuredValue is not IDictionary<string, object> structured)
        {
            throw new InvalidOperationException("Expected an MCP reply with structured tool results.");
        }

        return structured;
    }

    private static bool ProbePipeExists(Guid attachmentId)
    {
        // WaitNamedPipe checks only this fixture's endpoint and never opens a connection.
        if (WaitNamedPipeW(@"\\.\pipe\Snoop.Next.Probe.1." + attachmentId.ToString("N"), 1))
        {
            return true;
        }

        var error = Marshal.GetLastWin32Error();
        return error switch
        {
            ErrorFileNotFound => false,
            ErrorSemTimeout => true,
            _ => throw new Win32Exception(error),
        };
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipeW(string namedPipeName, uint timeoutMilliseconds);
}
