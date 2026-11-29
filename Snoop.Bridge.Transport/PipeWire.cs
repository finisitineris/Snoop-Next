namespace Snoop.Bridge.Transport;

using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Snoop.Bridge.Contracts;

internal sealed class PipeWire
{
    public const byte Consumed = 0xA5;
    public const int ExchangeTimeoutMilliseconds = 5000;

    private const int NonceSize = 32;
    private const int KeySize = 32;
    private const int ProofSize = 32;
    private const byte ServerProof = 1;
    private const byte ClientProof = 2;
    private const byte RequestFrame = 3;
    private const byte ResponseFrame = 4;
    private static readonly byte[] Preface = { (byte)'S', (byte)'N', (byte)'P', 1 };

    private readonly PipeStream pipe;
    private readonly byte[] key;
    private readonly byte[] transcript;

    private PipeWire(PipeStream pipe, byte[] key, byte[] clientNonce, byte[] serverNonce, bool server)
    {
        this.pipe = pipe;
        this.key = key;
        WindowsPipe.GetProcessIds(pipe, server, out var clientPid, out var serverPid);
        this.transcript = new byte[Preface.Length + 8 + (NonceSize * 2)];
        Buffer.BlockCopy(Preface, 0, this.transcript, 0, Preface.Length);
        WriteUInt32(this.transcript, Preface.Length, clientPid);
        WriteUInt32(this.transcript, Preface.Length + 4, serverPid);
        Buffer.BlockCopy(clientNonce, 0, this.transcript, Preface.Length + 8, NonceSize);
        Buffer.BlockCopy(serverNonce, 0, this.transcript, Preface.Length + 8 + NonceSize, NonceSize);
    }

