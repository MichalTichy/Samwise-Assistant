using MediatR;
using Microsoft.Extensions.Hosting;
using Samwise.Domain.WorkItems;
using Samwise.Logic.WorkItems.Services;
using Shared.Infrastructure.Persistence.Repositories;
using DomainWorkItem = Samwise.Domain.WorkItems.WorkItem;
using Task = System.Threading.Tasks.Task;

namespace Samwise.Logic.WorkItems.Usecases;

public sealed record ApproveWorkItemPlanUsecase(string WorkItemId, string PlanId, int WorkItemRevision) : IRequest;

internal sealed class ApproveWorkItemPlanUsecaseHandler(
    IRepository<DomainWorkItem> workItemRepository,
    IWorkItemExecutionService executionService,
    IWorkItemEventPublisher eventPublisher,
    TimeProvider timeProvider,
    IHostApplicationLifetime applicationLifetime) : IRequestHandler<ApproveWorkItemPlanUsecase>
{
    public async Task Handle(ApproveWorkItemPlanUsecase request, CancellationToken cancellationToken)
    {
        var workItem = await workItemRepository.GetRequiredByIdAsync(request.WorkItemId, cancellationToken);
        workItem.Approve(request.PlanId, request.WorkItemRevision, timeProvider.GetUtcNow());
        await workItemRepository.UpdateAsync(workItem, cancellationToken);
        await eventPublisher.PublishAsync(workItem);
        await executionService.ExecuteAsync(
            new WorkItemExecutionRequest(
                workItem.Id,
                request.PlanId,
                request.WorkItemRevision),
            // Approval is persisted. Leaving the page must not cancel the accepted execution.
            applicationLifetime.ApplicationStopping);
    }
}
