namespace Snoop.Bridge.Contracts.Tests;

using System;
using System.Text;
using NUnit.Framework;

[TestFixture]
public sealed class ButtonContentCodecTests
{
    private static readonly Guid Attachment = Guid.Parse("88abe9a1-e3b1-4923-aee1-a43167111517");
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [TestCase(null, ButtonContentRequestCodec.PrepareOperation)]
    [TestCase("", ButtonContentRequestCodec.ApplyOperation)]
    [TestCase("保存", ButtonContentRequestCodec.ApplyOperation)]
    public void RequestRoundTripsWithDistinctOperations(string? expectedBefore, string operation)
    {
        var bytes = ButtonContentRequestCodec.Encode(
            new ButtonContentRequest("req-1", Attachment, Now.AddSeconds(5), "button1", "已保存", expectedBefore));

        Assert.That(Encoding.UTF8.GetString(bytes), Does.Contain(operation));
        Assert.That(ButtonContentRequestCodec.IsContentOperation(bytes), Is.True);
        Assert.That(ButtonContentRequestCodec.TryDecode(bytes, Attachment, Now, out var request, out var error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(request!.ExpectedBefore, Is.EqualTo(expectedBefore));
        Assert.That(request.NewContent, Is.EqualTo("已保存"));
        Assert.That(request.ElementHandle, Is.EqualTo("button1"));
    }

    [Test]
    public void ApplyRequiresAnExactExpectedValueAndScope()
    {
        var prepared = ButtonContentRequestCodec.Encode(new ButtonContentRequest("req-2", Attachment, Now.AddSeconds(5), "b", "Saved"));
        var prepareJson = Encoding.UTF8.GetString(prepared);
        var operationIndex = prepareJson.IndexOf(ButtonContentRequestCodec.PrepareOperation, StringComparison.Ordinal);
        var applyWithoutSnapshot = Encoding.UTF8.GetBytes(prepareJson.Substring(0, operationIndex) + ButtonContentRequestCodec.ApplyOperation
            + prepareJson.Substring(operationIndex + ButtonContentRequestCodec.PrepareOperation.Length));
        Assert.That(ButtonContentRequestCodec.TryDecode(applyWithoutSnapshot, Attachment, Now, out _, out var error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.InvalidValue));

        var applied = ButtonContentRequestCodec.Encode(new ButtonContentRequest("req-2", Attachment, Now.AddSeconds(5), "b", "Saved", "Save"));
        Assert.That(ButtonContentRequestCodec.TryDecode(applied, Guid.NewGuid(), Now, out _, out error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.StaleHandle));
        Assert.That(ButtonContentRequestCodec.TryDecode(applied, Attachment, Now.AddSeconds(6), out _, out error), Is.False);
        Assert.That(error, Is.EqualTo(BridgeErrorCodes.Timeout));
    }

    [Test]
    public void RejectOversizedLiteralAndInconsistentSuccess()
    {
        var overlong = new string('x', ButtonContentRequestCodec.MaximumContentLength + 1);
        var invalid = new ButtonContentRequest("req", Attachment, Now.AddSeconds(5), "button", overlong);
        Assert.Throws<ArgumentException>(() => ButtonContentRequestCodec.Encode(invalid));

        var inconsistent = ButtonContentResult.Success("req", Attachment, new ButtonContentChange("button", "Save", "Save", canUndo: true));
        Assert.Throws<ArgumentException>(() => ButtonContentResponseCodec.Encode(inconsistent));
    }

    [TestCase("Save", false)]
    [TestCase("Saved", true)]
    public void CorrelatedResultDistinguishesSnapshotFromReversibleEdit(string after, bool canUndo)
    {
        var change = new ButtonContentChange("button", "Save", after, canUndo);
        var bytes = ButtonContentResponseCodec.Encode(ButtonContentResult.Success("req-3", Attachment, change));
        Assert.That(ButtonContentResponseCodec.TryDecode(bytes, out var decoded), Is.True);
        Assert.That(decoded!.RequestId, Is.EqualTo("req-3"));
        Assert.That(decoded.AttachmentId, Is.EqualTo(Attachment));
        Assert.That(decoded.Change!.Before, Is.EqualTo("Save"));
        Assert.That(decoded.Change.After, Is.EqualTo(after));
        Assert.That(decoded.Change.CanUndo, Is.EqualTo(canUndo));
    }

    [TestCase(BridgeErrorCodes.ReadOnlyProperty)]
    [TestCase(BridgeErrorCodes.TargetChanged)]
    public void ScopedRefusalHasNoButtonContent(string errorCode)
    {
        var bytes = ButtonContentResponseCodec.Encode(ButtonContentResult.Failure("req-4", Attachment, errorCode));
        Assert.That(ButtonContentResponseCodec.TryDecode(bytes, out var decoded), Is.True);
        Assert.That(decoded!.Change, Is.Null);
        Assert.That(decoded.ErrorCode, Is.EqualTo(errorCode));
        Assert.That(decoded.AttachmentId, Is.EqualTo(Attachment));
    }
}
