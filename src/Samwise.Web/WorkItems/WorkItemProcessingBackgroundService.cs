using Samwise.Logic.WorkItems.Services;

namespace Samwise.Web.WorkItems;

internal sealed class WorkItemProcessingBackgroundService(
    IWorkItemProcessingQueue queue,
    IServiceScopeFactory scopeFactory,
    ILogger<WorkItemProcessingBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverPendingAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            using var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            idleTimeout.CancelAfter(TimeSpan.FromMinutes(1));
            string? workItemId = null;
            try
            {
                workItemId = await queue.DequeueAsync(idleTimeout.Token);
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<IWorkItemProcessingService>();
                // Only host shutdown can cancel accepted work; neither navigation nor the idle timer can.
                await processor.ProcessAsync(workItemId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (workItemId is null && idleTimeout.IsCancellationRequested)
            {
                await RecoverPendingAsync(stoppingToken);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Processing queued work item {WorkItemId} failed", workItemId);
            }
        }
    }

    private async Task RecoverPendingAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IWorkItemProcessingService>().RecoverPendingAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "Recovering pending work items failed");
        }
    }
}
