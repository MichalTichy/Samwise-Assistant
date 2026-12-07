using Marten;
using Samwise.Domain.WorkItems;
using Shared.Infrastructure.Persistence.Specifications;
using DomainWorkItem = Samwise.Domain.WorkItems.WorkItem;
using Task = System.Threading.Tasks.Task;
using WorkItemStatus = Samwise.Domain.WorkItems.WorkItemStatus;

namespace Samwise.Web.Pages.WorkItems;

public sealed class BoardWorkItemsSpecification(int completedLimit = 50) : IListSpecification<DomainWorkItem>
{
    public async Task<IReadOnlyList<DomainWorkItem>> ApplyAsync(
        IQueryable<DomainWorkItem> queryable,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(completedLimit);

        var active = await queryable
            .Where(workItem => workItem.Status != WorkItemStatus.Discarded && workItem.Status != WorkItemStatus.Completed)
            .OrderByDescending(workItem => workItem.UpdatedAt)
            .ThenBy(workItem => workItem.Id)
            .ToListAsync(cancellationToken);

        var completed = await queryable
            .Where(workItem => workItem.Status == WorkItemStatus.Completed)
            .OrderByDescending(workItem => workItem.UpdatedAt)
            .ThenBy(workItem => workItem.Id)
            .Take(completedLimit)
            .ToListAsync(cancellationToken);

        return active.Concat(completed).ToList();
    }
}
