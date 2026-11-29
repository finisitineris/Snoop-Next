namespace Snoop.Bridge.Contracts.Tests;

using System;
using System.Linq;
using System.Text;
using NUnit.Framework;

[TestFixture]
public sealed class ElementInspectCodecTests
{
    private const string Attachment = "fcacb3eb-3762-4ef1-bb72-12599823deef";
    private const string Payload = "{\"elementHandle\":\"known_1\"}";
    private const string Summary = "{\"elementHandle\":\"known_1\",\"type\":\"Fixture.Label\",\"name\":\"标签\",\"path\":[{\"type\":\"Fixture.Window\",\"name\":null},{\"type\":\"Fixture.Label\",\"name\":\"标签\"}],\"pathPartial\":false,\"bounds\":null,\"capabilities\":[\"visual_tree\"]}";
    private static readonly Guid AttachmentId = Guid.Parse(Attachment);
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public void EncodesOnlyTheRequestedElementAndCanonicalUtcEnvelope()
    {
        var deadline = Now.AddTicks(1234567);
        var request = new ElementInspectRequest("inspect_element.1", AttachmentId, deadline.ToOffset(TimeSpan.FromHours(8)), "known_1");
        var frame = ElementInspectRequestCodec.Encode(request);
        Assert.That(Encoding.UTF8.GetString(frame), Is.EqualTo(RequestFrame(requestId: "inspect_element.1")));
        Assert.That(ElementInspectRequestCodec.IsInspectOperation(frame), Is.True);
        Assert.That(ElementInspectRequestCodec.IsInspectOperation(IpcRequestCodec.Encode(
            new VisualTreeReadRequest("tree-1", AttachmentId, deadline, 0, 1))), Is.False);

        Assert.That(ElementInspectRequestCodec.TryDecode(frame, AttachmentId, Now, out var decoded, out var error), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(error, Is.Null);
            Assert.That(decoded!.RequestId, Is.EqualTo("inspect_element.1"));
            Assert.That(decoded!.AttachmentId, Is.EqualTo(AttachmentId));
            Assert.That(decoded!.DeadlineUtc, Is.EqualTo(deadline));
            Assert.That(decoded!.DeadlineUtc.Offset, Is.EqualTo(TimeSpan.Zero));
            Assert.That(decoded!.ElementHandle, Is.EqualTo("known_1"));
        });
    }

    [TestCase("{}")]
    [TestCase("{\"elementHandle\":null}")]
    [TestCase("{\"elementHandle\":\"\"}")]
    [TestCase("{\"elementHandle\":\"a.b\"}")]
    [TestCase("{\"elementHandle\":\"\\uD800\"}")]
    [TestCase("{\"elementHandle\":\"valid\",\"unknown\":true}")]
    [TestCase("{\"elementHandle\":\"valid\",\"element\\u0048andle\":\"another\"}")]
    public void RejectsUnexpectedOrInvalidElementHandlePayload(string payload)
        => RejectRequest(RequestFrame(payload: payload), AttachmentId, BridgeErrorCodes.InvalidValue);

    [Test]
    public void EnforcesOpaqueTokenAndFrameLimits()
    {
        var handle = new string('x', 128);
        Assert.That(ElementInspectRequestCodec.TryDecode(Encoding.UTF8.GetBytes(
            RequestFrame(payload: $"{{\"elementHandle\":\"{handle}\"}}")), AttachmentId, Now, out var request, out _), Is.True);
        Assert.That(request!.ElementHandle, Is.EqualTo(handle));
        RejectRequest(RequestFrame(payload: $"{{\"elementHandle\":\"{handle}x\"}}"), AttachmentId, BridgeErrorCodes.InvalidValue);
        Assert.That(() => ElementInspectRequestCodec.Encode(new ElementInspectRequest("read-1", AttachmentId, Now.AddSeconds(1), handle + "x")),
            Throws.ArgumentException);
        var oversized = new byte[IpcRequestCodec.MaxFrameBytes + 1];
        Assert.That(ElementInspectRequestCodec.IsInspectOperation(oversized), Is.False);
        Assert.That(ElementInspectRequestCodec.TryDecode(oversized, AttachmentId, Now, out _, out var error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.InvalidValue));
    }

    [Test]
    public void EnforcesProtocolDeadlineAndLiveAttachment()
    {
        RejectRequest(RequestFrame(version: "2.0"), AttachmentId, BridgeErrorCodes.NotSupported);
        RejectRequest(RequestFrame(operation: "get_visual_tree"), AttachmentId, BridgeErrorCodes.NotSupported);
        RejectRequest(RequestFrame(), Guid.Empty, BridgeErrorCodes.TargetNotAttached);
        RejectRequest(RequestFrame(), Guid.Parse("41c544fc-9845-4c88-8c02-dcd39f9a2edc"), BridgeErrorCodes.StaleHandle);
        RejectRequest(RequestFrame(deadline: "2026-11-29T09:00:00Z"), AttachmentId, BridgeErrorCodes.Timeout);
        RejectRequest(RequestFrame(deadline: "2026-11-29T09:00:01+00:00"), AttachmentId, BridgeErrorCodes.InvalidValue);
        RejectRequest(RequestFrame(attachment: "fcacb3eb-0x62-4ef1-bb72-12599823deef"),
            Guid.Parse("fcacb3eb-0062-4ef1-bb72-12599823deef"), BridgeErrorCodes.InvalidValue);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SummaryRoundTripsApprovedFieldsAndNullableGeometry(bool useBounds)
    {
        var summary = new ElementSummary("known_1", "Fixture.Label", "标签",
            new[] { new ElementPathSegment("Fixture.Window", null), new ElementPathSegment("Fixture.Label", "标签") },
            false, useBounds ? new ElementBounds(-1.5, 2.25, 80, 12) : null, new[] { "visual_tree" });
        var frame = ElementInspectResponseCodec.Encode(ElementInspectResult.Success("read-1", AttachmentId, summary));
        Assert.That(ElementInspectResponseCodec.TryDecode(frame, out var result), Is.True);
        var decoded = result!.Summary!;
        Assert.Multiple(() =>
        {
            Assert.That(result.RequestId, Is.EqualTo("read-1"));
            Assert.That(result.AttachmentId, Is.EqualTo(AttachmentId));
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.ErrorCode, Is.Null);
            Assert.That(decoded.ElementHandle, Is.EqualTo("known_1"));
            Assert.That(decoded.Type, Is.EqualTo("Fixture.Label"));
            Assert.That(decoded.Name, Is.EqualTo("标签"));
            Assert.That(decoded.Path.Select(entry => entry.Type), Is.EqualTo(new[] { "Fixture.Window", "Fixture.Label" }));
            Assert.That(decoded.Path[0].Name, Is.Null);
            Assert.That(decoded.Path[1].Name, Is.EqualTo("标签"));
            Assert.That(decoded.PathPartial, Is.False);
            Assert.That(decoded.Capabilities, Is.EqualTo(new[] { "visual_tree" }));
            if (useBounds)
            {
                Assert.That(decoded.Bounds!.X, Is.EqualTo(-1.5));
                Assert.That(decoded.Bounds!.Y, Is.EqualTo(2.25));
                Assert.That(decoded.Bounds!.Width, Is.EqualTo(80));
                Assert.That(decoded.Bounds!.Height, Is.EqualTo(12));
            }
            else
            {
                Assert.That(decoded.Bounds, Is.Null);
            }
        });
    }

    [Test]
    public void SummaryRoundTripsWithoutASubtreeCapability()
    {
        var summary = new ElementSummary("known_1", "Fixture.Label", null,
            new[] { new ElementPathSegment("Fixture.Label", null) }, false, null, Array.Empty<string>());
        var frame = ElementInspectResponseCodec.Encode(ElementInspectResult.Success("read-1", AttachmentId, summary));
        Assert.That(Encoding.UTF8.GetString(frame), Does.Contain("\"capabilities\":[]"));
        Assert.That(ElementInspectResponseCodec.TryDecode(frame, out var result), Is.True);
        Assert.That(result!.Summary!.Capabilities, Is.Empty);
    }

    [TestCase("null")]
    [TestCase("\"visual_tree\"")]
    [TestCase("[null]")]
    [TestCase("[\"inspect_element\"]")]
    [TestCase("[\"visual_tree\",\"visual_tree\"]")]
    public void RejectsUnknownOrMalformedCapabilities(string capabilities)
        => RejectResponse(ResponseFrame(ReplaceSummary("[\"visual_tree\"]", capabilities)));

    [Test]
    public void FailureCarriesOnlyRecognizedErrorCode()
    {
        var frame = ElementInspectResponseCodec.Encode(ElementInspectResult.Failure("read-1", AttachmentId, BridgeErrorCodes.StaleHandle));
        Assert.That(Encoding.UTF8.GetString(frame),
            Is.EqualTo(ResponseFrame("null", "false", "{\"code\":\"STALE_HANDLE\"}")));
        Assert.That(ElementInspectResponseCodec.TryDecode(frame, out var result), Is.True);
        Assert.That(result!.Summary, Is.Null);
        Assert.That(result.ErrorCode, Is.EqualTo(BridgeErrorCodes.StaleHandle));
        RejectResponse(ResponseFrame("null", "false", "{\"code\":\"private target data\"}"));
        RejectResponse(ResponseFrame("null", "false", "{\"code\":\"STALE_HANDLE\",\"message\":\"private target data\"}"));
    }

    [TestCase("{\"x\":0,\"y\":0,\"width\":1e999,\"height\":2}")]
    [TestCase("{\"x\":0,\"y\":1,\"width\":0,\"height\":-3}")]
    [TestCase("{\"x\":0,\"x\":1,\"width\":2,\"height\":3}")]
    [TestCase("{\"x\":0,\"y\":1,\"width\":2,\"depth\":3}")]
    [TestCase("{\"x\":0,\"y\":1,\"width\":2,\"height\":\"3\"}")]
    [TestCase("[]")]
    public void RejectsNonfiniteOrMalformedBounds(string bounds)
        => RejectResponse(ResponseFrame(ReplaceSummary("\"bounds\":null", "\"bounds\":" + bounds)));

    [Test]
    public void RejectsOversizedPathAndMetadataOrUnsafeSummaryFields()
    {
        var oversizedPath = string.Join(",", Enumerable.Repeat("{\"type\":\"Fixture.Label\",\"name\":\"标签\"}", 65));
        var path = "[{\"type\":\"Fixture.Window\",\"name\":null},{\"type\":\"Fixture.Label\",\"name\":\"标签\"}]";
        RejectResponse(ResponseFrame(ReplaceSummary(path, "[" + oversizedPath + "]")));
        RejectResponse(ResponseFrame(ReplaceSummary(path, "[]")));
        RejectResponse(ResponseFrame(ReplaceSummary("Fixture.Window", new string('w', 257))));
        RejectResponse(ResponseFrame(ReplaceSummary(path, "[{\"type\":\"Fixture.Label\",\"name\":null}]")));
        RejectResponse(ResponseFrame(ReplaceSummary(path, "[{\"type\":\"Fixture.Other\",\"name\":\"标签\"}]")));
        RejectResponse(ResponseFrame(ReplaceSummary("visual_tree", "property_write")));
        RejectResponse(ResponseFrame(Summary.Insert(1, "\"text\":\"private target text\",")));
        RejectResponse(ResponseFrame(Summary.Insert(1, "\"type\":\"overridden\",")));
    }

    [Test]
    public void EncoderRejectsNonfiniteBoundsBeforeWriting()
    {
        var invalid = new ElementSummary("known_1", "Fixture.Label", null,
            new[] { new ElementPathSegment("Fixture.Label", null) }, false,
            new ElementBounds(0, 0, double.NaN, 0), new[] { "visual_tree" });
        Assert.That(() => ElementInspectResponseCodec.Encode(ElementInspectResult.Success("read-1", AttachmentId, invalid)),
            Throws.ArgumentException);
    }

    private static void RejectRequest(string input, Guid attachment, string expected)
    {
        Assert.That(ElementInspectRequestCodec.TryDecode(Encoding.UTF8.GetBytes(input), attachment, Now, out var result, out var error), Is.False);
        Assert.That(result, Is.Null);
        Assert.That(error, Is.EqualTo(expected));
    }

    private static void RejectResponse(string input)
    {
        Assert.That(ElementInspectResponseCodec.TryDecode(Encoding.UTF8.GetBytes(input), out var response), Is.False);
        Assert.That(response, Is.Null);
    }

    private static string RequestFrame(string payload = Payload, string attachment = Attachment,
        string deadline = "2026-11-29T09:00:00.1234567Z", string requestId = "read-1",
        string version = "1.0", string operation = "inspect_element")
        => $"{{\"protocolVersion\":\"{version}\",\"requestId\":\"{requestId}\",\"attachmentId\":\"{attachment}\",\"operation\":\"{operation}\",\"deadlineUtc\":\"{deadline}\",\"payload\":{payload}}}";

    private static string ResponseFrame(string data, string ok = "true", string error = "null")
        => $"{{\"schemaVersion\":\"1.0\",\"requestId\":\"read-1\",\"attachmentId\":\"{Attachment}\",\"ok\":{ok},\"data\":{data},\"error\":{error}}}";

    private static string ReplaceSummary(string previous, string replacement)
    {
        var index = Summary.IndexOf(previous, StringComparison.Ordinal);
        return Summary.Remove(index, previous.Length).Insert(index, replacement);
    }
}
