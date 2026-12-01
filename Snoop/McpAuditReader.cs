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
    private TaskCompletionSource<McpClientResult?>? pendingReply;
    private Guid pendingClientId;
    private bool closed;
    private bool refreshQueued;

    public McpAuditReader(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
    }

    public event EventHandler? Changed;

    public event Action<McpAuditReader, McpAttachRequest>? AttachRequested;

    public event Action<McpAuditReader, Guid>? AttachCancelled;

    public event Action<McpAuditReader, Guid, Guid>? AttachLaunchRequested;

    public event Action<McpAuditReader, Guid>? AttachmentReady;

    public event Action<McpAuditReader, McpWritePromptRequest>? WriteRequested;

    public event Action<McpAuditReader, Guid>? WriteCancelled;

    public event Action<McpAuditReader, McpWriteGrant>? WriteGrantActivated;

    public event Action<McpAuditReader, Guid>? WriteGrantCleared;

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

    public Task<McpClientResult?> ExpectClientReply(Guid clientId)
    {
        lock (this.gate)
        {
            if (this.closed)
            {
                return Task.FromResult<McpClientResult?>(null);
            }

            this.pendingClientId = clientId;
            this.pendingReply = new TaskCompletionSource<McpClientResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            return this.pendingReply.Task;
        }
    }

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
                    else if ((McpAttachRequest.Parse(line) ?? McpUiaPrompts.ParseAttach(line)) is { } request)
                    {
                        _ = this.dispatcher.BeginInvoke(new Action(() => this.AttachRequested?.Invoke(this, request)));
                    }
                    else if (McpAttachRequest.TryParseCancel(line, out var requestId))
                    {
                        _ = this.dispatcher.BeginInvoke(new Action(() => this.AttachCancelled?.Invoke(this, requestId)));
                    }
                    else if (McpAttachRequest.TryParseLaunch(line, out var launchId, out var attachmentId))
                    {
                        _ = this.dispatcher.BeginInvoke(new Action(() => this.AttachLaunchRequested?.Invoke(this, launchId, attachmentId)));
                    }
                    else if (McpAttachRequest.TryParseReady(line, out var readyId))
                    {
                        _ = this.dispatcher.BeginInvoke(new Action(() => this.AttachmentReady?.Invoke(this, readyId)));
                    }
                    else if ((McpWritePromptRequest.Parse(line) ?? McpUiaPrompts.ParseAction(line)) is { } writeRequest)
                    {
                        _ = this.dispatcher.BeginInvoke(new Action(() => this.WriteRequested?.Invoke(this, writeRequest)));
                    }
                    else if (McpWriteControl.TryParseCancel(line, out var writeId))
                    {
                        _ = this.dispatcher.BeginInvoke(new Action(() => this.WriteCancelled?.Invoke(this, writeId)));
                    }
                    else if (McpWriteGrant.Parse(line) is { } grant)
                    {
                        _ = this.dispatcher.BeginInvoke(new Action(() => this.WriteGrantActivated?.Invoke(this, grant)));
                    }
                    else if (McpWriteControl.TryParseGrantCleared(line, out var grantId))
                    {
                        _ = this.dispatcher.BeginInvoke(new Action(() => this.WriteGrantCleared?.Invoke(this, grantId)));
                    }
                    else
                    {
                        this.HandleClientReply(line);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                // The process or launcher closed the private control stream.
            }
            finally
            {
                lock (this.gate)
                {
                    this.closed = true;
                    this.pendingReply?.TrySetResult(null);
                    this.pendingReply = null;
                }
            }
        }
    }

    private void HandleClientReply(string line)
    {
        if (line.Length > 64 || !line.StartsWith(McpHostControl.ClientReply + "\t", StringComparison.Ordinal))
        {
            return;
        }

        var fields = line.Split('\t');
        if (fields.Length != 3 || !McpHostControl.TryParseId(fields[1], out var clientId)
            || !Enum.TryParse<McpClientResult>(fields[2], out var result) || fields[2] != result.ToString()
            || !Enum.IsDefined(typeof(McpClientResult), result))
        {
            return;
        }

        lock (this.gate)
        {
            if (this.pendingClientId == clientId)
            {
                this.pendingReply?.TrySetResult(result);
                this.pendingReply = null;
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
