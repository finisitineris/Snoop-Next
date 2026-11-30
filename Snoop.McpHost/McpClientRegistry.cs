namespace Snoop;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Threading.Tasks;

internal sealed class McpClientRegistry
{
    private const string AuthenticationType = "SnoopMcpBearer";
    private const int KeySize = 32;

    private readonly object gate = new();
    private readonly Dictionary<Guid, Registration> clients = new();

    public static Guid? GetClientId(ClaimsPrincipal? principal)
        => principal?.Identity?.AuthenticationType == AuthenticationType
           && principal.FindFirst(ClaimTypes.NameIdentifier) is { } claim
           && McpHostControl.TryParseId(claim.Value, out var id)
            ? id
            : null;

    public ClaimsPrincipal? Authenticate(string credential)
    {
        Span<byte> hash = stackalloc byte[KeySize];
        if (!TryHashCredential(credential, hash))
        {
            return null;
        }

        ClaimsPrincipal? match = null;
        lock (this.gate)
        {
            foreach (var registration in this.clients.Values)
            {
                if (CryptographicOperations.FixedTimeEquals(hash, registration.Hash))
                {
                    match = registration.Principal;
                }
            }
        }

        return match;
    }

    public void ReadCommands(TextReader control)
    {
        // Keep acknowledgments out of the lossy audit queue. A blocked stdout must
        // not prevent this reader from observing EOF and shutting down the Host.
        var replies = Channel.CreateBounded<string>(McpHostControl.MaximumClients);
        _ = Task.Run(() => WriteRepliesAsync(replies));
        try
        {
            while (control.ReadLine() is { } line)
            {
                if (this.HandleCommand(line) is { } reply && !replies.Writer.TryWrite(reply))
                {
                    return;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // A broken control pipe is equivalent to the launcher closing it.
        }
        finally
        {
            replies.Writer.TryComplete();
            lock (this.gate)
            {
                this.clients.Clear();
            }
        }
    }

    private static async Task WriteRepliesAsync(Channel<string> replies)
    {
        try
        {
            await foreach (var reply in replies.Reader.ReadAllAsync())
            {
                await Console.Out.WriteLineAsync(reply);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            replies.Writer.TryComplete();
        }
    }

    private string? HandleCommand(string line)
    {
        if (line.Length > 102)
        {
            return null;
        }

        var fields = line.Split('\t');
        if (fields.Length < 2 || !McpHostControl.TryParseId(fields[1], out var id))
        {
            return null;
        }

        McpClientResult result;
        switch (fields[0])
        {
            case McpHostControl.AddClient when fields.Length == 3:
                var hash = new byte[KeySize];
                if (!TryHashCredential(fields[2], hash))
                {
                    return null;
                }

                result = this.Add(id, hash) ? McpClientResult.Added : McpClientResult.Rejected;
                break;
            case McpHostControl.RemoveClient when fields.Length == 2:
                lock (this.gate)
                {
                    result = this.clients.Remove(id) ? McpClientResult.Removed : McpClientResult.Rejected;
                }

                break;
            default:
                return null;
        }

        return string.Join("\t", McpHostControl.ClientReply, fields[1], result.ToString());
    }

    private bool Add(Guid clientId, byte[] hash)
    {
        lock (this.gate)
        {
            if (this.clients.Count >= McpHostControl.MaximumClients || this.clients.ContainsKey(clientId))
            {
                return false;
            }

            foreach (var existing in this.clients.Values)
            {
                if (CryptographicOperations.FixedTimeEquals(hash, existing.Hash))
                {
                    return false;
                }
            }

            var identity = new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, clientId.ToString("N")) }, AuthenticationType);
            this.clients.Add(clientId, new Registration(hash, new ClaimsPrincipal(identity)));
            return true;
        }
    }

    private static bool TryHashCredential(string credential, Span<byte> hash)
    {
        Span<byte> key = stackalloc byte[KeySize];
        if (credential.Length != KeySize * 2)
        {
            return false;
        }

        var decoded = Convert.FromHexString(credential, key, out var consumed, out var written) == OperationStatus.Done
                      && consumed == credential.Length && written == key.Length;
        if (decoded)
        {
            SHA256.HashData(key, hash);
        }

        CryptographicOperations.ZeroMemory(key);
        return decoded;
    }

    private sealed record Registration(byte[] Hash, ClaimsPrincipal Principal);
}
