namespace Snoop.Bridge.Transport.Tests;

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using NUnit.Framework;
using Snoop.Bridge.Contracts;
using Snoop.Bridge.Probe;
using Snoop.Bridge.Probe.Tests;

[TestFixture]
public sealed class BridgePipeTests
{
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(10);

    [Test]
    public async Task MatchingSessionKeysPermitOneRequestAndResponse()
    {
        var pipeName = NewPipeName();
        var key = NewKey();
        var request = new byte[] { 1, 2, 3 };
        var response = new byte[] { 8, 9 };
        using var timeout = new CancellationTokenSource(TestLimit);
        using var server = new BridgePipeServer(pipeName, key);
        var handlerCalls = 0;
        var serving = server.ServeOnceAsync((received, _) =>
        {
            Assert.That(received, Is.EqualTo(request));
            Interlocked.Increment(ref handlerCalls);
            return Task.FromResult(response);
        }, timeout.Token);

        var actual = await BridgePipeClient.SendAsync(pipeName, key, request, timeout.Token);
        await serving;

        Assert.Multiple(() =>
        {
            Assert.That(actual, Is.EqualTo(response));
            Assert.That(handlerCalls, Is.EqualTo(1));
        });

        Assert.ThrowsAsync<InvalidOperationException>(
            () => server.ServeOnceAsync((_, _) => Task.FromResult(response), timeout.Token));
    }

    [Test]
    public async Task SecondServerCannotClaimAnActivePipeName()
    {
        var pipeName = NewPipeName();
        var key = NewKey();
        using var timeout = new CancellationTokenSource(TestLimit);
        using var server = new BridgePipeServer(pipeName, key);
        var serving = server.ServeOnceAsync((frame, _) => Task.FromResult(frame), timeout.Token);

        Assert.Throws<IOException>(() =>
        {
            using var duplicate = new BridgePipeServer(pipeName, key);
        });

        var request = new byte[] { 2 };
        var reply = await BridgePipeClient.SendAsync(pipeName, key, request, timeout.Token);
        await serving;
        Assert.That(reply, Is.EqualTo(request));
    }

