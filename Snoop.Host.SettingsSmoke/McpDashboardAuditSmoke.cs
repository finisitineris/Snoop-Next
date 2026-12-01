namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Snoop;

internal static partial class McpDashboardSmoke
{
    private static void VerifyAuditRows(
        ItemsControl audit, Guid successfulRequestId, Guid invalidRequestId, AuditRequest firstClient, AuditRequest secondClient)
    {
        Require(ReadAuditCell(audit.Items[0], "Action") == "MCP request"
                && ReadAuditCell(audit.Items[0], "Outcome") == "Denied"
                && ReadAuditCell(audit.Items[0], "ClientId") == "Unverified",
            "the newest unverified request is reported as denied without using its caller-supplied action");
        Require(ReadAuditCell(audit.Items[1], "Action") == "List processes"
                && ReadAuditCell(audit.Items[1], "Outcome") == "Invalid input"
                && ReadAuditCell(audit.Items[1], "ClientId") == secondClient.ClientId.ToString("D"),
            "the authenticated invalid discovery outcome");
        Require(ReadAuditCell(audit.Items[2], "Action") == "List processes"
                && ReadAuditCell(audit.Items[2], "Outcome") == "Succeeded"
                && ReadAuditCell(audit.Items[2], "ClientId") == firstClient.ClientId.ToString("D"),
            "the authenticated successful discovery outcome");
        var deniedId = ReadAuditCell(audit.Items[0], "RequestId");
        Require(Guid.TryParseExact(deniedId, "D", out var deniedRequestId)
                && deniedRequestId != Guid.Empty && deniedRequestId != successfulRequestId && deniedRequestId != invalidRequestId,
            "a separate server-generated correlation ID for the denied request");
        Require(ReadAuditCell(audit.Items[1], "RequestId") == invalidRequestId.ToString("D")
                && ReadAuditCell(audit.Items[2], "RequestId") == successfulRequestId.ToString("D"),
            "the dashboard correlation IDs match real MCP structured results");

        audit.UpdateLayout();
        var rendered = ReadVisualText(audit).ToArray();
        Require(rendered.Contains("Denied", StringComparer.Ordinal)
                && rendered.Any(text => text.IndexOf("Unverified", StringComparison.Ordinal) >= 0)
                && rendered.Any(text => text.IndexOf(secondClient.ClientId.ToString("D"), StringComparison.Ordinal) >= 0)
                && rendered.Any(text => text.IndexOf(deniedId, StringComparison.Ordinal) >= 0)
                && rendered.Any(text => text.EndsWith(" UTC", StringComparison.Ordinal)),
            "rendered denial outcome, UTC time, client attribution and correlation ID");

        var visibleValues = audit.Items.Cast<object>()
                                 .SelectMany(row => new[] { "Time", "Action", "Outcome", "RequestId", "ClientId" }
                                     .Select(property => ReadAuditCell(row, property)))
                                 .Concat(rendered);
        Require(visibleValues.All(text => firstClient.IsRedacted(text) && secondClient.IsRedacted(text)),
            "audit values exclude bearer credentials, search arguments and client-supplied identity");
    }

    private static void VerifyPairedClients(ListBox clients, AuditRequest firstClient, AuditRequest secondClient)
    {
        Require(clients.Items.Count == 2
                && clients.Items.Contains(firstClient.ClientId) && clients.Items.Contains(secondClient.ClientId),
            "the client view contains both connection IDs");
        clients.UpdateLayout();
        var rendered = ReadVisualText(clients).ToArray();
        Require(rendered.Contains(firstClient.ClientId.ToString("D"), StringComparer.Ordinal)
                && rendered.Contains(secondClient.ClientId.ToString("D"), StringComparer.Ordinal)
                && rendered.All(text => firstClient.IsRedacted(text) && secondClient.IsRedacted(text)),
            "the client rows display both IDs with their credentials redacted");
    }

