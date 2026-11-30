namespace Samwise.Logic.WorkItems.Services;

/// <summary>Wakes the worker after a work item's Planning or Approved state has been persisted.</summary>
public interface IWorkItemProcessingQueue
{
    void Enqueue(string workItemId);
    ValueTask<string> DequeueAsync(CancellationToken cancellationToken);
}