    [Test]
    public async Task AuthenticatedRequestReadsARealVisualTree()
    {
        using var dispatcher = new DispatcherThread();
        var root = dispatcher.Invoke(() => new Border
        {
            Name = "FixtureRoot",
            Child = new Border { Name = "FixtureChild" },
        });
        var attachment = Guid.NewGuid();
        using var probe = dispatcher.Invoke(() => new VisualTreeProbe(attachment, root));
        var request = IpcRequestCodec.Encode(
            new VisualTreeReadRequest("pipe-tree", attachment, DateTimeOffset.UtcNow.AddSeconds(30), 1, 2));
        var key = NewKey();
        var pipeName = NewPipeName();
        using var timeout = new CancellationTokenSource(TestLimit);
        using var server = new BridgePipeServer(pipeName, key);
        var serving = server.ServeOnceAsync(async (frame, stop) =>
            VisualTreeResponseCodec.Encode(await probe.ReadAsync(frame, stop)), timeout.Token);

        var response = await BridgePipeClient.SendAsync(pipeName, key, request, timeout.Token);
        await serving;
        GC.KeepAlive(root);

        Assert.That(VisualTreeResponseCodec.TryDecode(response, out var decoded), Is.True);
        Assert.That(decoded, Is.Not.Null);
        var result = decoded!;
        var page = result.Page!;
        Assert.That(page, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.RequestId, Is.EqualTo("pipe-tree"));
            Assert.That(result.AttachmentId, Is.EqualTo(attachment));
            Assert.That(page.Items, Has.Count.EqualTo(2));
            Assert.That(page.Items[0].Name, Is.EqualTo("FixtureRoot"));
            Assert.That(page.Items[1].Name, Is.EqualTo("FixtureChild"));
            Assert.That(page.Items[1].ParentHandle, Is.EqualTo(page.Items[0].Handle));
            Assert.That(page.NextCursor, Is.Null);
        });
    }

    [Test]
    public async Task ClientRejectsServerWithDifferentSessionKey()
    {
        var pipeName = NewPipeName();
        var correctKey = NewKey();
        var unexpectedKey = (byte[])correctKey.Clone();
        unexpectedKey[0] ^= 1;
        using var timeout = new CancellationTokenSource(TestLimit);
        using var server = new BridgePipeServer(pipeName, correctKey);
        var handlerCalls = 0;
        var serving = server.ServeOnceAsync((frame, _) =>
        {
            Interlocked.Increment(ref handlerCalls);
            return Task.FromResult(frame);
        }, timeout.Token);
        var sending = BridgePipeClient.SendAsync(pipeName, unexpectedKey, new byte[] { 1 }, timeout.Token);

        Assert.That(await ReadFailureAsync(sending), Is.TypeOf<InvalidDataException>().Or.InstanceOf<IOException>());
        Assert.That(await ReadFailureAsync(serving), Is.TypeOf<InvalidDataException>().Or.InstanceOf<IOException>());
        Assert.That(handlerCalls, Is.Zero);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ServerRejectsBadWireVersionOrClientProofBeforeInvokingHandler(bool supportedVersion)
    {
        var pipeName = NewPipeName();
        var key = NewKey();
        using var timeout = new CancellationTokenSource(TestLimit);
        using var server = new BridgePipeServer(pipeName, key);
        var handlerCalls = 0;
        var serving = server.ServeOnceAsync((frame, _) =>
        {
            Interlocked.Increment(ref handlerCalls);
            return Task.FromResult(frame);
        }, timeout.Token);

        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await WaitForAsync(client.ConnectAsync(timeout.Token));
        // Exercise only our own endpoint with a deliberately invalid version or proof.
        var hello = CreateHello(supportedVersion ? (byte)1 : (byte)255);
        await WaitForAsync(client.WriteAsync(hello, 0, hello.Length, timeout.Token));
        if (supportedVersion)
        {
            await WaitForAsync(ReadExactAsync(client, new byte[64], timeout.Token));
            var invalidProof = new byte[32];
            await WaitForAsync(client.WriteAsync(invalidProof, 0, invalidProof.Length, timeout.Token));
        }

        Assert.That(await ReadFailureAsync(serving), Is.TypeOf<InvalidDataException>().Or.InstanceOf<IOException>());
        Assert.That(handlerCalls, Is.Zero);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RequestFrameRequiresAValidTagAfterAuthentication(bool validTag)
    {
        var pipeName = NewPipeName();
        var key = NewKey();
        using var timeout = new CancellationTokenSource(TestLimit);
        using var server = new BridgePipeServer(pipeName, key);
        var handlerCalls = 0;
        var serving = server.ServeOnceAsync((frame, _) =>
        {
            Interlocked.Increment(ref handlerCalls);
            return Task.FromResult(frame);
        }, timeout.Token);

        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await WaitForAsync(client.ConnectAsync(timeout.Token));
        var hello = CreateHello(1);
        await WaitForAsync(client.WriteAsync(hello, 0, hello.Length, timeout.Token));
        var challenge = new byte[64];
        await WaitForAsync(ReadExactAsync(client, challenge, timeout.Token));
        using var currentProcess = Process.GetCurrentProcess();
        var pid = BitConverter.GetBytes(currentProcess.Id);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(pid);
        }

        var transcript = new byte[76];
        Buffer.BlockCopy(hello, 0, transcript, 0, 4);
        Buffer.BlockCopy(pid, 0, transcript, 4, 4);
        Buffer.BlockCopy(pid, 0, transcript, 8, 4);
        Buffer.BlockCopy(hello, 4, transcript, 12, 32);
        Buffer.BlockCopy(challenge, 0, transcript, 44, 32);
        var clientProof = Proof(key, transcript, 2);
        await WaitForAsync(client.WriteAsync(clientProof, 0, clientProof.Length, timeout.Token));

        const byte payload = 7;
        var frame = new byte[37];
        frame[3] = 1;
        frame[4] = payload;
        var tag = Proof(key, transcript, 3, payload);
        if (!validTag)
        {
            tag[0] ^= 1;
        }

        Buffer.BlockCopy(tag, 0, frame, 5, tag.Length);
        await WaitForAsync(client.WriteAsync(frame, 0, frame.Length, timeout.Token));

        if (validTag)
        {
            var reply = new byte[frame.Length];
            await WaitForAsync(ReadExactAsync(client, reply, timeout.Token));
            Assert.That(reply[4], Is.EqualTo(payload));
            await WaitForAsync(client.WriteAsync(new byte[] { 0xa5 }, 0, 1, timeout.Token));
            await serving;
            Assert.That(handlerCalls, Is.EqualTo(1));
        }
        else
        {
            Assert.That(await ReadFailureAsync(serving), Is.TypeOf<InvalidDataException>().Or.InstanceOf<IOException>());
            Assert.That(handlerCalls, Is.Zero);
        }
    }

    [Test]
    public async Task ClientDisconnectCancelsAnActiveHandlerBeforeTheServerDeadline()
    {
        var pipeName = NewPipeName();
        var key = NewKey();
        using var timeout = new CancellationTokenSource(TestLimit);
        using var clientStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var server = new BridgePipeServer(pipeName, key);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serving = server.ServeOnceAsync(async (_, stop) =>
        {
            entered.TrySetResult(true);
            try
            {
                await Task.Delay(Timeout.Infinite, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                cancelled.TrySetResult(true);
                throw;
            }

            return new byte[] { 1 };
        }, timeout.Token);
        var sending = BridgePipeClient.SendAsync(pipeName, key, new byte[] { 1 }, clientStop.Token);

        try
        {
            await WaitForAsync(entered.Task);
            clientStop.Cancel();

            Assert.That(await ReadFailureAsync(sending), Is.InstanceOf<OperationCanceledException>().Or.InstanceOf<IOException>());
            await WaitForAsync(cancelled.Task);
            Assert.That(timeout.IsCancellationRequested, Is.False, "The disconnected peer must stop the handler before the server deadline.");
            Assert.That(await ReadFailureAsync(serving),
                Is.InstanceOf<OperationCanceledException>().Or.TypeOf<InvalidDataException>().Or.InstanceOf<IOException>());
        }
        finally
        {
            clientStop.Cancel();
            timeout.Cancel();
        }
    }

    [TestCase(0)]
    [TestCase(IpcRequestCodec.MaxFrameBytes + 1)]
    public void EmptyAndOversizedRequestsFailBeforeConnecting(int length)
    {
        var pipeName = NewPipeName();
        var key = NewKey();
        using var timeout = new CancellationTokenSource(TestLimit);

        Assert.CatchAsync<ArgumentException>(() =>
            WaitForAsync(BridgePipeClient.SendAsync(pipeName, key, new byte[length], timeout.Token)));
    }

    [Test]
    public async Task OversizedHandlerResponseIsNeverDelivered()
    {
        var pipeName = NewPipeName();
        var key = NewKey();
        using var timeout = new CancellationTokenSource(TestLimit);
        using var server = new BridgePipeServer(pipeName, key);
        var serving = server.ServeOnceAsync(
            (_, _) => Task.FromResult(new byte[VisualTreeResponseCodec.MaxFrameBytes + 1]), timeout.Token);
        var sending = BridgePipeClient.SendAsync(pipeName, key, new byte[] { 1 }, timeout.Token);

        Assert.That(await ReadFailureAsync(sending), Is.TypeOf<InvalidDataException>().Or.InstanceOf<IOException>());
        Assert.That(await ReadFailureAsync(serving),
            Is.TypeOf<InvalidDataException>().Or.InstanceOf<IOException>().Or.InstanceOf<ArgumentException>());
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer, filled, buffer.Length - filled, token);
            Assert.That(read, Is.GreaterThan(0), "The server closed the pipe before finishing its challenge.");
            filled += read;
        }
    }

    private static async Task WaitForAsync(Task operation)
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

    private static string NewPipeName() => "snoop-bridge-test-" + Guid.NewGuid().ToString("N");

    private static byte[] NewKey()
    {
        var key = new byte[32];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(key);
        return key;
    }

    private static byte[] CreateHello(byte version)
    {
        var hello = new byte[36];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(hello);
        hello[0] = (byte)'S';
        hello[1] = (byte)'N';
        hello[2] = (byte)'P';
        hello[3] = version;
        return hello;
    }

    private static byte[] Proof(byte[] key, byte[] transcript, params byte[] contents)
    {
        using var hmac = new HMACSHA256(key);
        hmac.TransformBlock(transcript, 0, transcript.Length, null, 0);
        hmac.TransformFinalBlock(contents, 0, contents.Length);
        return hmac.Hash!;
    }
}
