namespace Samwise.Logic.WorkItems.Services;

public interface IWorkItemProcessingService
{
    Task ProcessAsync(string workItemId, CancellationToken cancellationToken);
    Task RecoverPendingAsync(CancellationToken cancellationToken);
}
