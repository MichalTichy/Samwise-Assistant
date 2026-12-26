using MediatR;
using Microsoft.Extensions.Hosting;
using Samwise.Domain.WorkItems;
using Samwise.Logic.WorkItems.Services;
using Shared.Infrastructure.Persistence.Repositories;
using DomainWorkItem = Samwise.Domain.WorkItems.WorkItem;
using Task = System.Threading.Tasks.Task;

namespace Samwise.Logic.WorkItems.Usecases;

public sealed record AddWorkItemContextUsecase(string WorkItemId, string Text) : IRequest;

internal sealed class AddWorkItemContextUsecaseHandler(
    IRepository<DomainWorkItem> workItemRepository,
    IWorkItemPlanningService planningService,
    IWorkItemEventPublisher eventPublisher,
    TimeProvider timeProvider,
    IHostApplicationLifetime applicationLifetime) : IRequestHandler<AddWorkItemContextUsecase>
{
    public async Task Handle(AddWorkItemContextUsecase request, CancellationToken cancellationToken)
    {
        var workItem = await workItemRepository.GetRequiredByIdAsync(request.WorkItemId, cancellationToken);
        workItem.AddContext(request.Text, timeProvider.GetUtcNow());
        await workItemRepository.UpdateAsync(workItem, cancellationToken);
        await eventPublisher.PublishAsync(workItem);
        // The request is persisted. Leaving the page must not cancel accepted planning.
        await planningService.PlanAsync(workItem.Id, applicationLifetime.ApplicationStopping);
    }
}
