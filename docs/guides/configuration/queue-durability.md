# Queue Durability

Queue durability persists accepted work outside the in-memory work process. Durable workers are written to a host-configured durable queue store first, then a queue reader claims committed rows and accepts them into the normal Workable worker pipeline.

For configuration source order, precedence, and override rules that apply to every configuration facet, see [Work Configuration](README.md).

`QueueDurably()` selects persistent coordination storage automatically. It does not enable idempotency by itself. `CompleteDurably()` enables transaction-bound completion and also requires persistent coordination.

Durable enqueue returns after the store accepts the write, even with `ReturnAfterStarted()` or `ReturnAfterCompleted()`. Commit any caller-owned transaction before waiting. See [durable acceptance](start.md#durable-acceptance) for handle locality and cancellation.

## Settings

| Setting | Default | Description |
| --- | --- | --- |
| `IsEnabled` | `false` | Enables durable queue persistence for accepted work. |
| `CompleteDurably` | `false` | Requires executor code to complete the persisted Workable row inside a developer-owned transaction before returning success. |
| `FallbackPollingInterval` | `TimeSpan.FromSeconds(5)` | Polling interval used when durable work cannot be discovered by an immediate local signal. Must be at least one second when durable queueing is enabled. |

## Related Queue-Time Option

| Setting | Default | Description |
| --- | --- | --- |
| `WorkerOptions.QueueDurabilityTransaction` | `null` | Optional caller-owned persistence transaction that lets durable enqueue acceptance join the caller's transaction. |

## Attribute Configuration

`WorkQueueDurabilityAttribute` declares default durable queue behavior on the executor type.

```csharp
[WorkQueueDurability]
public sealed class CapturePaymentWork : IWorkExecutor
{
    public Task<WorkExecutionResult> Execute(
        IWorkExecutionContext context,
        WorkInput? input,
        CancellationToken cancellationToken)
        => Task.FromResult(WorkExecutionResult.Success());
}
```

`WorkQueueDurabilityAttribute` enables durable queueing with the default fallback polling interval. Its optional `completeDurably` and `fallbackPollingSeconds` arguments can also enable durable completion or change the polling interval:

```csharp
[WorkQueueDurability(completeDurably: true, fallbackPollingSeconds: 10)]
public sealed class CapturePaymentWork : IWorkExecutor
{
    public Task<WorkExecutionResult> Execute(
        IWorkExecutionContext context,
        WorkInput? input,
        CancellationToken cancellationToken)
        => Task.FromResult(WorkExecutionResult.Success());
}
```

## Startup Configuration

At startup, the same behavior can also be configured with the convenience methods `QueueDurably` and `CompleteDurably`, or the full `UseCoordination` setter.

```csharp
services.AddWorkableSystem(builder =>
{
    builder.AddWork<CapturePaymentWork>(
        WorkDefinition.Create(
            name: "orders.capture-payment",
            description: "Capture payment for an order.",
            category: "Orders"),
        configuration => configuration.UseCoordination(
            new WorkCoordinationConfiguration
            {
                IsEnabled = true,
                Storage = WorkCoordinationStorage.Persistent,
                Durability = new WorkQueueDurabilityConfiguration
                {
                    IsEnabled = true,
                    CompleteDurably = false,
                    FallbackPollingInterval = TimeSpan.FromSeconds(5),
                },
            }));
});
```

## Queue-Time Configuration

```csharp
DbTransaction transaction = ...;
IWorkQueueDurabilityTransaction queueTransaction = ...; // Store-specific wrapper for transaction.
IWorkQueueService queue = system.Queue;

var handle = await queue.Enqueue(
    "orders.capture-payment",
    input: WorkInput.FromValue(new CapturePayment("order-123")),
    options: new WorkerOptions(
        Configuration: WorkConfiguration.Default with
        {
            Coordination = WorkCoordinationConfiguration.Default with
            {
                IsEnabled = true,
                Storage = WorkCoordinationStorage.Persistent,
                Durability = new WorkQueueDurabilityConfiguration
                {
                    IsEnabled = true,
                    CompleteDurably = false,
                    FallbackPollingInterval = TimeSpan.FromSeconds(5),
                },
            },
        },
        QueueDurabilityTransaction: queueTransaction));
```

When the caller owns that transaction, notify the local queue reader immediately after a successful commit:

```csharp
await transaction.CommitAsync(cancellationToken);
queue.NotifyDurableWorkAvailable();
```

The notification is synchronous and safe to repeat. Calls are coalesced while a wake remains pending; after the reader
consumes that wake, another call can schedule another drain. Treat it as a trusted in-process hint rather than exposing
it directly to untrusted clients. Call it only after the commit succeeds. Do not notify after rollback; that produces
needless store traffic. A notification before commit can be consumed while the durable row is still invisible, leaving
fallback polling to discover it later unless another notification arrives.

## Reconfiguration

```csharp
var worker = await system.Query.Worker(workerId)
    ?? throw new InvalidOperationException("Worker was not found.");

var outcome = await system.Workers.Reconfigure(
    worker.Version,
    new WorkerReconfiguration(
        Coordination: WorkCoordinationConfiguration.Default with
        {
            IsEnabled = true,
            Storage = WorkCoordinationStorage.Persistent,
            Durability = new WorkQueueDurabilityConfiguration
            {
                IsEnabled = true,
                CompleteDurably = true,
                FallbackPollingInterval = TimeSpan.FromSeconds(5),
            },
        }));
```

## Operational Notes

SQL Server applies required session settings within each persistence command. A durable enqueue in a caller-owned transaction preserves the caller’s session options. The caller remains responsible for commit or rollback and any settings its own SQL needs. See [SQL command compilation](../../../packages/extensions/sqlserver/README.md#sql-command-compilation-and-reader-behavior).

The durable queue reader is signal-first. When this process accepts durable work without a caller-owned transaction, it wakes its local reader and drains the database queue until empty. After committing a caller-owned transaction, call `NotifyDurableWorkAvailable()` on that system session's queue to provide the same prompt local wake-up. SQL Server durable enqueues are microbatched, and each reader drain claims configurable batches of up to 7,500 rows by default, so a long durable backlog is pulled into memory batch-by-batch instead of one row at a time.

A provider can set `WorkQueueDurabilityEntry.ReadyQueueDrained` on the final returned entry when it has verified that no other ready work was visible for this system. The default is `false`, which preserves the extra probe for custom stores. A partial batch can reflect contention or capacity limits. For unrestricted claims SQL Server reads at most one extra candidate from the ready index in definition, creation time and worker ID order. The extra worker stays unleased. Seeing one keeps the reader draining and saves a second search. Otherwise SQL Server checks for remaining visible work after leasing before reporting exhaustion. The persistent concurrency path keeps probing. The lookahead leaves the configured batch size, lease ownership and capacity limits unchanged.

The reader coalesces local notifications. A notification arriving during a claim is consumed only if the provider reported exhaustion and all identified workers were accepted in that batch. Explicit notifications, unmatched IDs and overflow of the 1,024-ID tracking bound preserve a wake-up. A failed acceptance cannot acknowledge the batch.

Polling remains as the cross-process and missed-notification fallback. If another process enqueues work, or if the caller commits without notifying the local reader, readers discover the row on the fallback polling interval. Waiting on an accepted worker handle issues one immediate reader notification but does not shorten the configured polling interval. The default fallback polling interval is five seconds and the minimum is one second.

Providers that retain failed workers recover those control-plane rows once during startup and then on a separate lease-duration interval. Ready-work notifications claim only executable `Ready` rows; they do not run failed-worker recovery queries or make retained failures executable.

Durable queueing does not imply idempotency. `QueueDurably()` persists the queue entry and gives at-least-once acceptance; execution remains recoverable with lease-based replay if a process stops before final cleanup. It also selects persistent coordination storage, so any enabled idempotency or concurrency feature in the same configuration is persistence-backed.

The database provider is configured separately from work configuration. SQL Server is provided by [`Workable.SqlServer`](../../../packages/extensions/sqlserver/README.md):

```csharp
services.AddWorkableSqlServerDurableQueue(
    connectionString,
    schemaName: "workable");
```

## Durable Completion

Durable completion is an opt-in completion guarantee for work whose successful business write and Workable final cleanup must commit together.

### Why It Exists

Without durable completion, these two facts can drift apart:

- your executor's durable business write succeeded
- Workable durably recorded that the worker is finished

That drift matters when replay would be harmful.

Consider a worker that creates an invoice row in your database and then returns success.

If the invoice insert commits but Workable never durably records completion, the durable row can be replayed later and the same worker can create a second invoice.

That leaves the system in the worst possible state:

- your business data says the work already happened
- Workable still believes the durable worker was not safely completed
- replay can perform the side effect again

`CompleteDurably()` exists to make those two durable effects commit or roll back together.

### Concrete Example

Imagine `billing.invoice.generate` writes one invoice row and must never create two invoices for the same request.

Bad sequence without durable completion:

1. executor inserts `Invoice(Id = inv-123, OrderId = order-456)`
2. executor returns `Success`
3. process crashes before Workable durably completes the worker row
4. durable replay runs the worker again
5. a second invoice is generated or the executor now hits confusing duplicate-key behavior

Good sequence with durable completion:

1. executor starts a database transaction
2. executor inserts `Invoice(Id = inv-123, OrderId = order-456)`
3. executor calls `IWorkExecutionContext.CompleteDurably(...)` inside that same transaction
4. transaction commits
5. both the invoice row and Workable durable completion commit together

If anything fails before commit, neither durable effect is finalized, so replay sees a consistent picture.

`CompleteDurably()` does not create a transaction for executor code. The executor owns the transaction, performs its business writes, asks Workable to complete the persisted row inside that transaction, and then commits:

```csharp
await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

await using var command = connection.CreateCommand();
command.Transaction = transaction;
command.CommandText = "INSERT INTO dbo.Orders (OrderId) VALUES (@OrderId)";
// add parameters and execute the business write

await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, cancellationToken);
await transaction.CommitAsync(cancellationToken);

return WorkExecutionResult.Success();
```

That sample is valuable only when the business write and the Workable durable row truly need one shared transaction boundary. If your side effects are already safely idempotent, or replaying the worker is acceptable, durable queueing may still be useful while durable completion is unnecessary.

If a worker with durable completion enabled returns a successful result without calling `IWorkExecutionContext.CompleteDurably(...)`, Workable fails the execution instead of marking the worker completed. This keeps successful Workable completion tied to the transaction boundary the developer controls. If the transaction rolls back, the business write and Workable durable completion roll back together.

Durable completion requires a persisted Workable row to complete. That row can come from durable queueing, or from persistence-backed idempotency without durable queueing.

Durable completion is not supported for recurring work yet. A successful recurring iteration is not final worker completion, and a later external stop does not happen inside the executor's transaction.

### Transactional workflow results

For a durable workflow child using `CompleteDurably`, the business write, lease-checked queue deletion and successful receipt must share one transaction. A host waiting on the join can read that receipt even if the executor never returns. A crash before commit rolls back all three changes. After lease expiry, the worker can run again under its original ID if the parent still permits execution.

When a committed parent cancellation prevents staging, roll back and propagate the conflict. The worker can then finish as canceled without being retained as an executor failure. This also applies while a running parent is waiting for acknowledgment of the saved cancellation request.

After a workflow is canceled, every unfinished child must stop. A compatible replacement with a fresh lease checks the versioned parent, graph and exact dispatch. It settles pending approvals, suspensions, checkpoint recovery, retry waits and retained failures as canceled without invoking the executor. A matching success remains completed. A replacement can also finish deleting a queue row left behind after an approval withdrawal committed. Missing or incompatible records cannot authorize execution or destructive cleanup.

Final cleanup follows [worker lifecycle retention](worker-lifecycle.md). Keep any obligation to investigate an external effect in a durable application ledger keyed by worker or operation ID. Cancellation cannot establish whether the operation happened or compensate for it. Reconcile that ledger separately without restarting the child.

When the workflow needs the child's output or messages, construct the result before committing. For example, after writing an invoice inside the transaction, pass its output to the SQL Server helper and return the same result.

```csharp
var result = WorkExecutionResult.Success(WorkOutput.FromValue(new[] { invoiceId }));
await context.CompleteDurablyWithSqlServerTransaction(
    connection, transaction, result, cancellationToken);
await transaction.CommitAsync(cancellationToken);
return result;
```

**Breaking change for transactional `DispatchEach` sources.** Every host must supply the successful result before commit. Each consuming step's selector must resolve to a JSON array. An empty array is valid. A missing payload, malformed JSON, unresolved selector or non-array value fails completion before the queue deletion. Roll back and correct the result before retrying. The overload without a result remains available for children with no fan-out consumers. It records an empty success. Use the result overload whenever you need to keep output or messages.

After the executor returns or throws, Workable reads the committed receipt independently of the business transaction. A matching receipt determines the final result even if the executor reported a timeout, cancellation, failure or different output. A missing receipt allows another attempt only after renewal proves that the original lease survived rollback. A success return after rollback fails the worker. If readback or lease verification fails, Workable interrupts the local worker and leaves recovery to a subsequent claim or workflow restore.

A worker pause or cancel accepted before completion prevents staging. Once staging begins, those worker actions receive a conflict while completion settles. Parent workflow controls remain separate. A child can commit remotely while the parent is paused. Resume uses the saved result. Cancel preserves the business write and prevents downstream dispatch.

Custom persistence providers must support [transactional workflow receipts](../../concepts/abstractions-extension-points.md#transactional-workflow-receipts).

Roll back the entire transaction if completion throws, including after a lease or workflow revision conflict. Only writes enlisted in that transaction share its outcome. An HTTP call or an operation in another database still needs its own replay protection.

## Shutdown, Cancellation, And Replay

API cancellation and system shutdown have different durability meanings.

Calling `WorkAction.Cancel` is an explicit final decision. A canceled worker reaches `WorkerState.Canceled`, records `WorkCompletionStatus.Canceled`, and the durable provider deletes the row.

Stopping a Workable system interrupts active work instead. Queued, running, waiting, and retrying workers move through `Interrupting` or `Interrupted`, record `WorkCompletionStatus.Interrupted`, and publish `worker.interrupted`. `Interrupted` is not final, so durable rows are not deleted. If the process stops before the work later completes or is explicitly canceled, another runtime can replay the row after its lease expires.

A workflow child that already finished can still have a receipt write in progress. During graceful shutdown, Workable waits for that write before flushing final queue deletions. A blocked parent can then use the receipt to resume on the next host.

For an ordinary `QueueDurably` child running on a host without a local parent, Workable checks for the saved receipt before deleting the completed child's queue row. A timeout or temporary store outage triggers another read and publication attempt with the original receipt and lease. Shutdown stops the retry delay. If the host loses ownership before it can confirm the result, the row remains available for recovery after lease expiry. Ordinary execution is still at least once.

SQL Server and other lifecycle-aware providers restore paused workers as paused. Lifecycle stores enforcing execution limits should keep a live `Pausing` worker's reservation until the executor exits. On lease handoff, claim ownership of a saved pause, suspension or terminal cleanup independently of execution capacity. Reserve capacity before resuming execution. A provider implementing only `IWorkPersistenceStore` replays them as queued. See [worker recovery](worker-lifecycle.md) for retry deadlines, recurring iteration boundaries, checkpoints, suspensions and decisions.

Executor code receives the normal `CancellationToken` for cooperative shutdown, and can distinguish interruption from API cancellation through `IWorkExecutionContext.IsInterrupted` and `IWorkExecutionContext.InterruptionReason`:

```csharp
public async Task<WorkExecutionResult> Execute(
    IWorkExecutionContext context,
    WorkInput? input,
    CancellationToken cancellationToken)
{
    try
    {
        await processor.Process(input, cancellationToken);
        return WorkExecutionResult.Success();
    }
    catch (OperationCanceledException) when (context.InterruptionReason == WorkInterruptionReason.Shutdown)
    {
        await processor.RecordInterruptedShutdown(input);
        throw;
    }
    catch (OperationCanceledException) when (context.InterruptionReason == WorkInterruptionReason.LeaseLost)
    {
        await processor.RecordLostDurableLease(input);
        throw;
    }
}
```

Failed durable work is also retained. A failed row remains available for inspection and retry until the worker is explicitly completed by restart or explicitly canceled through the worker API.

SQL Server stores durable payloads and idempotency reservations in `workable.WorkEntries`, while queue-control state lives in the thinner `workable.WorkQueueEntries` table. Together they can represent queueing only, idempotency only, or both:

- `WorkQueueEntries.Disposition = 'Ready'` means a reader can claim the worker and check its recovery record before deciding whether it can execute.
- `WorkQueueEntries.Disposition = 'Failed'` means the worker is retained for control-plane recovery. A runtime claims and restores it in the `Failed` state without starting it automatically.
- `WorkEntries.HasIdempotencyReservation = 1` means the row participates in duplicate-subject rejection.

Rows are deleted when a worker reaches `Completed` or `Canceled`, or when the worker is purged. Failed and interrupted rows are retained. Failed rows persist their failure time and messages, survive process restart, and remain available for explicit restart or cancellation. Restored failures whose configured auto-cancel deadline has passed are canceled by the normal failed-worker scheduler after startup. Until a retained row is completed or canceled, durable queue rows renew their claimed lease so another process does not restore or replay the same worker; if the process dies, the lease expires and another runtime can claim the row.

Lease ids are fencing tokens. If a provider reports that the lease no longer owns the row, Workable interrupts the local worker with `WorkInterruptionReason.LeaseLost`. Pending failure retention and deletion requests carry the original lease. Losing that lease discards the stale requests, even if the same host later reclaims the worker.

A running host can win a fresh lease for a worker it previously lost. After the interrupted execution settles, Workable can replace its local record with the recovered worker under the same ID. The new record has a higher local revision. Refresh the worker before issuing another command. A shutdown interruption does not qualify for this replacement.

A host checks [application compatibility](worker-lifecycle.md#changing-application-versions) on ready and retained failed claims. For a durable child it checks the registered graph against the saved run and verifies the dispatch includes this worker ID before starting execution. The built-in SQL Server provider can read several parents together. It checks the saved dispatch and live lease again before each initializer and executor invocation, even on a first claim. A missing parent, a graph mismatch, a persisted cancellation request, a canceled parent or a parent failed for a definition mismatch prevents a new start. If validation fails, the worker can be interrupted without recording an executor failure. See [workflow recovery](../workflows.md).

If the host rejects a ready claim because the registration is missing or incompatible, the built-in SQL Server provider releases the unused persistent execution slot. The skipped worker keeps its lease until expiry. Another ready worker in the same group can then progress on the next claim. A lost or delayed release cannot free a replacement owner's slot. Retained failures still compete for execution capacity on explicit restart.

On a workflow child claim, SQL Server reports whether the row had a previous lease. A host reclaiming a child checks for a matching successful receipt, including runs created after the host started. If the receipt is present, it cleans up the queue row under the new lease and skips the executor. A crash before the receipt commits can still cause another execution.

SQL Server requires both a matching `LeaseId` and an unexpired lease for renewal, failure retention, workflow child receipt writes and final cleanup. `CompleteDurably` checks the lease when it deletes the row in the business transaction. The receipt staged in that transaction uses the same ownership check. A peer can use the released capacity as soon as the lease expires, even before another owner claims the expired row.

During a persistence outage, a replacement can own the slot while the original executor is still unwinding. Check cancellation before external effects. Give each operation a stable key and have the destination enforce it or return a receipt. When the outcome requires human review, [suspend the worker for approval](worker-lifecycle.md) and verify the existing result before continuing. After an unconfirmed decision, refresh the request and its audit history before resubmitting.

Custom `IWorkPersistenceStore` providers must round-trip `WorkflowProvenance` from
`WorkQueueDurabilityEnqueueRequest` through both `WorkQueueDurabilityEntry` and
`WorkQueueDurabilityFailedEntry`. This system-assigned value is required for secure workflow-child lifecycle and
delegated control after durable materialization; searchable `WorkInput` identifiers are not an authority fallback.

## Related Interactions

- [Durable Queue And Idempotency](interactions.md#durable-queue-and-idempotency): durable queueing and persistence-backed idempotency can share one atomic database write.
- [Durable Queue And Concurrency](interactions.md#durable-queue-and-concurrency): persistence-backed concurrency is enforced before durable rows are materialized.
- [Durable Completion And Transactions](interactions.md#durable-completion-and-transactions): durable completion ties Workable final cleanup to developer-owned business transactions.
