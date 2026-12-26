using MediatR;
using Microsoft.Extensions.Hosting;
using Samwise.Logic.WorkItems.Services;
using Shared.Infrastructure.Persistence.Repositories;
using DomainWorkItem = Samwise.Domain.WorkItems.WorkItem;

namespace Samwise.Logic.WorkItems.Usecases;

public sealed record ReplanWorkItemUsecase(string WorkItemId) : IRequest;

internal sealed class ReplanWorkItemUsecaseHandler(
    IRepository<DomainWorkItem> repository,
    IWorkItemPlanningService planningService,
    IWorkItemEventPublisher eventPublisher,
    TimeProvider timeProvider,
    IHostApplicationLifetime applicationLifetime) : IRequestHandler<ReplanWorkItemUsecase>
{
    public async Task Handle(ReplanWorkItemUsecase request, CancellationToken cancellationToken)
    {
        var workItem = await repository.GetRequiredByIdAsync(request.WorkItemId, cancellationToken);
        workItem.Replan(timeProvider.GetUtcNow());
        await repository.UpdateAsync(workItem, cancellationToken);
        await eventPublisher.PublishAsync(workItem);
        // The request is persisted. Leaving the page must not cancel accepted planning.
        await planningService.PlanAsync(workItem.Id, applicationLifetime.ApplicationStopping);
    }
}
