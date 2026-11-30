using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Samwise.Domain.WorkItems;
using Samwise.Domain.Inbox;
using Samwise.Inputs.Manual.Events;
using Samwise.Logic.Inbox.Services;
using Samwise.Logic.Inbox.Usecases;
using Shared.Infrastructure.Persistence;
using Samwise.Logic.WorkItems.Services;
using Samwise.Logic.WorkItems.Usecases;
using Samwise.Web.WorkItems;
using Shared.Infrastructure.Persistence.Repositories;
using Shared.Infrastructure.Persistence.Specifications;

namespace Samwise.Tests.WorkItems;

public sealed class WorkItemBackgroundProcessingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-30T12:00:00Z");

    [Theory]
    [InlineData("answer")]
    [InlineData("context")]
    [InlineData("reject")]
    [InlineData("replan")]
    [InlineData("restore")]
    [InlineData("reopen")]
    [InlineData("approve")]
    [InlineData("retry")]
    public async Task AcceptedActionSurvivesCallerCancellationAndRunsWithWorkerToken(string action)
    {
        var item = WorkItem.CreateFromInbound("Prepare invoice", null, Now);
        var repo = new TestRepository<WorkItem>(item);
        var queue = new WorkItemProcessingQueue();
        var events = new NoEvents();
        var clock = TimeProvider.System;
        var plan = new WorkItemPlan { Id = "plan-1", WorkItemId = item.Id, WorkItemRevision = item.Revision, PlanNumber = 1 };
        using var caller = new CancellationTokenSource();
        switch (action)
        {
            case "answer":
                item.RequestUserInput(new PlanningQuestion {
                    Id = "question-1", Prompt = "Hours?", WorkItemRevision = item.Revision, PlanningInvocationId = "invocation-1",
                    Options = [new() { Id = "wait", Label = "Wait" }, new() { Id = "done", Label = "Final" }]
                }, Now);
                await new AnswerPlanningQuestionUsecaseHandler(repo, queue, events, clock)
                    .Handle(new(item.Id, "question-1", null, "Michal 18.73 h, Tomas 12.34 h"), caller.Token);
                Assert.Contains("18.73", Assert.Single(item.PlanningDecisions).Answer);
                break;
            case "context":
                await new AddWorkItemContextUsecaseHandler(repo, queue, events, clock).Handle(new(item.Id, "Confirmed hours"), caller.Token);
                break;
            case "reject":
                item.ApplyPlan(plan, Now);
                await new RejectWorkItemPlanUsecaseHandler(repo, queue, events, clock).Handle(new(item.Id, plan.Id, item.Revision, "Revise"), caller.Token);
                break;
            case "replan":
                item.MarkPlanningFailed(Now, "Interrupted");
                await new ReplanWorkItemUsecaseHandler(repo, queue, events, clock).Handle(new(item.Id), caller.Token);
                break;
            case "restore":
                item.Discard(Now);
                await new RestoreWorkItemUsecaseHandler(repo, queue, events, clock).Handle(new(item.Id), caller.Token);
                break;
            case "reopen":
                item.CompleteDuringPlanning("Resolved", "invocation-1", Now);
                await new ReopenCompletedWorkItemUsecaseHandler(repo, queue, events, clock).Handle(new(item.Id, "Still unfinished"), caller.Token);
                break;
            case "approve":
                item.ApplyPlan(plan, Now);
                await new ApproveWorkItemPlanUsecaseHandler(repo, queue, events, clock).Handle(new(item.Id, plan.Id, item.Revision), caller.Token);
                break;
            case "retry":
                item.ApplyPlan(plan, Now);
                item.Approve(plan.Id, item.Revision, Now);
                item.StartExecution(plan.Id, item.Revision, Now);
                item.MarkExecutionUncertain(Now, "Check first");
                await new RetryWorkItemExecutionUsecaseHandler(repo, queue, events, clock).Handle(new(item.Id), caller.Token);
                break;
        }
        caller.Cancel(); // Navigation after acceptance must not cancel the work.
        using var worker = new CancellationTokenSource();
        var runner = new RecordingRunner();
        var processor = new WorkItemProcessingService(repo, runner, runner, queue);
        await processor.ProcessAsync(await queue.DequeueAsync(worker.Token), worker.Token);
        Assert.Equal(1, runner.Calls);
        Assert.Equal(worker.Token, runner.Token);
        Assert.False(runner.Token.IsCancellationRequested);
        Assert.Equal(action is "approve" or "retry", runner.Execution is not null);
        if (runner.Execution is { } execution)
        {
            Assert.Equal(item.Revision, execution.WorkItemRevision);
            Assert.Equal(plan.Id, execution.PlanId);
        }
    }

    [Theory]
    [InlineData(WorkItemStatus.Discarded)]
    [InlineData(WorkItemStatus.Completed)]
    [InlineData(WorkItemStatus.AwaitingApproval)]
    [InlineData(WorkItemStatus.AwaitingUserInput)]
    [InlineData(WorkItemStatus.NeedsAttention)]
    [InlineData(WorkItemStatus.Executing)]
    [InlineData(WorkItemStatus.OutcomeUnknown)]
    public async Task StaleWakeUpCannotRunUnapprovedCompletedOrUncertainWork(WorkItemStatus status)
    {
        var item = WorkItem.CreateFromInbound("Prepare invoice", null, Now);
        var queue = new WorkItemProcessingQueue();
        queue.Enqueue(item.Id);
        item.Status = status; // Owner or another transition superseded the queued work.
        var runner = new RecordingRunner();
        await new WorkItemProcessingService(new TestRepository<WorkItem>(item), runner, runner, queue)
            .ProcessAsync(await queue.DequeueAsync(default), default);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task NewContextWithdrawsQueuedApprovalBeforeExecution()
    {
        var item = WorkItem.CreateFromInbound("Prepare invoice", null, Now);
        var plan = new WorkItemPlan { Id = "old-plan", WorkItemId = item.Id, WorkItemRevision = item.Revision };
        item.ApplyPlan(plan, Now);
        item.Approve(plan.Id, item.Revision, Now);
        var queue = new WorkItemProcessingQueue();
        queue.Enqueue(item.Id);
        item.AddContext("Correct the hours before creating the invoice", Now.AddSeconds(1));
        var runner = new RecordingRunner();
        await new WorkItemProcessingService(new TestRepository<WorkItem>(item), runner, runner, queue)
            .ProcessAsync(await queue.DequeueAsync(default), default);
        Assert.Equal(1, runner.Calls);
        Assert.Null(runner.Execution);
        Assert.Equal(WorkItemStatus.Planning, item.Status);
    }

    [Fact]
    public async Task DuplicateWakeUpsAreCoalescedButANewRevisionCanBeQueuedDuringProcessing()
    {
        var queue = new WorkItemProcessingQueue();
        queue.Enqueue("first");
        queue.Enqueue("second");
        queue.Enqueue("first");
        Assert.Equal("first", await queue.DequeueAsync(default));
        queue.Enqueue("first"); // New context arrives while the first revision is processing.
        Assert.Equal("second", await queue.DequeueAsync(default));
        Assert.Equal("first", await queue.DequeueAsync(default));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await queue.DequeueAsync(cancellation.Token));
    }

    [Fact]
    public async Task HostWorkerOwnsScopeAndCancellationAndContinuesAfterAFailure()
    {
        var queue = new WorkItemProcessingQueue();
        var processor = new BlockingProcessor();
        var services = new ServiceCollection();
        services.AddScoped<IWorkItemProcessingService>(_ => processor);
        await using var provider = services.BuildServiceProvider();
        using var worker = new WorkItemProcessingBackgroundService(queue, provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WorkItemProcessingBackgroundService>.Instance);
        await worker.StartAsync(default);
        queue.Enqueue("failure");
        queue.Enqueue("next");
        await processor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(processor.Token.IsCancellationRequested);
        await worker.StopAsync(default);
        Assert.True(processor.Token.IsCancellationRequested);
        Assert.Equal(2, processor.Calls);
    }

    [Fact]
    public async Task RetriedInputIsQueuedAndSurvivesCallerCancellation()
    {
        var input = new ManualInboundEvent { Id = "input-1", Status = InboundEventStatus.NeedsReview };
        var queue = new InboundEventProcessingQueue();
        using var caller = new CancellationTokenSource();
        await new RetryInboundEventUsecaseHandler(new TestRepository<InboundEvent>(input), queue)
            .Handle(new(input.Id), caller.Token);
        caller.Cancel();
        Assert.Equal(InboundEventStatus.Pending, input.Status);
        Assert.Equal(input.Id, await queue.DequeueAsync(default));
    }

    private sealed class BlockingProcessor : IWorkItemProcessingService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }
        public int Calls { get; private set; }
        public Task RecoverPendingAsync(CancellationToken token) => Task.CompletedTask;
        public async Task ProcessAsync(string id, CancellationToken token)
        {
            Calls++;
            if (id == "failure") throw new InvalidOperationException("Simulated failure");
            Token = token;
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
    }

    private sealed class RecordingRunner : IWorkItemPlanningService, IWorkItemExecutionService
    {
        public int Calls { get; private set; }
        public CancellationToken Token { get; private set; }
        public WorkItemExecutionRequest? Execution { get; private set; }
        public Task PlanAsync(string id, CancellationToken token) { Calls++; Token = token; return Task.CompletedTask; }
        public Task ExecuteAsync(WorkItemExecutionRequest request, CancellationToken token)
        { Calls++; Token = token; Execution = request; return Task.CompletedTask; }
    }

    private sealed class NoEvents : IWorkItemEventPublisher
    { public Task PublishAsync(WorkItem item) => Task.CompletedTask; }

    private sealed class TestRepository<T>(T workItem) : IRepository<T> where T : class, IItemWithId
    {
        public Task<T?> GetByIdAsync(
            string id,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => Task.FromResult(id == workItem.Id ? workItem : null);

        public Task UpdateAsync(
            T entity,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => Task.CompletedTask;

        public Task<T> AddAsync(
            T entity,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task AddAsync(
            ICollection<T> entities,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task<IReadOnlyList<T>> GetByIdsAsync(
            IReadOnlyList<string> ids,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task<T?> GetBySpecAsync(
            ISpecification<T> specification,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task<TResult?> GetBySpecAsync<TResult>(
            ISpecification<T, TResult> specification,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task<IReadOnlyList<T>> ListAsync(
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task<IReadOnlyList<T>> ListAsync(
            IListSpecification<T> specification,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task<IReadOnlyList<TResult>> ListAsync<TResult>(
            IListSpecification<T, TResult> specification,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task<int> CountAsync(
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task GetAndUpdateAsync(
            string id,
            Func<T, Task> updateMethod,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task DeleteAsync(
            T entity,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task DeleteByIdAsync(
            string id,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();

        public Task DeleteRangeByIdsAsync(
            IEnumerable<string> ids,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => throw new NotSupportedException();
    }

}
