namespace Samwise.Domain.WorkItems.Events;

public sealed record PlanRequiresHumanReview(
    string WorkItemId,
    string WorkItemTitle,
    DateTimeOffset OccurredAt,
    string PlanId,
    int PlanNumber,
    string Reason) : WorkItemEvent(WorkItemId, WorkItemTitle, OccurredAt);
