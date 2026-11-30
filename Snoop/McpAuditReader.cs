namespace Snoop;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Threading;

internal sealed class McpAuditReader
{
    private readonly Dispatcher dispatcher;
    private readonly object gate = new();
    private readonly Queue<McpAuditEntry> entries = new(McpAuditEntry.Capacity);
    private bool refreshQueued;

    public McpAuditReader(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<McpAuditEntry> Snapshot()
    {
        lock (this.gate)
        {
            var snapshot = this.entries.ToArray();
            Array.Reverse(snapshot);
            return snapshot;
        }
    }

    public void Start(StreamReader output) => _ = Task.Run(() => this.ReadAsync(output));

    private async Task ReadAsync(StreamReader output)
    {
        using (output)
        {
            try
            {
                while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (McpAuditEntry.Parse(line) is { } entry)
                    {
                        this.Add(entry);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                // The process or launcher closed the private control stream.
            }
        }
    }

    private void Add(McpAuditEntry entry)
    {
        lock (this.gate)
        {
            if (this.entries.Count == McpAuditEntry.Capacity)
            {
                this.entries.Dequeue();
            }

            this.entries.Enqueue(entry);
            if (this.refreshQueued)
            {
                return;
            }

            this.refreshQueued = true;
        }

        this.dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(this.NotifyChanged));
    }

    private void NotifyChanged()
    {
        lock (this.gate)
        {
            this.refreshQueued = false;
        }

        this.Changed?.Invoke(this, EventArgs.Empty);
    }
}
