namespace Snoop;

using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

internal sealed class McpControlWriter : IDisposable
{
    // A full control queue fails the operation. Only audit entries may be dropped.
    private readonly Channel<string> queue = Channel.CreateBounded<string>(McpHostControl.MaximumClients);
    private int failed;

    public event Action? Failed;

    public bool TryWrite(string line)
    {
        if (this.queue.Writer.TryWrite(line))
        {
            return true;
        }

        this.SignalFailure();
        return false;
    }

    public void Start() => _ = Task.Run(this.DrainAsync);

    public void Dispose() => this.queue.Writer.TryComplete();

    private async Task DrainAsync()
    {
        try
        {
            await foreach (var line in this.queue.Reader.ReadAllAsync())
            {
                await Console.Out.WriteLineAsync(line);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            this.Dispose();
            this.SignalFailure();
        }
    }

    private void SignalFailure()
    {
        if (Interlocked.Exchange(ref this.failed, 1) == 0 && this.Failed is { } handler)
        {
            _ = Task.Run(handler);
        }
    }
}
