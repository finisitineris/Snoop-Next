namespace Snoop.Bridge.Contracts.Tests;

using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using NUnit.Framework;

[TestFixture]
public sealed class VisualTreeResponseCodecTests
{
    private const string Attachment = "fcacb3eb-3762-4ef1-bb72-12599823deef";
    private const string CapturedUtc = "2026-11-29T09:00:00.1234567Z";
    private const string Node = "{\"handle\":\"node_2\",\"parentHandle\":\"root-1\",\"type\":\"Fixture.Label\",\"name\":\"标签\",\"childCount\":2,\"hasMoreChildren\":true}";
    private static readonly Guid AttachmentId = Guid.Parse(Attachment);

    [Test]
    public void SuccessRoundTripsWireShapeAndCapturedUtc()
    {
        var captured = new DateTimeOffset(2026, 11, 29, 17, 0, 0, TimeSpan.FromHours(8)).AddTicks(1234567);
        var node = new VisualTreeNode("node_2", "root-1", "Fixture.Label", "标签", 2, true);
        var page = new VisualTreePage(new[] { node }, "next_3", captured, true);
        var frame = VisualTreeResponseCodec.Encode(VisualTreeReadResult.Success("read-1", AttachmentId, page));

        using var document = JsonDocument.Parse(frame);
        var envelope = document.RootElement;
        var data = envelope.GetProperty("data");
        var actual = Decode(frame);
        var actualPage = actual.Page!;
        var actualNode = actualPage.Items.Single();

        Assert.Multiple(() =>
        {
            Assert.That(envelope.EnumerateObject().Count(), Is.EqualTo(6));
            Assert.That(envelope.GetProperty("schemaVersion").GetString(), Is.EqualTo("1.0"));
            Assert.That(envelope.GetProperty("ok").GetBoolean(), Is.True);
            Assert.That(envelope.GetProperty("error").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(data.GetProperty("capturedUtc").GetString(), Is.EqualTo(CapturedUtc));
            Assert.That(actual.RequestId, Is.EqualTo("read-1"));
            Assert.That(actual.AttachmentId, Is.EqualTo(AttachmentId));
            Assert.That(actual.IsSuccess, Is.True);
            Assert.That(actual.ErrorCode, Is.Null);
            Assert.That(actualPage.NextCursor, Is.EqualTo("next_3"));
            Assert.That(actualPage.CapturedUtc, Is.EqualTo(captured));
            Assert.That(actualPage.CapturedUtc.Offset, Is.EqualTo(TimeSpan.Zero));
            Assert.That(actualPage.Partial, Is.True);
            Assert.That(actualNode.Handle, Is.EqualTo("node_2"));
            Assert.That(actualNode.ParentHandle, Is.EqualTo("root-1"));
            Assert.That(actualNode.Type, Is.EqualTo("Fixture.Label"));
            Assert.That(actualNode.Name, Is.EqualTo("标签"));
            Assert.That(actualNode.ChildCount, Is.EqualTo(2));
            Assert.That(actualNode.HasMoreChildren, Is.True);
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void FailureRoundTripsOptionalCorrelationAndMachineCode(bool hasRequest, bool hasAttachment)
    {
        var requestId = hasRequest ? "read-1" : null;
        var attachmentId = hasAttachment ? AttachmentId : Guid.Empty;
        var actual = Decode(VisualTreeResponseCodec.Encode(
            VisualTreeReadResult.Failure(requestId, attachmentId, BridgeErrorCodes.TargetExited)));

        Assert.Multiple(() =>
        {
            Assert.That(actual.RequestId, Is.EqualTo(requestId));
            Assert.That(actual.AttachmentId, Is.EqualTo(attachmentId));
            Assert.That(actual.IsSuccess, Is.False);
            Assert.That(actual.Page, Is.Null);
            Assert.That(actual.ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetExited));
        });
    }

    [TestCase("null", "\"fcacb3eb-3762-4ef1-bb72-12599823deef\"")]
    [TestCase("\"read-1\"", "null")]
    [TestCase("\"read-1\"", "\"00000000-0000-0000-0000-000000000000\"")]
    [TestCase("\"read-1\"", "\"+e0309aa-80d1-4ad1-a1d9-658e4219ef21\"")]
    [TestCase("\"读\"", "\"fcacb3eb-3762-4ef1-bb72-12599823deef\"")]
    public void SuccessRequiresValidCorrelation(string requestId, string attachmentId)
        => Reject(Envelope(Page(), requestId: requestId, attachmentId: attachmentId));

    [TestCase("2.0", "true", "null", "null")]
    [TestCase("1.0", "true", "null", "{\"code\":\"TIMEOUT\"}")]
    [TestCase("1.0", "true", "{\"items\":[],\"nextCursor\":null,\"capturedUtc\":\"2026-11-29T09:00:00Z\",\"partial\":false}", "{\"code\":\"TIMEOUT\"}")]
    [TestCase("1.0", "false", "null", "null")]
    [TestCase("1.0", "false", "null", "{\"code\":\"TIMEOUT\",\"message\":\"private data\"}")]
    [TestCase("1.0", "false", "null", "{\"code\":\"custom target text\"}")]
    [TestCase("1.0", "\"false\"", "null", "{\"code\":\"TIMEOUT\"}")]
    public void RejectsBadVersionMixedStatesAndUnrecognizedErrors(string schema, string ok, string data, string error)
        => Reject(Envelope(data, ok, error, schema));

    [TestCase("{\"items\":[],\"items\":[],\"nextCursor\":null,\"capturedUtc\":\"2026-11-29T09:00:00Z\",\"partial\":false}")]
    [TestCase("{\"items\":[],\"cursor\":null,\"capturedUtc\":\"2026-11-29T09:00:00Z\",\"partial\":false}")]
    public void RejectsUnknownAndDuplicatePageMembers(string data)
        => Reject(Envelope(data));

    [TestCase("2026-11-29T09:00:00+00:00")]
    [TestCase("2026-11-29T09:00:00.12345678Z")]
    [TestCase("2026-02-29T09:00:00Z")]
    public void RejectsNoncanonicalCapturedUtc(string value)
        => Reject(Envelope(Page(capturedUtc: value)));

    [Test]
    public void EnforcesFrameAndItemBounds()
    {
        var valid = Envelope(Page());
        var frame = new byte[VisualTreeResponseCodec.MaxFrameBytes];
        for (var index = 0; index < frame.Length; ++index)
        {
            frame[index] = (byte)' ';
        }

        var prefix = Encoding.UTF8.GetBytes(valid);
        Array.Copy(prefix, frame, prefix.Length);
        Assert.That(Decode(frame).IsSuccess, Is.True);
        Reject(new byte[VisualTreeResponseCodec.MaxFrameBytes + 1]);
        Reject(Envelope(Page(string.Join(",", Enumerable.Repeat(Node, IpcRequestCodec.MaxTreePageSize + 1)))));
    }

    [Test]
    public void RejectsOversizedMetadataAndInvalidWireMembers()
    {
        Reject(Envelope(Page(CreateNode(type: new string('a', 257)))));
        Reject(Envelope(Page(CreateNode(handle: new string('a', 129)))));
        Reject(Envelope(Page(CreateNode(handle: "invalid token"))));
        Reject(Envelope(Page(CreateNode(details: "\"childCount\":-1,\"hasMoreChildren\":true"))));
        Reject(Envelope(Page(CreateNode(details: "\"childCount\":2,\"unknown\":true"))));
        Reject(Envelope(Page(CreateNode(name: "\\uD800"))));
        Reject(Envelope(Page(nextCursor: "\"" + new string('a', 257) + "\"")));
    }

    [Test]
    public void RejectsDuplicateOrUnknownEnvelopeMembers()
    {
        var valid = Envelope(Page());
        Reject(valid.Insert(1, "\"data\":null,"));
        Reject(valid.Insert(1, "\"extra\":null,"));
        Reject(valid.Insert(1, "\"\\u0064ata\":null,"));
    }

    [Test]
    public void EncoderRejectsInvalidResponseBeforeWriting()
    {
        var empty = new VisualTreePage(Array.Empty<VisualTreeNode>(), null, DateTimeOffset.UtcNow, false);
        Assert.Multiple(() =>
        {
            Assert.That(() => VisualTreeResponseCodec.Encode(VisualTreeReadResult.Success("read-1", Guid.Empty, empty)), Throws.ArgumentException);
            Assert.That(() => VisualTreeResponseCodec.Encode(VisualTreeReadResult.Failure(null, Guid.Empty, "raw target text")), Throws.ArgumentException);
        });
    }

    private static VisualTreeReadResult Decode(byte[] bytes)
    {
        Assert.That(VisualTreeResponseCodec.TryDecode(bytes, out var result), Is.True);
        return result!;
    }

    private static void Reject(string json) => Reject(Encoding.UTF8.GetBytes(json));

    private static void Reject(byte[] bytes)
    {
        Assert.Multiple(() =>
        {
            Assert.That(VisualTreeResponseCodec.TryDecode(bytes, out var result), Is.False);
            Assert.That(result, Is.Null);
        });
    }

    private static string Envelope(
        string data,
        string ok = "true",
        string error = "null",
        string schema = "1.0",
        string requestId = "\"read-1\"",
        string attachmentId = "\"" + Attachment + "\"")
        => $"{{\"schemaVersion\":\"{schema}\",\"requestId\":{requestId},\"attachmentId\":{attachmentId},\"ok\":{ok},\"data\":{data},\"error\":{error}}}";

    private static string Page(string items = Node, string capturedUtc = CapturedUtc, string nextCursor = "null")
        => $"{{\"items\":[{items}],\"nextCursor\":{nextCursor},\"capturedUtc\":\"{capturedUtc}\",\"partial\":false}}";

    private static string CreateNode(
        string handle = "node_2",
        string type = "Fixture.Label",
        string name = "标签",
        string details = "\"childCount\":2,\"hasMoreChildren\":true")
        => $"{{\"handle\":\"{handle}\",\"parentHandle\":\"root-1\",\"type\":\"{type}\",\"name\":\"{name}\",{details}}}";
}
