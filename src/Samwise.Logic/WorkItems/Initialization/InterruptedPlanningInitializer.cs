using Samwise.Domain.Agents;
using Samwise.Domain.WorkItems;
using Samwise.Logic.WorkItems.Services;
using Samwise.Logic.WorkItems.Specifications;
using Shared.Infrastructure.Initializer;
using Shared.Infrastructure.Persistence.Marten.UnitOfWorks;
using Shared.Infrastructure.Persistence.Repositories;

namespace Samwise.Logic.WorkItems.Initialization;

/// <summary>Recover abandoned planning before the single web process accepts new work.</summary>
public sealed class InterruptedPlanningInitializer(IRepository<WorkItem> workItems,
    IRepository<AgentInvocation> invocations, TimeProvider clock, IWorkItemEventPublisher events) : InitializerBase
{
    public override int Priority => -100;
    public override InitializerTrigger Trigger => InitializerTrigger.OnStartup;
    public override bool RunOnlyInLeaderInstance => true;

    protected override async Task RunInitializationLogicAsync()
    {
        foreach (var item in await workItems.ListAsync(new PlanningWorkItemsSpecification()))
        {
            var running = await invocations.ListAsync(new RunningPlanningInvocationsSpecification(item.Id));
            var now = clock.GetUtcNow();
            item.MarkPlanningFailed(now, WorkItemErrors.InterruptedPlanning);
            item.AddExecutionUpdate(WorkItemErrors.InterruptedPlanning, now);
            foreach (var invocation in running)
            {
                invocation.Status = AgentInvocationStatus.Failed;
                invocation.Error = WorkItemErrors.InterruptedPlanning;
                invocation.FinishedAt = now;
            }
            await PersistAsync(item, running);
            await events.PublishAsync(item);
        }
    }

    private async Task PersistAsync(WorkItem item, IReadOnlyList<AgentInvocation> running)
    {
        // Keep the ambient unit of work in this async scope, as in execution recovery.
        await using var unit = new UnitOfWorkProvider();
        await workItems.UpdateAsync(item);
        foreach (var invocation in running) await invocations.UpdateAsync(invocation);
        await unit.CommitAsync();
    }
}
