using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Samwise.Domain.Agents;
using Samwise.Domain.Playbooks;
using Samwise.Domain.Tasks;
using Shared.Infrastructure.Persistence;
using Samwise.Domain.WorkItems;
using Samwise.Domain.WorkItems.Events;
using Samwise.Logic.Agents;
using Samwise.Logic.Agents.Services;
using Samwise.Logic.Prompts.Services;
using Samwise.Logic.WorkItems.Services;
using Samwise.Logic.WorkItems.Usecases;
using Samwise.Logic.WorkItems.Initialization;
using Shared.Infrastructure.Persistence.Repositories;
using Shared.Infrastructure.Persistence.Specifications;
using DomainWorkItem = Samwise.Domain.WorkItems.WorkItem;

namespace Samwise.Tests.WorkItems;

public sealed class WorkItemPlanningServiceTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 9, 14, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(ExecutionDisposition.Succeeded, WorkItemStatus.Completed)]
    [InlineData(ExecutionDisposition.Failed, WorkItemStatus.NeedsAttention)]
    [InlineData(ExecutionDisposition.OutcomeUnknown, WorkItemStatus.OutcomeUnknown)]
    public async Task ExecutionPreservesWaitingFailureAndUncertaintyAsDistinctOutcomes(
        ExecutionDisposition disposition, WorkItemStatus expectedStatus)
    {
        var workItem = DomainWorkItem.CreateFromInbound("Deliver invoice 2884.", null, Now);
        var plan = new WorkItemPlan
        {
            Id = "plan-1", WorkItemId = workItem.Id, WorkItemRevision = workItem.Revision,
            PlanNumber = 1, Summary = "Create invoice 2884.",
            ExecutionTools = new PlanToolCatalogSnapshot { CatalogVersion = "empty" }, CreatedAt = Now
        };
        workItem.ApplyPlan(plan, Now);
        workItem.Approve(plan.Id, workItem.Revision, Now);
        var runtime = new StubAgentRuntime(null, new ExecutionResult(
            disposition, "Invoice 2884: verified current result.", ["Exact invoice ID: 2884"], Receipt()));
        var invocations = new StubInvocationService();
        var events = new RecordingEventPublisher();
        var service = new WorkItemExecutionService(new RepositoryStub<DomainWorkItem>([workItem]), runtime,
            new StubPromptBuilder(), invocations, events, new FixedTimeProvider(Now),
            NullLogger<WorkItemExecutionService>.Instance);
        var request = new WorkItemExecutionRequest(workItem.Id, plan.Id, workItem.Revision);

        await service.ExecuteAsync(request, CancellationToken.None);
        await service.ExecuteAsync(request, CancellationToken.None);

        Assert.Equal(expectedStatus, workItem.Status);
        Assert.Equal(1, runtime.ExecutionCalls);
        Assert.True(invocations.Completed);
        if (disposition != ExecutionDisposition.Succeeded)
        {
            Assert.Null(workItem.Completion);
            Assert.Null(workItem.CompletedAt);
            Assert.DoesNotContain(events.Published, e => e is ExecutionCompleted);
            Assert.Contains(workItem.Comments, c => c.Body.Contains("Exact invoice ID: 2884", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task AlreadyResolvedCompletesWithoutCreatingAPlan()
    {
        var workItem = DomainWorkItem.CreateFromInbound("Reply to Rosie.", "Reply to Rosie", Now);
        var invocationService = new StubInvocationService();
        var events = new RecordingEventPublisher();
        var service = CreateService(
            workItem,
            new PlannerResult(
                PlanningDisposition.AlreadyResolved,
                "The newly captured sent email contains the requested reply.",
                EmptyPlan(),
                null,
                Receipt()),
            invocationService,
            events);

        await service.PlanAsync(workItem.Id, CancellationToken.None);

        Assert.Equal(WorkItemStatus.Completed, workItem.Status);
        Assert.Empty(workItem.Plans);
        var completion = Assert.IsType<WorkItemCompletion>(workItem.Completion);
        Assert.Equal(WorkItemCompletionKind.PlanningResolution, completion.Kind);
        Assert.Equal(invocationService.Invocation.Id, completion.AgentInvocationId);
        Assert.True(invocationService.Completed);
        var resolved = Assert.IsType<WorkItemResolvedDuringPlanning>(events.Published[^1]);
        Assert.Equal("The newly captured sent email contains the requested reply.", resolved.Reason);
    }

    [Fact]
    public async Task NoLongerRelevantDiscardsWithoutCreatingAPlan()
    {
        var workItem = DomainWorkItem.CreateFromInbound("Arrange an optional meeting.", null, Now);
        var invocationService = new StubInvocationService();
        var service = CreateService(
            workItem,
            new PlannerResult(
                PlanningDisposition.NoLongerRelevant,
                "The latest context says the meeting is no longer needed.",
                EmptyPlan(),
                null,
                Receipt()),
            invocationService);

        await service.PlanAsync(workItem.Id, CancellationToken.None);

        Assert.Equal(WorkItemStatus.Discarded, workItem.Status);
        Assert.Empty(workItem.Plans);
        Assert.Equal("Planning agent", workItem.DiscardedFrom);
        Assert.Equal("The latest context says the meeting is no longer needed.", workItem.DiscardReason);
        Assert.Equal(invocationService.Invocation.Id, workItem.DiscardInvocationId);
        Assert.True(invocationService.Completed);
    }

    [Fact]
    public async Task UserInputRequiredStoresQuestionWithoutCreatingAPlan()
    {
        var workItem = DomainWorkItem.CreateFromInbound("Schedule the proposed meeting.", null, Now);
        var invocationService = new StubInvocationService();
        var events = new RecordingEventPublisher();
        var service = CreateService(
            workItem,
            new PlannerResult(
                PlanningDisposition.UserInputRequired,
                null,
                EmptyPlan(),
                new PlanningQuestionDraft(
                    "How should the conflict be handled?",
                    "Both offered times overlap another meeting.",
                    [
                        new PlanningQuestionOptionDraft("Ask for alternatives", "Do not select either time."),
                        new PlanningQuestionOptionDraft("Use Tuesday", "Reschedule the conflicting meeting.")
                    ]),
                Receipt()),
            invocationService,
            events);

        await service.PlanAsync(workItem.Id, CancellationToken.None);

        Assert.Equal(WorkItemStatus.AwaitingUserInput, workItem.Status);
        Assert.Empty(workItem.Plans);
        var question = Assert.IsType<PlanningQuestion>(workItem.PendingPlanningQuestion);
        Assert.Equal("How should the conflict be handled?", question.Prompt);
        Assert.Equal(2, question.Options.Count);
        Assert.Equal(invocationService.Invocation.Id, question.PlanningInvocationId);
        Assert.True(invocationService.Completed);
        var asked = Assert.IsType<PlanningQuestionAsked>(events.Published[^1]);
        Assert.Equal(question.Id, asked.QuestionId);
        Assert.Equal("How should the conflict be handled?", asked.Prompt);
    }

    [Theory]
    [InlineData("Todoist", PlanningDisposition.NoLongerRelevant, WorkItemStatus.Discarded)]
    [InlineData("Todoist", PlanningDisposition.AlreadyResolved, WorkItemStatus.NeedsAttention)]
    [InlineData(null, PlanningDisposition.NoLongerRelevant, WorkItemStatus.NeedsAttention)]
    [InlineData(null, PlanningDisposition.AlreadyResolved, WorkItemStatus.NeedsAttention)]
    public async Task HumanTodoistAssessmentCanEndWithoutCompletingTheTaskButInternalWorkNeedsProgress(
        string? provider, PlanningDisposition disposition, WorkItemStatus expected)
    {
        var task = new AgentTask { Title = "Collect parcel", Instructions = "Collect parcel 123",
            Checklist = [new() { Text = "Parcel collected" }], OccurrenceAt = Now,
            ExternalSource = provider is null ? null : new() { Provider = provider, TaskId = "123", DueAt = Now } };
        var workItem = DomainWorkItem.CreateFromInbound(task.Instructions, task.Title, Now);
        workItem.AgentTaskId = task.Id;
        task.WorkItemIds.Add(workItem.Id);
        var service = CreateService(workItem, new PlannerResult(disposition,
            "Human collection remains open; there is no useful current action or justified follow-up check.",
            EmptyPlan(), null, Receipt()), new StubInvocationService(), tasks: new ReadOnlyRepository<AgentTask>([task]));

        await service.PlanAsync(workItem.Id, CancellationToken.None);

        Assert.Equal(expected, workItem.Status);
        Assert.Null(task.CompletedAt);
        Assert.Null(task.NextRunAt);
        Assert.False(Assert.Single(task.Checklist).IsCompleted);
        Assert.Empty(workItem.Plans);
        if (provider is not null) Assert.True(task.ExternalSource!.IsActive);
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("context")]
    [InlineData("reject")]
    [InlineData("reopen")]
    [InlineData("replan")]
    [InlineData("restore")]
    public async Task PersistedPlanningSurvivesPageCancellationAndStillUsesHostShutdownToken(string action)
    {
        using var page = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var lifetime = new TestApplicationLifetime(stopping.Token);
        var workItem = DomainWorkItem.CreateFromInbound("Arrange a call.", null, Now);
        var plan = new WorkItemPlan { Id = "plan", WorkItemId = workItem.Id,
            WorkItemRevision = workItem.Revision, PlanNumber = 1, Summary = "Arrange a call.", CreatedAt = Now };
        if (action is "reject" or "replan") workItem.ApplyPlan(plan, Now);
        if (action == "restore") workItem.Discard(Now);
        if (action == "reopen") workItem.CompleteDuringPlanning("Previously resolved.", "old-invocation", Now);
        if (action == "answer") workItem.RequestUserInput(new PlanningQuestion
        {
            Id = "question", WorkItemRevision = workItem.Revision, Prompt = "Which time?",
            PlanningAttemptNumber = workItem.ReservePlanNumber(Now),
            PlanningInvocationId = "old-invocation", CreatedAt = Now,
            Options = [new() { Id = "tomorrow", Label = "Tomorrow" }, new() { Id = "later", Label = "Later" }]
        }, Now);
        var repository = new RepositoryStub<DomainWorkItem>([workItem]);
        var events = new RecordingEventPublisher(() => page.Cancel());
        var planner = new CancellationCheckingPlanner(stopping.Token);

        switch (action)
        {
            case "answer":
                await new AnswerPlanningQuestionUsecaseHandler(repository, planner, events, TimeProvider.System, lifetime)
                    .Handle(new(workItem.Id, "question", "tomorrow", null), page.Token);
                Assert.Equal("Tomorrow", Assert.Single(workItem.PlanningDecisions).Answer);
                break;
            case "context":
                await new AddWorkItemContextUsecaseHandler(repository, planner, events, TimeProvider.System, lifetime)
                    .Handle(new(workItem.Id, "Use tomorrow."), page.Token);
                break;
            case "reject":
                await new RejectWorkItemPlanUsecaseHandler(repository, planner, events, TimeProvider.System, lifetime)
                    .Handle(new(workItem.Id, plan.Id, workItem.Revision, "Choose another time."), page.Token);
                break;
            case "reopen":
                await new ReopenCompletedWorkItemUsecaseHandler(repository, planner, events, TimeProvider.System, lifetime)
                    .Handle(new(workItem.Id, "Still unfinished."), page.Token);
                break;
            case "replan":
                await new ReplanWorkItemUsecaseHandler(repository, planner, events, TimeProvider.System, lifetime)
                    .Handle(new(workItem.Id), page.Token);
                break;
            case "restore":
                await new RestoreWorkItemUsecaseHandler(repository, planner, events, TimeProvider.System, lifetime)
                    .Handle(new(workItem.Id), page.Token);
                break;
        }

        Assert.True(page.IsCancellationRequested);
        Assert.True(planner.Completed);
        Assert.Equal(WorkItemStatus.Planning, workItem.Status);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    public async Task CancelledPlanningBecomesRecoverableWithoutOverwritingNewerWork(int supersession, bool beforeInvocation)
    {
        var superseded = supersession != 0;
        using var cancellation = new CancellationTokenSource();
        var workItem = DomainWorkItem.CreateFromInbound("Arrange a call.", null, Now);
        var invocations = new StubInvocationService();
        var events = new RecordingEventPublisher();
        void Cancel()
        {
            if (supersession == 1) workItem.AddContext("New planning request.", Now.AddMinutes(2));
            if (supersession == 2) workItem.ReservePlanNumber(Now.AddMinutes(2));
            cancellation.Cancel();
        }
        var service = new WorkItemPlanningService(new RepositoryStub<DomainWorkItem>([workItem]),
            new StubAgentRuntime(null, beforePlanning: Cancel),
            new StubPromptBuilder(beforeInvocation ? Cancel : null), invocations, events,
            new StubAutomaticApprovalService(), new FixedTimeProvider(Now.AddMinutes(1)),
            NullLogger<WorkItemPlanningService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PlanAsync(workItem.Id, cancellation.Token));

        Assert.Equal(superseded ? WorkItemStatus.Planning : WorkItemStatus.NeedsAttention, workItem.Status);
        Assert.Equal(!beforeInvocation, invocations.Failed);
        Assert.False(invocations.Completed);
        Assert.Equal(!superseded, events.Published.Any(e => e is PlanningFailed));
        if (!superseded) Assert.Contains(workItem.Comments, c => c.Body == WorkItemErrors.InterruptedPlanning);
    }

    [Fact]
    public async Task StartupRecoversPlanningWithOrWithoutAnInvocationAndPreservesSavedDecisions()
    {
        var item = DomainWorkItem.CreateFromInbound("Arrange a call.", null, Now);
        item.LatestPlanningFeedback = "Use tomorrow.";
        item.Comments.Add(new() { Id = "decision", Body = "Use tomorrow.", CreatedAt = Now });
        var invocation = new AgentInvocation { Id = "abandoned", WorkItemId = item.Id,
            Profile = "Planning", Status = AgentInvocationStatus.Running, StartedAt = Now };
        var events = new RecordingEventPublisher();
        var runningInvocations = new List<AgentInvocation> { invocation };
        var invocationRepository = new RepositoryStub<AgentInvocation>(runningInvocations);
        await new InterruptedPlanningInitializer(new RepositoryStub<DomainWorkItem>([item]), invocationRepository,
            new FixedTimeProvider(Now.AddMinutes(1)), events).InitializeAsync(new ConfigurationBuilder().Build());

        Assert.Equal(WorkItemStatus.NeedsAttention, item.Status);
        Assert.Equal(AgentInvocationStatus.Failed, invocation.Status);
        Assert.Equal(Now.AddMinutes(1), invocation.FinishedAt);
        Assert.Equal("Use tomorrow.", item.LatestPlanningFeedback);
        Assert.Contains(item.Comments, c => c.Id == "decision");
        Assert.IsType<PlanningFailed>(events.Published.Last());
        item.Replan(Now.AddMinutes(2));
        runningInvocations.Clear();
        await new InterruptedPlanningInitializer(new RepositoryStub<DomainWorkItem>([item]), invocationRepository,
            new FixedTimeProvider(Now.AddMinutes(3)), events).InitializeAsync(new ConfigurationBuilder().Build());
        Assert.Equal(WorkItemStatus.NeedsAttention, item.Status);
    }

    private sealed class TestApplicationLifetime(CancellationToken stopping) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => throw new NotSupportedException();
    }

    private sealed class CancellationCheckingPlanner(CancellationToken expected) : IWorkItemPlanningService
    {
        public bool Completed { get; private set; }
        public Task PlanAsync(string workItemId, CancellationToken cancellationToken)
        {
            Assert.Equal(expected, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Completed = true;
            return Task.CompletedTask;
        }
    }

    private static WorkItemPlanningService CreateService(
        DomainWorkItem workItem,
        PlannerResult result,
        StubInvocationService invocationService,
        RecordingEventPublisher? events = null,
        IReadOnlyRepository<AgentTask>? tasks = null) => new(
            new RepositoryStub<DomainWorkItem>([workItem]),
            new StubAgentRuntime(result),
            new StubPromptBuilder(),
            invocationService,
            events ?? new RecordingEventPublisher(),
            new StubAutomaticApprovalService(),
            new FixedTimeProvider(Now.AddMinutes(1)),
            NullLogger<WorkItemPlanningService>.Instance, tasks);

    private static PlanDraft EmptyPlan() => new(null, string.Empty, [], [], []);

    private static AgentReceipt Receipt() => new("Test", "test-model", "completion-1", "{}");

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubAgentRuntime(PlannerResult? result, ExecutionResult? executionResult = null,
        Action? beforePlanning = null) : IAgentRuntime
    {
        public int ExecutionCalls { get; private set; }
        public Task<IntakeResult> ClassifyAsync(
            IntakeRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PlannerResult> PlanAsync(
            PlannerRequest request,
            CancellationToken cancellationToken = default)
        {
            beforePlanning?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result!);
        }

        public Task<ExecutionResult> ExecuteAsync(
            ExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            ExecutionCalls++;
            return Task.FromResult(executionResult ?? throw new NotSupportedException());
        }

        public Task<AutomaticApprovalResult> AssessAutomaticApprovalAsync(
            AutomaticApprovalRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubPromptBuilder(Action? beforePlanning = null) : IAgentPromptBuilder
    {
        private static readonly ToolCatalogSnapshot EmptyCatalog = new("empty", "{}", []);

        public Task<IntakeAgentPrompt> BuildIntakeAsync(
            string inboundEventId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PlanningAgentPrompt> BuildPlanningAsync(
            string workItemId,
            CancellationToken cancellationToken)
        {
            beforePlanning?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new PlanningAgentPrompt(
                "Plan the work.",
                new AgentRunConfiguration("test-model", "medium"),
                EmptyCatalog,
                EmptyCatalog,
                Array.Empty<Playbook>(),
                AgentConfiguration.DocumentId,
                Now));
        }

        public Task<ExecutionAgentPrompt> BuildExecutionAsync(
            string workItemId,
            int workItemRevision,
            string planId,
            CancellationToken cancellationToken,
            AgentStage stage = AgentStage.Execution) => Task.FromResult(new ExecutionAgentPrompt(
                "Execute the exact plan.", new AgentRunConfiguration("test-model", "medium"), EmptyCatalog));

        public Task<AutomaticApprovalAgentPrompt> BuildAutomaticApprovalAsync(
            string workItemId,
            int workItemRevision,
            string planId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubAutomaticApprovalService : IWorkItemAutomaticApprovalService
    {
        public Task AssessAsync(string workItemId, string planId, int workItemRevision,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubInvocationService : IAgentInvocationService
    {
        public AgentInvocation Invocation { get; } = new()
        {
            Id = "planning-invocation-1",
            Profile = "Planning",
            Status = AgentInvocationStatus.Running
        };

        public bool Completed { get; private set; }

        public bool Failed { get; private set; }

        public Task<AgentInvocation> StartAsync(
            AgentInvocationStart request,
            CancellationToken cancellationToken) => Task.FromResult(Invocation);

        public Task CompleteAsync(
            string agentInvocationId,
            AgentReceipt receipt,
            CancellationToken cancellationToken)
        {
            Assert.Equal(Invocation.Id, agentInvocationId);
            Completed = true;
            return Task.CompletedTask;
        }

        public Task FailAsync(
            string agentInvocationId,
            AgentInvocationStatus status,
            string error,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Failed = true;
            Invocation.Status = status;
            Invocation.Error = error;
            return Task.CompletedTask;
        }
    }

    private sealed class RepositoryStub<T>(IReadOnlyList<T> items) : IRepository<T> where T : IItemWithId
    {
        public Task<T?> GetByIdAsync(
            string id,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => Task.FromResult(items.FirstOrDefault(item => item.Id == id));

        public Task UpdateAsync(
            T entity,
            CancellationToken cancellationToken = default,
            string? tenantId = null) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; }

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
            string? tenantId = null) => Task.FromResult(items);

        public Task<IReadOnlyList<TResult>> ListAsync<TResult>(
            IListSpecification<T, TResult> specification,
            CancellationToken cancellationToken = default,
            string? tenantId = null) => Task.FromResult<IReadOnlyList<TResult>>(items.Cast<TResult>().ToList());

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

    private sealed class RecordingEventPublisher(Action? onPublish = null) : IWorkItemEventPublisher
    {
        public List<WorkItemEvent> Published { get; } = [];

        public Task PublishAsync(DomainWorkItem workItem)
        {
            Published.AddRange(workItem.DequeueEvents());
            onPublish?.Invoke();
            return Task.CompletedTask;
        }
    }
    private sealed class ReadOnlyRepository<T>(IReadOnlyList<T> items) : IReadOnlyRepository<T>
        where T : IItemWithId
    {
        public Task<T?> GetByIdAsync(
            string id,
            CancellationToken cancellationToken = default,
            string? tenantId = null) =>
            Task.FromResult(items.SingleOrDefault(item => item.Id == id));

        public Task<IReadOnlyList<T>> GetByIdsAsync(
            IReadOnlyList<string> ids,
            CancellationToken cancellationToken = default,
            string? tenantId = null) =>
            Task.FromResult<IReadOnlyList<T>>(items.Where(item => ids.Contains(item.Id)).ToList());

        public Task<T?> GetBySpecAsync(
            ISpecification<T> specification,
            CancellationToken cancellationToken = default,
            string? tenantId = null) =>
            throw new NotSupportedException();

        public Task<TResult?> GetBySpecAsync<TResult>(
            ISpecification<T, TResult> specification,
            CancellationToken cancellationToken = default,
            string? tenantId = null) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<T>> ListAsync(
            CancellationToken cancellationToken = default,
            string? tenantId = null) =>
            Task.FromResult(items);

        public Task<IReadOnlyList<T>> ListAsync(
            IListSpecification<T> specification,
            CancellationToken cancellationToken = default,
            string? tenantId = null) =>
            Task.FromResult(items);

        public Task<IReadOnlyList<TResult>> ListAsync<TResult>(
            IListSpecification<T, TResult> specification,
            CancellationToken cancellationToken = default,
            string? tenantId = null) =>
            throw new NotSupportedException();

        public Task<int> CountAsync(
            CancellationToken cancellationToken = default,
            string? tenantId = null) =>
            Task.FromResult(items.Count);
    }
}
