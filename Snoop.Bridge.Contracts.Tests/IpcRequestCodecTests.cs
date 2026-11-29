namespace Snoop.Bridge.Contracts.Tests;

using System;
using System.Text;
using System.Text.Json;
using NUnit.Framework;

[TestFixture]
public sealed class IpcRequestCodecTests
{
    private const string Attachment = "fcacb3eb-3762-4ef1-bb72-12599823deef";
    private const string Deadline = "2026-11-29T09:00:00.1234567Z";
    private const string StandardPayload = "{\"depth\":0,\"pageSize\":250}";
    private static readonly Guid AttachmentId = Guid.Parse(Attachment);
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public void EncodeWritesTheCanonicalEnvelopeAndRoundTrips()
    {
        var deadline = Now.AddTicks(1234567);
        var request = new VisualTreeReadRequest(
            "read-visual_tree.1", AttachmentId, deadline.ToOffset(TimeSpan.FromHours(8)), 6, 250, "root_5", "cursor-2");
        var frame = IpcRequestCodec.Encode(request);

        using var json = JsonDocument.Parse(frame);
        var envelope = json.RootElement;
        var payload = envelope.GetProperty("payload");
        Assert.Multiple(() =>
        {
            Assert.That(IpcRequestCodec.ProtocolVersion, Is.EqualTo("1.0"));
            Assert.That(IpcRequestCodec.VisualTreeOperation, Is.EqualTo("get_visual_tree"));
            Assert.That(IpcRequestCodec.MaxFrameBytes, Is.EqualTo(16 * 1024));
            Assert.That(IpcRequestCodec.MaxTreeDepth, Is.EqualTo(6));
            Assert.That(IpcRequestCodec.MaxTreePageSize, Is.EqualTo(250));
            Assert.That(envelope.GetProperty("protocolVersion").GetString(), Is.EqualTo("1.0"));
            Assert.That(envelope.GetProperty("requestId").GetString(), Is.EqualTo("read-visual_tree.1"));
            Assert.That(envelope.GetProperty("attachmentId").GetString(), Is.EqualTo(Attachment));
            Assert.That(envelope.GetProperty("operation").GetString(), Is.EqualTo("get_visual_tree"));
            Assert.That(envelope.GetProperty("deadlineUtc").GetString(), Is.EqualTo(Deadline));
            Assert.That(payload.GetProperty("depth").GetInt32(), Is.EqualTo(6));
            Assert.That(payload.GetProperty("pageSize").GetInt32(), Is.EqualTo(250));
            Assert.That(payload.GetProperty("root").GetString(), Is.EqualTo("root_5"));
            Assert.That(payload.GetProperty("cursor").GetString(), Is.EqualTo("cursor-2"));
        });

        var decoded = Decode(frame);
        Assert.Multiple(() =>
        {
            Assert.That(decoded.RequestId, Is.EqualTo("read-visual_tree.1"));
            Assert.That(decoded.AttachmentId, Is.EqualTo(AttachmentId));
            Assert.That(decoded.DeadlineUtc, Is.EqualTo(deadline));
            Assert.That(decoded.DeadlineUtc.Offset, Is.EqualTo(TimeSpan.Zero));
            Assert.That(decoded.Depth, Is.EqualTo(6));
            Assert.That(decoded.PageSize, Is.EqualTo(250));
            Assert.That(decoded.Root, Is.EqualTo("root_5"));
            Assert.That(decoded.Cursor, Is.EqualTo("cursor-2"));
        });
    }

    [TestCase("{\"depth\":0,\"pageSize\":1}")]
    [TestCase("{\"depth\":0,\"pageSize\":1,\"root\":null,\"cursor\":null}")]
    public void OptionalHandlesMayBeAbsentOrNull(string payload)
    {
        var decoded = Decode(Utf8(Envelope(payload: payload, deadline: "2026-11-29T09:00:01Z")));

        Assert.Multiple(() =>
        {
            Assert.That(decoded.Depth, Is.Zero);
            Assert.That(decoded.PageSize, Is.EqualTo(1));
            Assert.That(decoded.Root, Is.Null);
            Assert.That(decoded.Cursor, Is.Null);
        });
    }

    [Test]
    public void ReadsTheSameAttachmentInUppercaseGuidForm()
    {
        var decoded = Decode(Utf8(Envelope(attachment: Attachment.ToUpperInvariant())));

        Assert.That(decoded.AttachmentId, Is.EqualTo(AttachmentId));
    }

