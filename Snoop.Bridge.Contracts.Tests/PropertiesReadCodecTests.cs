namespace Snoop.Bridge.Contracts.Tests;

using System;
using System.Linq;
using System.Text;
using NUnit.Framework;

[TestFixture]
public sealed class PropertiesReadCodecTests
{
    private const string Attachment = "fcacb3eb-3762-4ef1-bb72-12599823deef";
    private static readonly Guid AttachmentId = Guid.Parse(Attachment);
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public void RequestRoundTripsAndUsesDefaultsWhenOptionsAreOmitted()
    {
        var explicitRequest = new PropertiesReadRequest("read-1", AttachmentId, Now.AddSeconds(1), "known_1", "Width", 32);
        var frame = PropertiesReadRequestCodec.Encode(explicitRequest);
        Assert.That(PropertiesReadRequestCodec.IsPropertiesOperation(frame), Is.True);
        Assert.That(ElementInspectRequestCodec.IsInspectOperation(frame), Is.False);
        Assert.That(PropertiesReadRequestCodec.TryDecode(frame, AttachmentId, Now, out var explicitResult, out var error), Is.True);
        Assert.That(PropertiesReadRequestCodec.TryDecode(Request(), AttachmentId, Now, out var defaultResult, out _), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(error, Is.Null);
            Assert.That(explicitResult!.DeadlineUtc, Is.EqualTo(Now.AddSeconds(1)));
            Assert.That(explicitResult.ElementHandle, Is.EqualTo("known_1"));
            Assert.That(explicitResult.Filter, Is.EqualTo("Width"));
            Assert.That(explicitResult.PageSize, Is.EqualTo(32));
            Assert.That(defaultResult!.Filter, Is.Null);
            Assert.That(defaultResult.PageSize, Is.EqualTo(PropertiesReadRequestCodec.DefaultPageSize));
        });
    }

    [TestCase(",\"pageSize\":0")]
    [TestCase(",\"pageSize\":33")]
    [TestCase(",\"pageSize\":1.0")]
    [TestCase(",\"pageSize\":1e0")]
    [TestCase(",\"pageSize\":null")]
    [TestCase(",\"filter\":\"\"")]
    [TestCase(",\"filter\":\"Foo-Bar\"")]
    [TestCase(",\"filter\":\"中文\"")]
    [TestCase(",\"filter\":\"a\",\"fi\\u006cter\":\"b\"")]
    [TestCase(",\"property\":\"Password\"")]
    public void RejectsMalformedOptionsAndUnexpectedFields(string extra)
    {
        Assert.That(PropertiesReadRequestCodec.TryDecode(Request(extra), AttachmentId, Now, out var request, out var error), Is.False);
        Assert.That(request, Is.Null);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.InvalidValue));
    }

    [Test]
    public void EnforcesVersionDeadlineAndAttachment()
    {
        Assert.That(PropertiesReadRequestCodec.TryDecode(Request(version: "2.0"), AttachmentId, Now, out _, out var error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.NotSupported));
        Assert.That(PropertiesReadRequestCodec.TryDecode(Request(), AttachmentId, Now.AddSeconds(1), out _, out error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.Timeout));
        Assert.That(PropertiesReadRequestCodec.TryDecode(Request(), Guid.NewGuid(), Now, out _, out error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.StaleHandle));
        Assert.That(() => PropertiesReadRequestCodec.Encode(new PropertiesReadRequest(
            "read-1", AttachmentId, Now.AddSeconds(1), "known_1", new string('a', 65))), Throws.ArgumentException);
    }

    [Test]
    public void ResponseRoundTripsOnlyTheExpectedRowMetadata()
    {
        var page = new PropertiesReadPage("known_1", new[]
        {
            new PropertyReadItem("ActualWidth", 73.25, "Local", false, false),
            new PropertyReadItem("IsEnabled", true, "Inherited", true, true),
            new PropertyReadItem("Visibility", "Visible", "Default", true, false),
            new PropertyReadItem("Width", null, "Default", true, false),
        }, partial: true);
        var frame = PropertiesReadResponseCodec.Encode(PropertiesReadResult.Success("read-1", AttachmentId, page));
        Assert.That(PropertiesReadResponseCodec.TryDecode(frame, out var response), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(response!.RequestId, Is.EqualTo("read-1"));
            Assert.That(response.AttachmentId, Is.EqualTo(AttachmentId));
            Assert.That(response.ErrorCode, Is.Null);
            Assert.That(response.Page!.ElementHandle, Is.EqualTo("known_1"));
            Assert.That(response.Page.Partial, Is.True);
            Assert.That(response.Page.Items.Select(row => row.Name), Is.EqualTo(new[] { "ActualWidth", "IsEnabled", "Visibility", "Width" }));
            Assert.That(response.Page.Items.Select(row => row.Value), Is.EqualTo(new object?[] { 73.25, true, "Visible", null }));
            Assert.That(response.Page.Items[1].ValueSource, Is.EqualTo("Inherited"));
            Assert.That(response.Page.Items[0].IsWritable, Is.False);
            Assert.That(response.Page.Items[1].IsDataBound, Is.True);
        });
    }

    [TestCase("Password", "\"private text\"", "Local", "")]
    [TestCase("Visibility", "\"private text\"", "Local", "")]
    [TestCase("Width", "\"12\"", "Local", "")]
    [TestCase("Width", "1e999", "Local", "")]
    [TestCase("Width", "{\"value\":12}", "Local", "")]
    [TestCase("IsEnabled", "1", "Default", "")]
    [TestCase("IsEnabled", "true", "private source", "")]
    [TestCase("IsEnabled", "true", "Local", ",\"path\":\"private binding path\"")]
    [TestCase("IsEnabled", "true", "Local", ",\"name\":\"Width\"")]
    public void RejectsUnapprovedPropertyData(string name, string value, string source, string extra)
        => RejectResponse(Response(Row(name, value, source, extra)));

    [TestCase("IsEnabled")]
    [TestCase("Visibility")]
    public void RoundTripsUnavailableValuesForKnownScalarProperties(string name)
    {
        Assert.That(PropertiesReadResponseCodec.TryDecode(Response(Row(name, "null")), out var response), Is.True);
        Assert.That(response!.Page!.Items[0].Value, Is.Null);
    }

    [Test]
    public void RejectsOutOfOrderDuplicateAndOversizedRows()
    {
        var width = Row("Width", "12");
        var visibility = Row("Visibility", "\"Visible\"");
        RejectResponse(Response(width + "," + visibility));
        RejectResponse(Response(width + "," + width));
        RejectResponse(Response(string.Join(",", Enumerable.Repeat(width, 33))));
    }

    [Test]
    public void EncoderRejectsUnsafeRowsBeforeWriting()
    {
        var page = new PropertiesReadPage("known_1",
            new[] { new PropertyReadItem("Width", double.PositiveInfinity, "Default", true, false) }, partial: false);
        Assert.That(() => PropertiesReadResponseCodec.Encode(PropertiesReadResult.Success("read-1", AttachmentId, page)),
            Throws.ArgumentException);
    }

    [Test]
    public void FailureRoundTripsTheSharedErrorEnvelope()
    {
        var frame = PropertiesReadResponseCodec.Encode(PropertiesReadResult.Failure(null, Guid.Empty, BridgeErrorCodes.NotSupported));
        Assert.That(PropertiesReadResponseCodec.TryDecode(frame, out var response), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(response!.RequestId, Is.Null);
            Assert.That(response.AttachmentId, Is.EqualTo(Guid.Empty));
            Assert.That(response.Page, Is.Null);
            Assert.That(response.ErrorCode, Is.EqualTo(BridgeErrorCodes.NotSupported));
        });
    }

    private static void RejectResponse(byte[] frame)
    {
        Assert.That(PropertiesReadResponseCodec.TryDecode(frame, out var response), Is.False);
        Assert.That(response, Is.Null);
    }

    private static byte[] Request(string extra = "", string version = "1.0")
        => Encoding.UTF8.GetBytes($"{{\"protocolVersion\":\"{version}\",\"requestId\":\"read-1\",\"attachmentId\":\"{Attachment}\",\"operation\":\"get_properties\",\"deadlineUtc\":\"2026-11-29T09:00:01Z\",\"payload\":{{\"elementHandle\":\"known_1\"{extra}}}}}");

    private static string Row(string name, string value, string source = "Local", string extra = "")
        => $"{{\"name\":\"{name}\",\"value\":{value},\"valueSource\":\"{source}\",\"isWritable\":true,\"isDataBound\":false{extra}}}";

    private static byte[] Response(string rows)
        => Encoding.UTF8.GetBytes($"{{\"schemaVersion\":\"1.0\",\"requestId\":\"read-1\",\"attachmentId\":\"{Attachment}\",\"ok\":true,\"data\":{{\"elementHandle\":\"known_1\",\"items\":[{rows}],\"partial\":false}},\"error\":null}}");
}
