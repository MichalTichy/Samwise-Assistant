using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Samwise.Logic.WorkItems.Services;

internal sealed class WorkItemProcessingQueue : IWorkItemProcessingQueue
{
    private readonly Channel<string> channel = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, byte> queued = new(StringComparer.Ordinal);

    public void Enqueue(string workItemId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workItemId);
        if (queued.TryAdd(workItemId, 0) && !channel.Writer.TryWrite(workItemId))
        {
            queued.TryRemove(workItemId, out _);
            throw new InvalidOperationException("The work item processing queue is closed.");
        }
    }

    public async ValueTask<string> DequeueAsync(CancellationToken cancellationToken)
    {
        var id = await channel.Reader.ReadAsync(cancellationToken);
        queued.TryRemove(id, out _);
        return id;
    }
}