    [TestCase("{}")]
    [TestCase("[]")]
    [TestCase("null")]
    [TestCase("{")]
    [TestCase("{\"protocolVersion\":1,\"requestId\":\"read-1\"}")]
    public void InvalidJsonOrEnvelopeIsRejected(string json)
        => AssertRejected(Utf8(json), BridgeErrorCodes.InvalidValue, AttachmentId);

    [TestCase("{\"depth\":-1,\"pageSize\":1}")]
    [TestCase("{\"depth\":7,\"pageSize\":1}")]
    [TestCase("{\"depth\":0,\"pageSize\":0}")]
    [TestCase("{\"depth\":0,\"pageSize\":251}")]
    [TestCase("{\"depth\":\"1\",\"pageSize\":1}")]
    [TestCase("{\"depth\":1,\"pageSize\":1.5}")]
    [TestCase("{\"depth\":1.0,\"pageSize\":1}")]
    [TestCase("{\"depth\":1,\"pageSize\":1e1}")]
    [TestCase("{\"depth\":0}")]
    [TestCase("{\"pageSize\":1}")]
    [TestCase("{\"depth\":0,\"depth\":1,\"pageSize\":1}")]
    [TestCase("{\"depth\":0,\"pageSize\":1,\"unrecognized\":true}")]
    [TestCase("{\"depth\":0,\"pageSize\":1,\"root\":\"\"}")]
    [TestCase("{\"depth\":0,\"pageSize\":1,\"root\":\"bad/handle\"}")]
    [TestCase("{\"depth\":0,\"pageSize\":1,\"cursor\":23}")]
    [TestCase("{\"depth\":0,\"pageSize\":1,\"cursor\":\"\\ud800\"}")]
    [TestCase("null")]
    [TestCase("[]")]
    public void MalformedAndOutOfRangePayloadsAreRejected(string payload)
        => AssertRejected(Utf8(Envelope(payload: payload)), BridgeErrorCodes.InvalidValue, AttachmentId);

    [TestCase("")]
    [TestCase("with space")]
    [TestCase("读-1")]
    public void InvalidRequestIdsAreRejected(string requestId)
        => AssertRejected(Utf8(Envelope(requestId: requestId)), BridgeErrorCodes.InvalidValue, AttachmentId);

    [Test]
    public void IdAndOpaqueHandleLengthsAreBounded()
    {
        var longestId = new string('r', 128);
        var longestRoot = new string('h', 128);
        var longestCursor = new string('c', 256);
        var decoded = Decode(Utf8(Envelope(requestId: longestId, payload: Payload(longestRoot, longestCursor))));

        Assert.That(decoded.RequestId, Is.EqualTo(longestId));
        AssertRejected(Utf8(Envelope(requestId: longestId + "r")), BridgeErrorCodes.InvalidValue, AttachmentId);
        AssertRejected(Utf8(Envelope(payload: Payload(longestRoot + "h", longestCursor))), BridgeErrorCodes.InvalidValue, AttachmentId);
        AssertRejected(Utf8(Envelope(payload: Payload(longestRoot, longestCursor + "c"))), BridgeErrorCodes.InvalidValue, AttachmentId);

        static string Payload(string root, string cursor)
            => $"{{\"depth\":0,\"pageSize\":1,\"root\":\"{root}\",\"cursor\":\"{cursor}\"}}";
    }

    [Test]
    public void EncoderRejectsRequestsThatWouldFailTheWireContract()
    {
        var invalid = new VisualTreeReadRequest("read-1", AttachmentId, Now.AddSeconds(1), 0, 251);

        Assert.Throws<ArgumentException>(() => IpcRequestCodec.Encode(invalid));
    }

    [TestCase("00000000-0000-0000-0000-000000000000")]
    [TestCase("fcacb3eb37624ef1bb7212599823deef")]
    [TestCase("{fcacb3eb-3762-4ef1-bb72-12599823deef}")]
    public void EmptyAndNonCanonicalAttachmentIdsAreRejected(string attachment)
        => AssertRejected(Utf8(Envelope(attachment: attachment)), BridgeErrorCodes.InvalidValue, AttachmentId);

    [TestCase("+cacb3eb-3762-4ef1-bb72-12599823deef", "0cacb3eb-3762-4ef1-bb72-12599823deef")]
    [TestCase("fcacb3eb-0x62-4ef1-bb72-12599823deef", "fcacb3eb-0062-4ef1-bb72-12599823deef")]
    public void CompatibilityGuidSpellingsAreRejectedEvenWhenTheParsedAttachmentMatches(string text, string activeAttachment)
        => AssertRejected(Utf8(Envelope(attachment: text)), BridgeErrorCodes.InvalidValue, Guid.Parse(activeAttachment));

