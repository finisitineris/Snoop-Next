namespace Snoop.Bridge.Transport.Tests;

using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

[TestFixture]
public sealed class BridgeSessionTransportTests
{
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(15);

    [Test]
    public async Task BootstrapSharesTheKeyAndZeroesItWhenTheHostClosesTheLease()
    {
        var process = BridgeProcessIdentity.Current;
        var attachmentId = Guid.NewGuid();
        var key = NewKey();
        using var limit = new CancellationTokenSource(TestLimit);
        using var bootstrap = new BridgeBootstrapServer(attachmentId, process);
        var accepting = bootstrap.AcceptAsync(key, limit.Token);
        using var target = await BridgeBootstrapConnection.ConnectAsync(attachmentId, process, limit.Token);
        using var host = await accepting;
        Assert.That(target.SessionKey.SequenceEqual(key), Is.True, "The verified target must receive the host's key.");

        var receivedKey = target.SessionKey;
        var lease = target.WaitForCloseAsync(limit.Token);
        Assert.That(lease.IsCompleted, Is.False);
        host.Dispose();
        await WaitForCompletionAsync(lease);

        Assert.That(receivedKey.All(value => value == 0), Is.True, "The received key buffer should be cleared on EOF.");
    }

    [Test]
    public async Task BootstrapRejectsAGenerationMismatchBeforeSendingTheKey()
    {
        var process = BridgeProcessIdentity.Current;
        var wrong = new BridgeProcessIdentity(process.ProcessId, process.CreationTime + 1);
        var attachmentId = Guid.NewGuid();
        using var limit = new CancellationTokenSource(TestLimit);
        using var bootstrap = new BridgeBootstrapServer(attachmentId, wrong);
        var accepting = bootstrap.AcceptAsync(NewKey(), limit.Token);

        try
        {
            var wrongPeer = BridgeBootstrapConnection.ConnectAsync(attachmentId, process, limit.Token);
            Assert.That(await ReadFailureAsync(wrongPeer), Is.InstanceOf<IOException>());
            Assert.That(accepting.IsCompleted, Is.False, "No lease may be created for the wrong process generation.");
        }
        finally
        {
            limit.Cancel();
            Assert.That(await ReadFailureAsync(accepting), Is.InstanceOf<OperationCanceledException>());
        }
    }

    [Test]
    public async Task ProbeRearmsTheOriginalPipeAfterRejectedAndStalledExchanges()
    {
        var process = BridgeProcessIdentity.Current;
        var wrong = new BridgeProcessIdentity(process.ProcessId, process.CreationTime + 1);
        var pipeName = BridgeBootstrapConnection.GetProbePipeName(Guid.NewGuid());
        var key = NewKey();
        using var limit = new CancellationTokenSource(TestLimit);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        using var probe = new BridgePipeServer(pipeName, key);
        var calls = 0;
        var serving = probe.ServeAsync((frame, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(frame);
        }, process, lifetime.Token);

        try
        {
            var wrongPeer = BridgePipeClient.SendAsync(pipeName, key, new byte[] { 7 }, wrong, limit.Token);
            Assert.That(await ReadFailureAsync(wrongPeer), Is.InstanceOf<IOException>());
            using (var stalled = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification))
            {
                await stalled.ConnectAsync(limit.Token);
                await WaitForPeerDisconnectAsync(stalled);
            }

            var first = await BridgePipeClient.SendAsync(pipeName, key, new byte[] { 8 }, process, limit.Token);
            Assert.That(first, Is.EqualTo(new byte[] { 8 }));
            Assert.Throws<IOException>(() =>
            {
                using var duplicate = new BridgePipeServer(pipeName, key);
            });
            var second = await BridgePipeClient.SendAsync(pipeName, key, new byte[] { 9 }, process, limit.Token);
            Assert.That(second, Is.EqualTo(new byte[] { 9 }));
            Assert.That(calls, Is.EqualTo(2));
        }
        finally
        {
            lifetime.Cancel();
            Assert.That(await ReadFailureAsync(serving), Is.InstanceOf<OperationCanceledException>());
        }
    }

    private static async Task WaitForPeerDisconnectAsync(PipeStream pipe)
    {
        var reading = pipe.ReadAsync(new byte[1], 0, 1);
        try
        {
            await WaitForCompletionAsync(reading);
            Assert.That(await reading, Is.Zero, "An incomplete exchange should end without a response.");
        }
        catch (IOException)
        {
            // Windows can return broken pipe instead of reporting EOF.
        }
    }

    private static async Task WaitForCompletionAsync(Task operation)
    {
        Assert.That(await Task.WhenAny(operation, Task.Delay(TestLimit)), Is.SameAs(operation));
        await operation;
    }

    private static async Task<Exception> ReadFailureAsync(Task operation)
    {
        Assert.That(await Task.WhenAny(operation, Task.Delay(TestLimit)), Is.SameAs(operation));
        try
        {
            await operation;
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new AssertionException("The bridge operation unexpectedly succeeded.");
    }

    private static byte[] NewKey()
    {
        var key = new byte[32];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(key);
        return key;
    }
}