    private static string ReadAuditCell(object row, string property)
        => row.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public)?.GetValue(row) as string
           ?? throw new InvalidOperationException("Missing MCP audit cell " + property + ".");

    private static IEnumerable<string> ReadVisualText(DependencyObject visual)
    {
        if (visual is TextBlock text)
        {
            yield return text.Text;
            // WPF does not always project the contents of inline runs into TextBlock.Text.
            foreach (var run in text.Inlines.OfType<Run>())
            {
                yield return run.Text;
            }
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
        {
            foreach (var child in ReadVisualText(VisualTreeHelper.GetChild(visual, index)))
            {
                yield return child;
            }
        }
    }

    private sealed class AuditRequest
    {
        private const string Protocol = "2026-07-28";
        private readonly string endpoint;
        private readonly string authorization;
        private readonly string deniedAuthorization = "Bearer " + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        private readonly string query = "audit-query-" + Guid.NewGuid().ToString("N");
        private readonly string invalidArgument = "audit-argument-" + Guid.NewGuid().ToString("N");
        private readonly string client = "audit-client-" + Guid.NewGuid().ToString("N");

        public AuditRequest(AppChooser chooser, string endpoint)
        {
            this.endpoint = endpoint;
            // Pair via the smoke-owned launcher without altering the system clipboard.
            var controller = typeof(AppChooser).GetField("mcpHostController", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(chooser);
            var pairing = chooser.Dispatcher.Invoke(() =>
                controller?.GetType().GetMethod("PairClientAsync")?.Invoke(controller, null) as Task
                ?? throw new InvalidOperationException("Missing MCP client pairing operation."));
            WaitFor(() => pairing.IsCompleted, "a completed MCP client pairing operation");
            pairing.GetAwaiter().GetResult();
            var pairedClient = pairing.GetType().GetProperty("Result")?.GetValue(pairing)
                               ?? throw new InvalidOperationException("Missing paired client configuration.");
            this.ClientId = pairedClient.GetType().GetProperty("ClientId")?.GetValue(pairedClient) is Guid id && id != Guid.Empty
                ? id
                : throw new InvalidOperationException("Missing paired client ID.");
            var configuration = pairedClient.GetType().GetProperty("Configuration")?.GetValue(pairedClient) as string;
            var match = Regex.Match(configuration ?? string.Empty, "\"Authorization\"\\s*:\\s*\"(?<bearer>Bearer [0-9a-f]{64})\"",
                RegexOptions.CultureInvariant);
            Require(match.Success, "a test credential from the running launcher controller");
            this.authorization = match.Groups["bearer"].Value;
        }

        public Guid ClientId { get; }

        public bool HasDistinctCredential(AuditRequest other)
            => this.ClientId != other.ClientId && !string.Equals(this.authorization, other.authorization, StringComparison.Ordinal);

        public Guid SendSuccess()
            => ReadCorrelation(this.Send("{\"query\":\"" + this.query + "\"}", this.authorization, HttpStatusCode.OK));

        public Guid SendInvalid()
            => ReadCorrelation(this.Send("{\"pageSize\":\"" + this.invalidArgument + "\"}", this.authorization, HttpStatusCode.OK));

        public void SendDenied()
            => this.Send("{\"query\":\"" + this.query + "\"}", this.deniedAuthorization, HttpStatusCode.Unauthorized);

        public void SendRevoked()
            => this.Send("{\"query\":\"" + this.query + "\"}", this.authorization, HttpStatusCode.Unauthorized);

        public string SendVisualTree(string arguments)
            => this.Send(arguments, this.authorization, HttpStatusCode.OK, "get_visual_tree");

        public string SendInspectElement(string arguments)
            => this.Send(arguments, this.authorization, HttpStatusCode.OK, "inspect_element");

        public string SendProperties(string arguments)
            => this.Send(arguments, this.authorization, HttpStatusCode.OK, "get_properties");

        public string SendSetProperty(string arguments)
            => this.Send(arguments, this.authorization, HttpStatusCode.OK, "set_property");

        public string SendInvokeElement(string arguments)
            => this.Send(arguments, this.authorization, HttpStatusCode.OK, "invoke_element");

        public string SendUiaTool(string tool, string arguments)
            => this.Send(arguments, this.authorization, HttpStatusCode.OK, tool);

        public string SendUnauthenticatedCall(string tool, string arguments, bool revoked)
            => this.Send(arguments, revoked ? this.authorization : this.deniedAuthorization, HttpStatusCode.Unauthorized, tool);

        public string SendAttachConsent(int processId, DateTime processStartUtc, Guid callerRequestId)
            => this.Send(BuildAttachArguments(processId, processStartUtc, callerRequestId),
                this.authorization, HttpStatusCode.OK, "request_attach");

        public static string BuildAttachArguments(int processId, DateTime processStartUtc, Guid callerRequestId)
        {
            var processStart = processStartUtc.ToString("O", CultureInfo.InvariantCulture);
            return "{\"processId\":" + processId.ToString(CultureInfo.InvariantCulture)
                   + ",\"processStartUtc\":\"" + processStart
                   + "\",\"requestId\":\"" + callerRequestId.ToString("N") + "\"}";
        }

        public bool IsRedacted(string text)
            => text.IndexOf(this.authorization.Substring("Bearer ".Length), StringComparison.Ordinal) < 0
               && text.IndexOf(this.deniedAuthorization.Substring("Bearer ".Length), StringComparison.Ordinal) < 0
               && text.IndexOf(this.query, StringComparison.Ordinal) < 0
               && text.IndexOf(this.invalidArgument, StringComparison.Ordinal) < 0
               && text.IndexOf(this.client, StringComparison.Ordinal) < 0;

        private string Send(string arguments, string auth, HttpStatusCode expectedStatus, string tool = "list_processes")
        {
            var request = WebRequest.CreateHttp(this.endpoint);
            request.Method = "POST";
            request.Accept = "application/json, text/event-stream";
            request.ContentType = "application/json";
            request.Proxy = null;
            request.KeepAlive = false;
            request.Timeout = tool is "request_attach" or "set_property" or "invoke_element"
                or "request_uia_attach" or "invoke_uia_element" ? 30000 : 10000;
            request.ReadWriteTimeout = 10000;
            request.Headers.Add("Authorization", auth);
            request.Headers.Add("MCP-Protocol-Version", Protocol);
            request.Headers.Add("Mcp-Method", "tools/call");
            request.Headers.Add("Mcp-Name", tool);
            var json = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{"
                       + "\"name\":\"" + tool + "\",\"arguments\":" + arguments + ",\"_meta\":{"
                       + "\"io.modelcontextprotocol/protocolVersion\":\"" + Protocol + "\","
                       + "\"io.modelcontextprotocol/clientInfo\":{\"name\":\"" + this.client + "\",\"version\":\"1.0\"},"
                       + "\"io.modelcontextprotocol/clientCapabilities\":{}}}}";
            var bytes = Encoding.UTF8.GetBytes(json);
            request.ContentLength = bytes.Length;
            using (var body = request.GetRequestStream())
            {
                body.Write(bytes, 0, bytes.Length);
            }

            try
            {
                using var response = (HttpWebResponse)request.GetResponse();
                Require(response.StatusCode == expectedStatus, "the expected MCP tool HTTP response status");
                using var reader = new StreamReader(
                    response.GetResponseStream() ?? throw new InvalidOperationException("Missing MCP response stream."));
                return reader.ReadToEnd();
            }
            catch (WebException exception) when (exception.Response is HttpWebResponse)
            {
                using var response = (HttpWebResponse)exception.Response;
                Require(response.StatusCode == HttpStatusCode.Unauthorized && expectedStatus == HttpStatusCode.Unauthorized,
                    "the expected rejection of an unauthenticated MCP request");
                return string.Empty;
            }
        }

        public static Guid ReadCorrelation(string response)
        {
            // Anchor on the structured object to avoid matching the JSON-escaped text fallback.
            var match = Regex.Match(response, "\"structuredContent\"\\s*:\\s*\\{[^{}]*?\"requestId\"\\s*:\\s*\"(?<id>[0-9a-f-]{32,36})\"",
                RegexOptions.CultureInvariant);
            var parsed = Guid.TryParse(match.Groups["id"].Value, out var id);
            Require(match.Success && parsed && id != Guid.Empty, "an MCP structured response with a server-generated request ID");
            return id;
        }
    }
}
