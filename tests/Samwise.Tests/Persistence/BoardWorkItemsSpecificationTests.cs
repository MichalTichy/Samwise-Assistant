using Marten;
using Samwise.Domain.WorkItems;
using Samwise.Web.Pages.WorkItems;
using DomainWorkItem = Samwise.Domain.WorkItems.WorkItem;
using Task = System.Threading.Tasks.Task;

namespace Samwise.Tests.Persistence;

public sealed class BoardWorkItemsSpecificationTests
{
    [Fact]
    public async Task LimitsCompletedHistoryWithoutHidingActiveItems()
    {
        var connectionString = Environment.GetEnvironmentVariable("SAMWISE_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        await using var store = DocumentStore.For(options => options.Connection(connectionString));
        await using var session = store.LightweightSession();
        var marker = $"board-paging-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var completed = Enumerable.Range(0, 122).Select(index => new DomainWorkItem
        {
            Id = $"{marker}-completed-{index:D3}",
            Title = marker,
            Status = WorkItemStatus.Completed,
            // Ties at page boundaries must use a stable secondary ordering.
            UpdatedAt = now.AddMinutes(-(index / 3))
        }).ToList();
        var active = Enumerable.Range(0, 65).Select(index => new DomainWorkItem
        {
            Id = $"{marker}-active-{index}",
            Title = marker,
            Status = WorkItemStatus.AwaitingApproval,
            UpdatedAt = now.AddYears(-1)
        }).ToList();
        session.Store(completed.Concat(active).Append(new DomainWorkItem
        {
            Id = $"{marker}-discarded",
            Title = marker,
            Status = WorkItemStatus.Discarded,
            UpdatedAt = now
        }).ToArray());
        await session.SaveChangesAsync();

        try
        {
            var query = session.Query<DomainWorkItem>().Where(item => item.Title == marker);
            foreach (var limit in new[] { 50, 51, 100, 101, 150 })
            {
                var result = await new BoardWorkItemsSpecification(limit).ApplyAsync(query);
                Assert.Equal(completed.Take(limit).Select(item => item.Id),
                    result.Where(item => item.Status == WorkItemStatus.Completed).Select(item => item.Id));
                Assert.Equal(active.Count, result.Count(item => item.Status == WorkItemStatus.AwaitingApproval));
                Assert.DoesNotContain(result, item => item.Status == WorkItemStatus.Discarded);
            }
        }
        finally
        {
            session.DeleteWhere<DomainWorkItem>(item => item.Title == marker);
            await session.SaveChangesAsync();
        }
    }
}
