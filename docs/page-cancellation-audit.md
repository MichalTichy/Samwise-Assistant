# Page cancellation audit

This audit follows every user action in `Samwise.Web/Pages`, from the page to its use case and any persisted continuation. The failure being checked is a page-owned cancellation token abandoning accepted agent work while its Work Item remains `Planning`.

| Page or action | Finding | Result |
| --- | --- | --- |
| Work Item details: answer, context, reject, replan, restore, reopen | Planning continued with the component token after the new state had been persisted. Navigation could cancel it and leave `Planning` indefinitely. | All six use cases switch to `IHostApplicationLifetime.ApplicationStopping` after persistence. |
| Discarded Work Items: restore | Uses the same restore handler and had the same failure. | Covered by the restore-handler fix. |
| Inbox: retry/reprocess | Persisted `Pending`, then ran intake and planning inline with the component token. Cancellation after intake committed could leave a new Work Item in `Planning`. | Persist the retry and enqueue it through `IInboundEventProcessingQueue`. The existing worker owns execution, deduplication and pending-input recovery. |
| Work Item details: approve/retry execution | Already switches to the application stopping token after accepted approval/retry. | Existing behavior and regression coverage retained. |
| Home: manual input | Persists the input and enqueues it; no page-owned inference. | No equivalent stranded continuation. |
| Board/details: discard | One persisted domain transition; no agent continuation. | No equivalent stranded continuation. |
| Email inputs: process unread | Captures each message into the background queue. Cancellation can stop the import, but captured messages remain queued; source identifiers deduplicate later imports. | Keep cancellation and existing account processing locks. |
| Teams inputs: process now | Captures inputs into the same queue and advances the checkpoint only after capture. Recapture deduplicates source events. | Keep cancellation and the existing processing lock. |
| Todoist source: synchronize | Does not run inference inline. Task and pending-plan changes commit together; source identity/fingerprints support subsequent synchronization. | Keep cancellation and existing synchronization lock. |
| Tasks/routines: save and materialize | No component cancellation token is passed to the sender. Related persisted changes use a transaction and background dispatch is independent. | No equivalent page-cancellation failure. |
| Agent settings, playbooks, input configuration, notification settings | Save/delete operations have no accepted agent continuation. Reads, connection tests and catalog loading may be cancelled when their page goes away. | Preserve page-owned cancellation. |
| Microsoft account authorization | Device-code polling has its own expiring session; page cancellation does not leave a Work Item in `Planning`. | No equivalent stranded continuation. |
| Login/password change | Identity operations do not use the component token and do not start an agent workflow. | No equivalent stranded continuation. |
| Owner registration | Owner creation is transactional; an existing owner closes registration even if the request disconnects after commit. | No equivalent stranded continuation. |
| Original input, agent activity, automatic-execution report, error/not-found pages | Display/query-only pages. | No accepted agent work to abandon. |

## Interrupted planning

`WorkItemPlanningService` now persists `NeedsAttention` with an uncancelled cleanup token when its current attempt is cancelled. It checks revision, status and planning-attempt number so cleanup cannot overwrite newer work.

`InterruptedPlanningInitializer` runs before the single web process accepts work. It changes abandoned `Planning` items to `NeedsAttention`, preserves context and decisions, and closes their running planning invocation records as failed. Each item and its invocation updates commit together before notification. It does not rerun effects or executions. This covers older abandoned items and a hard shutdown that prevented cancellation cleanup.

## Verification

Regression coverage checks all six accepted planning actions after page cancellation, cancellation before and after invocation creation, preservation of a newer revision or planning attempt, startup recovery with and without an invocation, and Inbox retries after cancellation. PostgreSQL integration coverage checks multiple interrupted items, repeated startup recovery, preserved history, and unchanged approval/execution states.

Read cancellation is intentionally retained in `AppComponentBase`. Changing its sender globally would also change unrelated reads, settings and connection operations; accepted workflow continuation is owned by the relevant handler or background worker instead.