    public static void ValidateName(string pipeName)
    {
        if (string.IsNullOrEmpty(pipeName) || pipeName.Length > 128)
        {
            throw new ArgumentException("A local pipe name of 1 to 128 characters is required.", nameof(pipeName));
        }

        foreach (var character in pipeName)
        {
            if (character is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.'))
            {
                throw new ArgumentException("The pipe name contains an invalid character.", nameof(pipeName));
            }
        }
    }

    public static byte[] CopyKey(byte[] sessionKey)
    {
        if (sessionKey is null || sessionKey.Length != KeySize)
        {
            throw new ArgumentException("The bridge session key must contain 32 bytes.", nameof(sessionKey));
        }

        return (byte[])sessionKey.Clone();
    }

    public static void ValidateFrame(byte[]? frame, int maximumSize, string parameterName)
    {
        if (frame is null || frame.Length == 0 || frame.Length > maximumSize)
        {
            throw new ArgumentException("The bridge frame length is outside the permitted range.", parameterName);
        }
    }

    public static bool IsInterruptedIo(Exception exception)
        => exception is IOException or InvalidOperationException or OperationCanceledException;

    public static async Task<PipeWire> AcceptAsync(PipeStream pipe, byte[] key, CancellationToken cancellationToken)
    {
        var preface = await ReadBytesAsync(pipe, Preface.Length, cancellationToken).ConfigureAwait(false);
        if (!Matches(preface, Preface))
        {
            throw new IOException("Unsupported bridge pipe protocol.");
        }

        var clientNonce = await ReadBytesAsync(pipe, NonceSize, cancellationToken).ConfigureAwait(false);
        var serverNonce = NewNonce();
        var wire = new PipeWire(pipe, key, clientNonce, serverNonce, server: true);
        await WriteBytesAsync(pipe, serverNonce, cancellationToken).ConfigureAwait(false);
        await WriteBytesAsync(pipe, wire.Proof(ServerProof), cancellationToken).ConfigureAwait(false);
        var clientProof = await ReadBytesAsync(pipe, ProofSize, cancellationToken).ConfigureAwait(false);
        wire.Verify(clientProof, ClientProof);
        return wire;
    }

    public static async Task<PipeWire> ConnectAsync(PipeStream pipe, byte[] key, CancellationToken cancellationToken)
    {
        var clientNonce = NewNonce();
        await WriteBytesAsync(pipe, Preface, cancellationToken).ConfigureAwait(false);
        await WriteBytesAsync(pipe, clientNonce, cancellationToken).ConfigureAwait(false);
        var serverNonce = await ReadBytesAsync(pipe, NonceSize, cancellationToken).ConfigureAwait(false);
        var wire = new PipeWire(pipe, key, clientNonce, serverNonce, server: false);
        var serverProof = await ReadBytesAsync(pipe, ProofSize, cancellationToken).ConfigureAwait(false);
        wire.Verify(serverProof, ServerProof);
        await WriteBytesAsync(pipe, wire.Proof(ClientProof), cancellationToken).ConfigureAwait(false);
        return wire;
    }

    public Task<byte[]> ReadRequestAsync(CancellationToken cancellationToken)
        => this.ReadFrameAsync(IpcRequestCodec.MaxFrameBytes, RequestFrame, cancellationToken);

    public Task<byte[]> ReadResponseAsync(CancellationToken cancellationToken)
        => this.ReadFrameAsync(VisualTreeResponseCodec.MaxFrameBytes, ResponseFrame, cancellationToken);

    public Task WriteRequestAsync(byte[] request, CancellationToken cancellationToken)
        => this.WriteFrameAsync(request, RequestFrame, cancellationToken);

    public Task WriteResponseAsync(byte[] response, CancellationToken cancellationToken)
        => this.WriteFrameAsync(response, ResponseFrame, cancellationToken);

    private async Task<byte[]> ReadFrameAsync(int maximumSize, byte purpose, CancellationToken cancellationToken)
    {
        var lengthBytes = await ReadBytesAsync(this.pipe, 4, cancellationToken).ConfigureAwait(false);
        var length = (uint)lengthBytes[0] << 24 | (uint)lengthBytes[1] << 16 | (uint)lengthBytes[2] << 8 | lengthBytes[3];
        if (length == 0 || length > maximumSize)
        {
            throw new IOException("The bridge frame length is outside the permitted range.");
        }

        var frame = await ReadBytesAsync(this.pipe, (int)length, cancellationToken).ConfigureAwait(false);
        var proof = await ReadBytesAsync(this.pipe, ProofSize, cancellationToken).ConfigureAwait(false);
        this.Verify(proof, purpose, frame);
        return frame;
    }

    private async Task WriteFrameAsync(byte[] frame, byte purpose, CancellationToken cancellationToken)
    {
        var length = new byte[4];
        WriteUInt32(length, 0, (uint)frame.Length);
        var proof = this.Proof(purpose, frame);
        await WriteBytesAsync(this.pipe, length, cancellationToken).ConfigureAwait(false);
        await WriteBytesAsync(this.pipe, frame, cancellationToken).ConfigureAwait(false);
        await WriteBytesAsync(this.pipe, proof, cancellationToken).ConfigureAwait(false);
    }

    private byte[] Proof(byte purpose, byte[]? frame = null)
    {
        using var hmac = new HMACSHA256(this.key);
        hmac.TransformBlock(this.transcript, 0, this.transcript.Length, null, 0);
        var discriminator = new[] { purpose };
        hmac.TransformBlock(discriminator, 0, discriminator.Length, null, 0);
        if (frame is not null)
        {
            hmac.TransformBlock(frame, 0, frame.Length, null, 0);
        }

        hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return hmac.Hash!;
    }

    private void Verify(byte[] received, byte purpose, byte[]? frame = null)
    {
        if (!Matches(received, this.Proof(purpose, frame)))
        {
            throw new IOException("The bridge pipe authentication check failed.");
        }
    }

    private static bool Matches(byte[] left, byte[] right)
    {
        // Both lengths are protocol constants at the call sites.
        var difference = 0;
        for (var index = 0; index < left.Length; index++)
        {
            difference |= left[index] ^ right[index];
        }

        return difference == 0;
    }

    private static byte[] NewNonce()
    {
        using var random = RandomNumberGenerator.Create();
        var nonce = new byte[NonceSize];
        random.GetBytes(nonce);
        return nonce;
    }

    private static async Task<byte[]> ReadBytesAsync(Stream pipe, int count, CancellationToken cancellationToken)
    {
        var bytes = new byte[count];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = await pipe.ReadAsync(bytes, offset, bytes.Length - offset, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The bridge pipe closed before the message completed.");
            }

            offset += read;
        }

        return bytes;
    }

    private static Task WriteBytesAsync(Stream pipe, byte[] bytes, CancellationToken cancellationToken)
        => pipe.WriteAsync(bytes, 0, bytes.Length, cancellationToken);

    private static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }
}
