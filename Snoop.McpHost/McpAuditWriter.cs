namespace Snoop;

using System;
using System.IO;
using System.Threading.Channels;
using System.Threading.Tasks;

internal sealed class McpAuditWriter : IAsyncDisposable
{
    private readonly Channel<McpAuditEntry> queue = Channel.CreateBounded<McpAuditEntry>(
        new BoundedChannelOptions(McpAuditEntry.Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

    private Task? pump;

    public void Start() => this.pump = Task.Run(this.DrainAsync);

    public void Record(McpAuditAction action, McpAuditOutcome outcome, Guid? requestId = null, Guid? clientId = null)
        => this.queue.Writer.TryWrite(
            new McpAuditEntry(DateTimeOffset.UtcNow, action, outcome, requestId ?? Guid.NewGuid(), clientId));

    public async ValueTask DisposeAsync()
    {
        this.queue.Writer.TryComplete();
        if (this.pump is { } drain)
        {
            try
            {
                await drain.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (TimeoutException)
            {
                // A launcher that stopped draining stdout must not keep the Host alive.
            }
        }
    }

    private async Task DrainAsync()
    {
        try
        {
            await foreach (var entry in this.queue.Reader.ReadAllAsync())
            {
                await Console.Out.WriteLineAsync(entry.ToWireLine());
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            this.queue.Writer.TryComplete();
        }
    }
}
