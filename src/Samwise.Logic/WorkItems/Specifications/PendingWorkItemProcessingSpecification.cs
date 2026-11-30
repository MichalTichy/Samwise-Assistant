using Marten;
using Samwise.Domain.WorkItems;
using Shared.Infrastructure.Persistence.Specifications;

namespace Samwise.Logic.WorkItems.Specifications;

internal sealed class PendingWorkItemProcessingSpecification : IListSpecification<WorkItem, string>
{
    public async Task<IReadOnlyList<string>> ApplyAsync(IQueryable<WorkItem> queryable, CancellationToken cancellationToken = default) =>
        await queryable.Where(item => item.Status == WorkItemStatus.Planning || item.Status == WorkItemStatus.Approved)
            .Select(item => item.Id).ToListAsync(cancellationToken);
}
