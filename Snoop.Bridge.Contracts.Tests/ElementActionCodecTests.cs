namespace Snoop.Bridge.Contracts.Tests;

using System;
using System.Text;
using NUnit.Framework;

[TestFixture]
public sealed class ElementActionCodecTests
{
    private static readonly Guid Attachment = Guid.Parse("88abe9a1-e3b1-4923-aee1-a43167111517");
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [TestCase(true, "prepare_element_action")]
    [TestCase(false, "invoke_element")]
    public void RequestRoundTripsWithTheFixedAction(bool prepareOnly, string operation)
    {
        var bytes = ElementActionRequestCodec.Encode(new ElementActionRequest("request-1", Attachment,
            Now.AddSeconds(5), "root-1", prepareOnly));
        Assert.That(Encoding.UTF8.GetString(bytes), Does.Contain($"\"operation\":\"{operation}\""));
        Assert.That(Encoding.UTF8.GetString(bytes), Does.Contain("\"action\":\"scroll_into_view\""));
        Assert.That(ElementActionRequestCodec.IsActionOperation(bytes), Is.True);
        Assert.That(ElementActionRequestCodec.TryDecode(bytes, Attachment, Now, out var request, out var error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(request!.RequestId, Is.EqualTo("request-1"));
        Assert.That(request.AttachmentId, Is.EqualTo(Attachment));
        Assert.That(request.DeadlineUtc, Is.EqualTo(Now.AddSeconds(5)));
        Assert.That(request.ElementHandle, Is.EqualTo("root-1"));
        Assert.That(request.PrepareOnly, Is.EqualTo(prepareOnly));
    }

    [TestCase("\"action\":\"click\"")]
    [TestCase("\"action\":\"scroll_into_view\",\"method\":\"Click\"")]
    public void RequestRejectsNonWhitelistedPayloads(string payload)
    {
        var json = Encoding.UTF8.GetString(ElementActionRequestCodec.Encode(
            new ElementActionRequest("request-1", Attachment, Now.AddSeconds(5), "root-1", prepareOnly: false)));
        var invalidFrame = ReplaceToken(json, "\"action\":\"scroll_into_view\"", payload);
        Assert.That(ElementActionRequestCodec.TryDecode(invalidFrame, Attachment, Now, out _, out var error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.InvalidValue));
    }

    [Test]
    public void RequestRejectsAnUnrelatedAttachmentAndExpiredDeadline()
    {
        var bytes = ElementActionRequestCodec.Encode(new ElementActionRequest("request-1", Attachment,
            Now.AddSeconds(5), "root-1", prepareOnly: false));
        Assert.That(ElementActionRequestCodec.TryDecode(bytes, Guid.NewGuid(), Now, out _, out var error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.StaleHandle));
        Assert.That(ElementActionRequestCodec.TryDecode(bytes, Attachment, Now.AddSeconds(5), out _, out error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.Timeout));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ResponseRoundTripsPreparationAndDispatch(bool dispatched)
    {
        var success = ElementActionResult.Success("request-1", Attachment, "root-1", dispatched);
        Assert.That(ElementActionResponseCodec.TryDecode(ElementActionResponseCodec.Encode(success), out var decoded), Is.True);
        Assert.That(decoded!.RequestId, Is.EqualTo("request-1"));
        Assert.That(decoded.AttachmentId, Is.EqualTo(Attachment));
        Assert.That(decoded.ElementHandle, Is.EqualTo("root-1"));
        Assert.That(decoded.Dispatched, Is.EqualTo(dispatched));
        Assert.That(decoded.ErrorCode, Is.Null);
    }

    [Test]
    public void FailureDoesNotClaimDispatchAndSuccessRejectsAnExtraField()
    {
        var failure = ElementActionResult.Failure("request-1", Attachment, BridgeErrorCodes.TargetChanged);
        Assert.That(ElementActionResponseCodec.TryDecode(ElementActionResponseCodec.Encode(failure), out var decoded), Is.True);
        Assert.That(decoded!.ElementHandle, Is.Null);
        Assert.That(decoded.Dispatched, Is.False);
        Assert.That(decoded.ErrorCode, Is.EqualTo(BridgeErrorCodes.TargetChanged));

        var bytes = ElementActionResponseCodec.Encode(ElementActionResult.Success("request-1", Attachment, "root-1", true));
        var invalidFrame = ReplaceToken(Encoding.UTF8.GetString(bytes), "\"dispatched\":true", "\"dispatched\":true,\"visible\":true");
        Assert.That(ElementActionResponseCodec.TryDecode(invalidFrame, out _), Is.False);
    }

    private static byte[] ReplaceToken(string json, string token, string replacement)
    {
        var index = json.IndexOf(token, StringComparison.Ordinal);
        Assert.That(index, Is.GreaterThanOrEqualTo(0));
        return Encoding.UTF8.GetBytes(json.Substring(0, index) + replacement + json.Substring(index + token.Length));
    }
}
