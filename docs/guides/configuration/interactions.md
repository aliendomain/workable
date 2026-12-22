# Configuration Interactions

Most configuration options are easy to reason about in isolation. A few become more important when they are combined because one option changes the lifecycle point that another option observes.

For configuration source order, precedence, and override rules that apply before these interactions, see [Work Configuration](README.md).

This page does not describe one standalone configuration object. It describes the behavior that appears when multiple configuration facets are combined.

[Checkpoint and approval settings](worker-lifecycle.md) require durable queueing. Worker recurrence and application checkpoints are mutually exclusive. A suspension can save a checkpoint atomically.

## Settings

| Interaction | Settings involved | Description |
| --- | --- | --- |
| `Recurrence` and `Concurrency` | `WorkRecurrenceConfiguration`, `WorkCoordinationConfiguration.Concurrency` | Waiting recurring workers still hold concurrency capacity. |
| `Recurrence` and `TransientRetry` | `WorkRecurrenceConfiguration`, `WorkTransientRetryConfiguration` | Retry attempts happen inside the recurring worker lifecycle before recurrence decides whether to continue. |
| `Start` and `Recurrence` | `WorkStartConfiguration`, `WorkRecurrenceConfiguration` | Queue waits target worker lifecycle points, not single iterations. |
| `Start` and `Concurrency` | `WorkStartConfiguration`, `WorkCoordinationConfiguration.Concurrency` | Deferred start changes how long queueing waits before returning. |
| `Idempotency` and `Recurrence` | `WorkCoordinationConfiguration.Idempotency`, `WorkRecurrenceConfiguration` | Recurring workers keep their subject across iterations and can continue blocking duplicates while waiting. |
| `Queue Durability` and `Idempotency` | `WorkCoordinationConfiguration.Durability`, `WorkCoordinationConfiguration.Idempotency` | Durable persistence and duplicate protection can share one persisted row. |
| `Queue Durability` and `Concurrency` | `WorkCoordinationConfiguration.Durability`, `WorkCoordinationConfiguration.Concurrency` | Persistence-backed concurrency is enforced while durable rows are claimed. |
| `Durable Completion` and transactions | `WorkCoordinationConfiguration.Durability` | Successful business work and Workable final cleanup can be committed together. |
| `Failed-worker handling` and `Recurrence` | `WorkFailedWorkerConfiguration`, `WorkRecurrenceConfiguration` | Failed-worker auto-cancel is supported only for non-recurring work. |
| `Retention` and failure states | `WorkRetentionConfiguration`, `WorkSystemRetentionConfiguration` | Final-worker retention does not automatically purge failed or interrupted workers. |
| `Logging` and service lifetimes | `WorkLoggingConfiguration` | Log capture depends on the logger instances used during execution. |
| Reconfiguration and versions | `WorkerReconfiguration`, `WorkDefinitionReconfiguration` | Reconfiguration is optimistic and requires the current version. |

## Recurrence And Concurrency

A recurring worker is one worker that executes multiple iterations. Between iterations, the worker enters `Waiting` until the recurrence interval elapses or `Push` starts the next iteration.

`Waiting` recurring workers count against concurrency capacity. This is true for every `WorkConcurrencyBlockingMode` because the recurring worker is still active and has reserved the right to continue its next iteration.

With `WorkConcurrencyScope.PerDefinition` and `MaximumCapacity` set to `1`, one recurring worker can keep later workers for the same definition queued or rejected while it waits between iterations. The result depends on `LimitReachedBehavior`.

- `Ignore` rejects later queue requests when the recurring worker holds capacity.
- `DeferStart` accepts later queue requests and leaves them queued until capacity becomes available.

Use `WorkConcurrencyScope.PerSubject` or `WorkConcurrencyScope.PerConcurrencyKey` when separate subjects or keys should have separate capacity. Increase `MaximumCapacity` when multiple workers in the same concurrency group should run or wait at the same time.

## Recurrence And Transient Retry

Transient retry creates additional worker iterations. If an execution attempt throws a transient exception, Workable records the failed iteration, moves the worker to `Retrying` for the retry backoff, and starts another iteration when the backoff completes.

When a retry succeeds, recurrence records a successful iteration. When retries are exhausted, recurrence records a failed iteration and then applies `ContinueAfterFailure` and `CircuitBreakerFailureThreshold`.

A live occurrence keeps the retry budget and interval it started with. Changing either setting leaves an armed deadline in place. The next occurrence uses the updated settings. Disabling recurrence ends a recurrence wait, but a worker in `Retrying` still waits for its current backoff. Use `Push` to run that retry early.