    [TestCase("2026-11-29T09:01:00.0000000+00:00")]
    [TestCase("2026-11-29T09:01:00.12345678Z")]
    [TestCase("2026-11-31T09:01:00Z")]
    public void DeadlinesMustBeValidUtcInstantsInWireFormat(string deadline)
        => AssertRejected(Utf8(Envelope(deadline: deadline)), BridgeErrorCodes.InvalidValue, AttachmentId);

    [TestCase("2026-11-29T08:59:59.9999999Z")]
    [TestCase("2026-11-29T09:00:00Z")]
    public void ExpiredDeadlinesAreRejected(string deadline)
        => AssertRejected(Utf8(Envelope(deadline: deadline)), BridgeErrorCodes.Timeout, AttachmentId);

    [TestCase("2.0", "get_visual_tree")]
    [TestCase("1.0", "inspect_element")]
    public void UnsupportedVersionsAndOperationsAreDistinguishedFromInvalidValues(string version, string operation)
        => AssertRejected(Utf8(Envelope(version: version, operation: operation)), BridgeErrorCodes.NotSupported, AttachmentId);

    [Test]
    public void AttachmentMustMatchAnActiveAttachment()
    {
        var frame = Utf8(Envelope());
        var otherAttachmentId = Guid.Parse("41c544fc-9845-4c88-8c02-dcd39f9a2edc");

        AssertRejected(frame, BridgeErrorCodes.TargetNotAttached, Guid.Empty);
        AssertRejected(frame, BridgeErrorCodes.StaleHandle, otherAttachmentId);
    }

    [TestCase("\"requestId\":\"second\",")]
    [TestCase("\"request\\u0049d\":\"second\",")]
    [TestCase("\"traceId\":\"unknown\",")]
    public void DuplicateAndUnexpectedEnvelopeFieldsAreRejected(string extraMember)
    {
        var envelope = Envelope().Insert(1, extraMember);

        AssertRejected(Utf8(envelope), BridgeErrorCodes.InvalidValue, AttachmentId);
    }

    [Test]
    public void InvalidUtf8InsideAStringIsRejected()
    {
        var json = Envelope(requestId: "x");
        var frame = Utf8(json);
        var requestIdOffset = json.IndexOf("\"x\"", StringComparison.Ordinal) + 1;
        frame[requestIdOffset] = 0xFF;

        AssertRejected(frame, BridgeErrorCodes.InvalidValue, AttachmentId);
    }

    [Test]
    public void FrameByteLimitIncludesJsonWhitespace()
    {
        var json = Envelope().PadRight(IpcRequestCodec.MaxFrameBytes);

        Assert.That(Decode(Utf8(json)).RequestId, Is.EqualTo("read-1"));
        AssertRejected(Utf8(json + " "), BridgeErrorCodes.InvalidValue, AttachmentId);
        AssertRejected(Array.Empty<byte>(), BridgeErrorCodes.InvalidValue, AttachmentId);
        AssertRejected(null, BridgeErrorCodes.InvalidValue, AttachmentId);
    }

    private static VisualTreeReadRequest Decode(byte[] frame)
    {
        Assert.That(IpcRequestCodec.TryDecode(frame, AttachmentId, Now, out var request, out var errorCode), Is.True);
        Assert.That(errorCode, Is.Null);
        Assert.That(request, Is.Not.Null);
        return request!;
    }

    private static void AssertRejected(byte[]? frame, string expectedError, Guid currentAttachmentId)
    {
        var accepted = IpcRequestCodec.TryDecode(frame, currentAttachmentId, Now, out var request, out var errorCode);

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.False);
            Assert.That(request, Is.Null);
            Assert.That(errorCode, Is.EqualTo(expectedError));
        });
    }

    private static string Envelope(
        string version = "1.0",
        string requestId = "read-1",
        string attachment = Attachment,
        string operation = "get_visual_tree",
        string deadline = Deadline,
        string payload = StandardPayload)
        => $"{{\"protocolVersion\":\"{version}\",\"requestId\":\"{requestId}\",\"attachmentId\":\"{attachment}\"," +
           $"\"operation\":\"{operation}\",\"deadlineUtc\":\"{deadline}\",\"payload\":{payload}}}";

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}
