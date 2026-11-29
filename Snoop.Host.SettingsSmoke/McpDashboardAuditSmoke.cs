namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Snoop;

internal static partial class McpDashboardSmoke
{
    private static void VerifyAuditRows(
        ItemsControl audit, Guid successfulRequestId, Guid invalidRequestId, AuditRequest request)
    {
        Require(ReadAuditCell(audit.Items[0], "Action") == "MCP request"
                && ReadAuditCell(audit.Items[0], "Outcome") == "Denied",
            "the newest unverified request is reported as denied without using its caller-supplied action");
        Require(ReadAuditCell(audit.Items[1], "Action") == "List processes"
                && ReadAuditCell(audit.Items[1], "Outcome") == "Invalid input",
            "the authenticated invalid discovery outcome");
        Require(ReadAuditCell(audit.Items[2], "Action") == "List processes"
                && ReadAuditCell(audit.Items[2], "Outcome") == "Succeeded",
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
                && rendered.Any(text => text.IndexOf(deniedId, StringComparison.Ordinal) >= 0)
                && rendered.Any(text => text.EndsWith(" UTC", StringComparison.Ordinal)),
            "rendered denial outcome, UTC time and correlation ID");

        var visibleValues = audit.Items.Cast<object>()
                                 .SelectMany(row => new[] { "Time", "Action", "Outcome", "RequestId" }
                                     .Select(property => ReadAuditCell(row, property)))
                                 .Concat(rendered);
        Require(visibleValues.All(request.IsRedacted),
            "audit values exclude bearer credentials, search arguments and client-supplied identity");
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
            // Use only the known smoke-owned launcher and its existing configuration method. Leave the real clipboard untouched.
            var controller = typeof(AppChooser).GetField("mcpHostController", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(chooser);
            var configuration = controller?.GetType().GetMethod("GetConfiguration")?.Invoke(controller, null) as string;
            var match = Regex.Match(configuration ?? string.Empty, "\"Authorization\"\\s*:\\s*\"(?<bearer>Bearer [0-9a-f]{64})\"",
                RegexOptions.CultureInvariant);
            Require(match.Success, "a test credential from the running launcher controller");
            this.authorization = match.Groups["bearer"].Value;
        }

        public Guid SendSuccess()
            => ReadCorrelation(this.Send("{\"query\":\"" + this.query + "\"}", this.authorization, HttpStatusCode.OK));

        public Guid SendInvalid()
            => ReadCorrelation(this.Send("{\"pageSize\":\"" + this.invalidArgument + "\"}", this.authorization, HttpStatusCode.OK));

        public void SendDenied()
            => this.Send("{\"query\":\"" + this.query + "\"}", this.deniedAuthorization, HttpStatusCode.Unauthorized);

        public bool IsRedacted(string text)
            => text.IndexOf(this.authorization.Substring("Bearer ".Length), StringComparison.Ordinal) < 0
               && text.IndexOf(this.deniedAuthorization.Substring("Bearer ".Length), StringComparison.Ordinal) < 0
               && text.IndexOf(this.query, StringComparison.Ordinal) < 0
               && text.IndexOf(this.invalidArgument, StringComparison.Ordinal) < 0
               && text.IndexOf(this.client, StringComparison.Ordinal) < 0;

        private string Send(string arguments, string auth, HttpStatusCode expectedStatus)
        {
            var request = WebRequest.CreateHttp(this.endpoint);
            request.Method = "POST";
            request.Accept = "application/json, text/event-stream";
            request.ContentType = "application/json";
            request.Proxy = null;
            request.KeepAlive = false;
            request.Timeout = 10000;
            request.ReadWriteTimeout = 10000;
            request.Headers.Add("Authorization", auth);
            request.Headers.Add("MCP-Protocol-Version", Protocol);
            request.Headers.Add("Mcp-Method", "tools/call");
            request.Headers.Add("Mcp-Name", "list_processes");
            var json = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{"
                       + "\"name\":\"list_processes\",\"arguments\":" + arguments + ",\"_meta\":{"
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

        private static Guid ReadCorrelation(string response)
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