Pausing or canceling during backoff clears the pending retry number and deadline. Starting a paused worker begins a fresh attempt. A delayed callback from the previous execution cannot start that attempt or shorten its next wait. When pause or cancellation wins while an executor is returning, the runtime reports that outcome and suppresses retry, recurrence wait and circuit-open events for the late result.

Because retries and recurrence both operate inside one worker lifecycle, `IWorkerHandle.WaitForCompletion(...)` does not return on the first failed attempt. It returns only when the worker reaches a terminal completion state.

## Start And Recurrence

In-memory start policies can wait for worker lifecycle points. [Durable enqueue](start.md#durable-acceptance) returns at acceptance.

With in-memory recurring work, `StartAndReturnAfterCompleted` waits until the recurring worker reaches a completion state. It does not return after the first successful iteration. A recurring worker can continue indefinitely, so a queue call using `StartAndReturnAfterCompleted` can also wait indefinitely unless recurrence stops through cancellation, shutdown interruption, pause, reconfiguration, circuit breaker behavior, or another terminal outcome.

The same is true for `IWorkerHandle.WaitForCompletion(...)`. A recurring worker handle can remain incomplete indefinitely until the worker leaves the recurring lifecycle.

For recurring work, `StartAndReturnAfterAccepted` is usually the most natural fire-and-observe policy. For in-memory work, `StartAndReturnAfterStarted` waits for the first start or an earlier completion.

## Start And Concurrency

Start configuration controls when queueing returns to the caller. Concurrency can delay the lifecycle point the start policy is waiting for.

With `StartAndReturnAfterStarted`, an in-memory queue call waits until the worker starts or reaches an earlier completion. If concurrency defers the worker, the queue call waits while the worker remains queued. With `StartAndReturnAfterCompleted`, the queue call waits through deferred start and execution.

With `DoNotStart`, queueing accepts the worker but leaves it queued. Concurrency capacity is reserved when the worker is started, not when the worker is accepted.

After an operator starts a durable worker, a recovered retry continues at its saved deadline subject to available capacity. A newly queued `DoNotStart` worker still waits for a start command. See [worker recovery](worker-lifecycle.md).

Manual start honors `OverrideBehavior`.

- `Strict` requires capacity before a manual start can move the worker to execution.
- `Flexible` allows a manual start to override local capacity. SQL execution reservations still require a free slot.

## Idempotency And Recurrence

Idempotency uses `WorkSubjectId` to prevent duplicate work for the same definition and subject. A recurring worker keeps the same worker identity and subject across iterations, including while it is `Waiting`.

When idempotency is enabled, a recurring worker blocks another worker with the same definition and subject while it is queued, running, waiting, pausing, paused, canceling, completed, or failed. A canceled worker does not block a new worker for the same subject. In memory, an interrupted worker also does not block a new worker after restart; with durable queueing, the retained durable row still represents replayable work until that row is completed or explicitly canceled.

## Durable Queue And Idempotency

Durable queueing persists accepted work before returning from enqueue. It does not imply duplicate-subject protection. Idempotency is controlled only by idempotency configuration.

When durable queueing and persistence-backed idempotency are both enabled, the persistence provider owns the duplicate check. SQL Server stores the durable queue row in `workable.WorkQueueEntries` and the payload/idempotency reservation in `workable.WorkEntries`, protected by a filtered unique index on work system, definition, and subject.

SQL Server persistence-backed idempotency is implemented and usable with or without durable queueing. Without durable queueing, it writes an idempotency-only row. With durable queueing, the durable queue insert also creates the idempotency reservation in the same database write. Completed and explicitly canceled workers delete the row; failed workers keep the row for inspection and duplicate protection until they are completed or canceled.

Caller-owned enqueue transactions are only supported with durable queueing. If persistence-backed idempotency is enabled without `QueueDurably()`, a queue request that supplies a persistence transaction is rejected because Workable would otherwise have to materialize and possibly start the in-memory worker before the idempotency reservation transaction commits.

Queue durable work without idempotency for at-least-once acceptance:

```csharp
configuration.QueueDurably();
```

Add persistence-backed idempotency when durable acceptance should reject duplicate subjects:

```csharp
configuration
    .QueueDurably()
    .RejectDuplicateSubjects();
```

Durable queueing selects persistent coordination storage. If idempotency is enabled in the same configuration, duplicate detection is persistence-backed automatically. A local duplicate check cannot coordinate with durable rows written by another process or by the same process after restart, so Workable no longer models durable queueing with local idempotency as a separate shape.

## Durable Queue And Concurrency

Local concurrency coordinates inside one work system process. It is still useful for ordinary in-memory work and for single-process durable workers.

Persistence-backed concurrency is for durable work shared by multiple runtimes. SQL Server normally enforces the limit when claiming rows. A fresh manual worker can be claimed for control without occupying an execution slot. It competes for a slot at explicit start, including after approval or a change of owner. Previously started retries and recurring waits still count against capacity. That means competing servers sharing the same work system name, definition name, and concurrency scope cannot both start work for a full concurrency group.

The built-in SQL Server provider returns unused execution capacity when a host skips a ready worker during [application upgrade recovery](worker-lifecycle.md#changing-application-versions). The lease still prevents immediate replay of the rejected worker. Other workers in the same group can use the returned slot. For a durable workflow child the host checks the parent and lease again at execution. A child that loses permission while waiting for capacity cannot use an earlier read to start. If a validation error prevents execution the SQL provider attempts to release the unused reservation under that same lease.

The supported persistence-backed concurrency shape is:

- `QueueDurably()` must be enabled.
- `blockingMode` must be `WorkConcurrencyBlockingMode.WhileExecuting`.
- `limitReachedBehavior` must be `WorkConcurrencyLimitReachedBehavior.DeferStart`.

```csharp
configuration
    .QueueDurably()
    .LimitConcurrency(
        maximumCapacity: 1,
        scope: WorkConcurrencyScope.PerConcurrencyKey,
        blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
        limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
```

Completed workers and explicitly canceled workers release durable concurrency by deleting the durable row. Failed workers are retained for inspection, but they do not continue holding `WhileExecuting` persistence-backed capacity after failure retention clears the execution bucket. Shutdown interruption is not explicit cancellation; interrupted durable work remains replayable after its lease expires.

## Durable Completion And Transactions

`CompleteDurably()` is an opt-in guarantee for work whose business data and Workable completion record must commit together.

The reason is replay safety. If executor code commits a durable business write but Workable does not durably complete the worker row, replay can run the worker again even though the business side effect already happened.

Think of:

- creating an invoice row
- capturing a payment record
- writing an outbox message that must exist exactly once

`CompleteDurably()` keeps "my durable business side effect happened" and "Workable is durably done with this worker" inside the same transaction boundary.

Workable does not create the developer's transaction. Executor code creates the transaction, performs business writes, calls `IWorkExecutionContext.CompleteDurably(...)` with the persistence transaction, then commits. If the transaction rolls back, the business write and Workable durable completion roll back together.

If durable completion is enabled and executor code returns success without calling `CompleteDurably(...)`, Workable fails the execution instead of marking it completed. That failure is intentional because otherwise the durable row could be replayed even though the in-memory execution reported success.

Durable completion requires durable queueing or persistent coordination with idempotency enabled, and it is not supported for recurring work.

For workflow children, the provider must support [transactional receipts](queue-durability.md#transactional-workflow-results). A transactional `DispatchEach` source must supply its result before commit. A committed receipt takes precedence over a late execution error or retry request.

## Retention And Failure

Retention applies to final workers. Final workers are `Completed` and `Canceled`, so automatic purge uses the configured retention interval and asynchronously enforced final-worker count targets for those states.

Failed and interrupted workers remain available for inspection and control because they are not final. Failed workers can be started again or canceled. Interrupted durable work can be replayed by the durable queue reader after lease expiry, or explicitly canceled through the worker API when it is materialized. Neither state is automatically purged by final-worker retention.

When failed-worker auto-cancel is enabled, Workable transitions the failed worker through the normal `Cancel` path after the configured delay. That makes the worker final, and final-worker retention can then purge it later using the existing retention interval and count-target rules.

## Failed-Worker Handling And Recurrence

Recurring workers already have their own failure flow through `ContinueAfterFailure`, retry, waiting, and circuit-breaker behavior. Because of that, failed-worker auto-cancel is not supported for recurring work.

Workable rejects any configuration that combines enabled recurrence with `WorkFailedWorkerHandling.AutoCancel`, whether the configuration comes from registration, queue-time overrides, or runtime worker reconfiguration.

## Logging And Service Lifetimes

Workable captures logs through decorated `ILogger<>` instances while worker execution is active. Executors and scoped or transient services created for that execution receive the decorated logger and can publish `worker.log` events.

Services that already hold a logger created outside worker execution keep that logger instance. If that logger is used later during worker execution and it is the Workable-decorated logger, it can still observe the active worker context. If it is a logger instance created outside Workable's service-provider decoration, Workable does not capture it.

## Reconfiguration And Worker Versions

Runtime reconfiguration requires the current `WorkerVersion`. Any state-changing operation can advance the worker revision, including lifecycle transitions, actions, completion, and reconfiguration.

When a caller receives a conflict outcome, it should read the worker again and decide whether the requested reconfiguration still makes sense for the current state and version.
