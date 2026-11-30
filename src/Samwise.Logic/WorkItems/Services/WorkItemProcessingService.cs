using Samwise.Domain.WorkItems;
using Samwise.Logic.WorkItems.Specifications;
using Shared.Infrastructure.Persistence.Repositories;

namespace Samwise.Logic.WorkItems.Services;

internal sealed class WorkItemProcessingService(
    IReadOnlyRepository<WorkItem> workItems,
    IWorkItemPlanningService planning,
    IWorkItemExecutionService execution,
    IWorkItemProcessingQueue queue) : IWorkItemProcessingService
{
    public async Task ProcessAsync(string workItemId, CancellationToken cancellationToken)
    {
        // Queue entries are wake-ups, never authority to run an old plan. Re-read persisted state.
        var item = await workItems.GetByIdAsync(workItemId, cancellationToken);
        if (item?.Status == WorkItemStatus.Planning)
        {
            await planning.PlanAsync(item.Id, cancellationToken);
        }
        else if (item?.Status == WorkItemStatus.Approved && item.CurrentPlanId is { } planId)
        {
            await execution.ExecuteAsync(new WorkItemExecutionRequest(item.Id, planId, item.Revision), cancellationToken);
        }
    }

    public async Task RecoverPendingAsync(CancellationToken cancellationToken)
    {
        // Persisted states also cover a lost wake-up between saving the item and enqueueing it.
        var pending = await workItems.ListAsync(new PendingWorkItemProcessingSpecification(), cancellationToken);
        foreach (var id in pending) queue.Enqueue(id);
    }
}
