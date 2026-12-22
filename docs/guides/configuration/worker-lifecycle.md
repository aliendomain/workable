# Durable worker recovery, checkpoints and approvals

Use a durable worker when an accepted request must survive a stopped host. A **checkpoint** records application progress. A **pause** asks an operator to start the worker again. A **suspension** requires a particular decision or response. An approval is a suspension that only an authorized reviewer can approve or reject.

## Configure a definition

Register the [SQL Server provider](../../../packages/extensions/sqlserver/README.md) and configure the worker. The example separates submitting orders from reviewing them. Enable authorization on the system and map groups through your host.

```csharp
builder.RequireAuthorization();
builder.AddWork(
    WorkDefinition.Create("order.release", "Release a reviewed order."),
    ReleaseOrder,
    configure: config => config.QueueDurably()
        .RequireApproval(TimeSpan.FromHours(24))
        .LifecycleVersion(1),
    authorize: auth => auth
        .AllowQueueToGroups("orders.submitters")
        .AllowReadToGroups("orders.reviewers")
        .AllowOperationsToGroups(["orders.reviewers"],
            WorkOperationPermissions.Approve | WorkOperationPermissions.Reject));
```

The order executor runs only after approval. The `ReleaseOrder` delegate and group provider belong to the host. Supply a stable authenticated requester ID and describe the proposed operation in the request context. Use a different authenticated reviewer. A worker submitted with `DoNotStart()` also needs an explicit start after approval.

| Definition setting | Default | Effect |
| --- | --- | --- |
| `EnableCheckpoints()` | Off | Save progress for one non-recurring worker. |
| `EnableSuspensions()` | Off | Permit an executor to stop and request a decision or response. |
| `RequireApproval(lifetime, allowSelfApproval)` | Off | Ask before the first execution. An omitted lifetime has no deadline. A configured lifetime must be positive and at most 3,650 days. Self-approval defaults to false. |
| `LifecycleVersion(version)` | 1 | Positive compatibility version. Increase it when an old checkpoint or decision would be unsafe under new code. |

These settings live in `WorkConfiguration.Lifecycle`. Runtime worker overrides cannot change the definition's lifecycle policy. The settings require durable queueing and an `IWorkLifecycleStore` provider. The attribute form is `[WorkQueueDurability(Checkpoints = true, Suspensions = true, RequireApproval = true, LifecycleVersion = 1)]`. Use fluent configuration for expiration and self-approval. `WorkDefinitionMetadata.RequiresApproval` describes caller guidance. Use `RequireApproval()` for enforcement.

A recurring worker cannot enable checkpoints. Workable persists the iteration number, consecutive failure count and next due time at the iteration boundary. Each occurrence of a recurring [runtime schedule](../scheduling.md) creates an independent worker that can use checkpoints.

## Resume a non-recurring import

Register this executor with `config.QueueDurably().EnableCheckpoints().EnableSuspensions()`. Use a durable input identifying a fixed revision of the source rows. The application supplies the row reader and idempotent writer.

```csharp
public sealed record Progress(int NextRow);

async Task<WorkExecutionResult> Import(
    IWorkExecutionContext context, WorkInput? input, CancellationToken token)
{
    var saved = await context.Checkpoints.Load<Progress>(token);
    var rows = await ReadRows(input, token);
    for (var i = saved?.NextRow ?? 0; i < rows.Count; i++)
    {
        if (i == 10 && context.Resolution is null)
        {
            context.Suspend("Review the first ten rows before continuing.",
                checkpoint: new Progress(i), requireApproval: true,
                expiresAt: DateTimeOffset.UtcNow.AddHours(8));
        }

        await WriteOnce(context.WorkerId, i, rows[i], token);
        await context.Checkpoints.Save(new Progress(i + 1), token);
    }

    return WorkExecutionResult.Success();
}
```

`Load<T>` returns the default value of T if no checkpoint exists. Use a reference or nullable type to distinguish a missing value from zero. `Save` replaces the latest JSON value, up to 524,288 characters. `Clear` explicitly removes it. Only use these operations during the active execution. Never store passwords, tokens, service instances or live sessions.

`Suspend` ends this attempt by signaling the runtime. Let the signal propagate through application exception handling. The request and optional checkpoint commit together. Omitting the checkpoint preserves any earlier value. For a clarification, use `context.Suspend("Which region should be used?")` and read `context.Resolution.Response` after an authorized `Resolve`. Details and responses must be nonblank and at most 4,096 characters. The earlier of an explicit approval deadline and the configured lifetime applies.

A resumed executor starts at its entry point. An approval authorizes only the submitted request. Recheck current resource permissions before a side effect. `Resolution` carries the latest accepted request ID, response, actor and time. It remains available on retries until the next suspension. For multiple decisions include a stage in the checkpoint and check that stage before processing a response. Durable execution is at least once. A crash between an external write and a checkpoint can repeat the write. Approval records describe decisions and cannot guarantee exactly-once execution of a downstream operation. Use a stable operation key or a receipt checked by the destination. [Durable completion](queue-durability.md) can couple final cleanup with a supported business transaction.

## Review and resolve

```csharp
var pending = await reviewer.Query.Worker(workerId, token);
if (pending?.Suspension is { IsApproval: true })
{
    var decision = await reviewer.Workers.Execute(pending.Version,
        new WorkerActionRequest(WorkAction.Approve, "Verified the order and destination."), token);
    if (!decision.IsAccepted)
    {
        // Refresh and inspect the current request before making another decision.
    }
}

var decisions = await reviewer.Workers.ApprovalHistory(workerId, token);
```

| Pending request | Allowed decision | Result |
| --- | --- | --- |
| Approval | Approve | Queue the worker for execution under its start and capacity rules. |
| Approval | Reject | Cancel and retain the rejection. |
| External input | Resolve | Queue with the supplied response. |
| Either | Cancel | Stop the worker. A pending approval is recorded as withdrawn. |
| Either | Deadline reached | Expire and cancel. An expired approval cannot be accepted. |

Use the current worker revision and grant `Approve`, `Reject` and `Resolve` individually. On systems using `RequireAuthorization()`, generic worker controls, system-wide operators and work administrators all need an explicit matching decision grant on the target definition. Any constraints on that grant still apply. A caller who can cancel may withdraw a pending request, which records a different outcome from reviewer rejection. A generic start or push cannot release a suspension. Read access controls snapshots. The authorized history API requires both diagnostics and definition read access. Unauthorized history reads return an empty list. On systems without authorization the host is responsible for controlling access. Always derive identity from a trusted session.

A handle can return `WorkCompletionStatus.Suspended`. Use the worker ID to retrieve the current request later. A successful decision and successful work execution are separate outcomes. In the admin UI, filter Workers by Suspended, open the worker, review the request and submit a reason or response. Select **View approval history** for prior decisions. The [HTTP](../../adapters/http-api.md) and [MCP](../../adapters/mcp.md) adapters use the same worker operations.

## Retain and redact approval history

A canceled parent withdraws any outstanding child approval. A decision committed first remains in history. A remote owner or replacement performs the withdrawal as an internal cancellation, without impersonating a reviewer. Authorization, projection and expiry apply to the resulting records as usual. A child awaiting external input also stops. Only approval requests produce approval history.

A retained worker snapshot can show `CheckpointAt`. Final queue cleanup removes the private checkpoint and pending recovery data. Keep business receipts, unresolved external operations and any required long-term progress history in application storage. Do not rely on a checkpoint as the only record that a payment or other external effect may need investigation.

A terminal approval decision starts a **24-hour** retention period by default. The clock starts at `DecidedAt` for approval, rejection, expiry or withdrawal. The interval is independent of the pending request's deadline, the worker's lifetime and final-worker retention. Resolving a request for external input does not create an approval record.

Choose the policy on the host. This example keeps seven days of decisions and omits the input, subject and all free text except a fixed summary.

```csharp
services.AddWorkableSqlServerDurableQueue(new WorkableSqlServerQueueDurabilityOptions
{
    ConnectionString = connectionString,
    ApprovalHistory = new WorkApprovalHistoryOptions
    {
        Retention = WorkApprovalRetention.For(TimeSpan.FromDays(7)),
        Project = payload => payload with
        {
            Subject = null,
            InputJson = null,
            Details = "Order release",
            Justification = null,
            Reason = null,
        },
    },
});
```

- Use `WorkApprovalRetention.For(duration)` for a positive duration up to 365,000 days or `WorkApprovalRetention.Forever` for indefinite retention. The deciding host stamps `RetainUntil` on each record. Configure all hosts consistently. Changes apply only to future decisions.
- Without a projection the record includes the original work data, actor profiles and decision text. A synchronous `Project` receives a detached `WorkApprovalDetails`. The input string contains the serialized work input including business keys. Filter it independently of `Subject`. Request details may repeat the request justification. Treat all five fields as potentially sensitive.
- Set `Project = _ => null` to keep just the audit facts. Omitted details display as `[omitted]`. A configured projection retains trusted actor IDs and strips names and email addresses. Worker, definition and request identifiers, policy, timestamps and decision remain authoritative.
- If the callback throws a noncritical exception, the decision commits with the same minimal record and `ProjectionFailed = true`. Workable discards the exception text and never retries with raw data. A failed database write still rolls back both the history insert and the worker change. Use a fast, deterministic callback with no external effects.
- A critical runtime error such as `BadImageFormatException` stops the decision before persistence. The request remains pending. Correct the host failure and refresh the request before trying again.
- The projection affects only approval history. Protect runnable input, checkpoints, resolution responses, worker snapshots, event logs and database backups separately. Expiry cannot remove copies already exported to other systems.

The SQL provider hides expired rows immediately on read. A running durable system sweeps its own expired rows at startup and every minute in batches of 500. Physical deletion can lag while the host is offline or the store is unavailable. Provider timeouts and other noncritical cleanup failures produce a warning and the next sweep runs after one minute. Pending requests and active recovery records remain untouched. Pre-existing decisions upgraded from schema 5 have a null deadline and remain indefinitely. Review their contents and retention separately.

## Restart behavior and storage

| Last durable boundary | Recovery |
| --- | --- |
| Newly accepted | Use the configured start policy. |
| Executing or interrupted | Re-enter through the queue. An explicit manual start survives interruption. |
| Paused or acknowledged pause in progress | Finish the pause on recovery. Wait for an explicit start. |
| Waiting or retrying | Preserve the deadline, retry budget and iteration progress. A previously started manual worker continues without another start. Overdue work is eligible as soon as capacity permits. Disabling [recurrence](recurrence.md) while waiting preserves the last occurrence's outcome (`Completed` or `Failed`) without another iteration. |
| Suspended | Restore the pending request with its ID, revision and deadline. |
| Failed | Retain for operator action or configured automatic cancellation. |
| Canceled or completed | Clean up the queue and checkpoint, release admission capacity and apply final-worker retention. |

A fresh SQL worker with `DoNotStart()` can have an owner without occupying an execution slot. The same applies after approval until explicit start. A previously started manual worker recovering a retry still competes for capacity. Leaving a retry or recurrence wait clears `NextRunAt`.

A running worker keeps its execution slot during `Pausing`, including while its executor runs cleanup. After the executor returns, Workable saves `Paused` and releases the execution slot. With SQL Server persistent concurrency, a new owner can restore a paused or suspended worker even when all execution slots are busy. The owner can process an approval deadline without a slot. Starting execution still requires capacity.

### Stopping and restarting a durable system

Shutdown closes admission of claimed workers before taking the interruption snapshot. A claim still waiting on storage can remain leased until expiry. Stopping the system does not cancel that work or its workflow. A host that restarts the same system instance renews only the leases it has accepted in the new lifetime.

After the old lease expires, a compatible owner can reclaim the same worker ID. Allow for lease expiry and the next queue poll when estimating recovery time. A business operation that already ran can run again unless its effect and durable completion committed together.

### Handling uncertain writes

After a storage error, Workable reads the current generation and write ID under the original lease. A match confirms the write committed even if its acknowledgment was lost. A competing write or lost lease interrupts local processing. The current owner resumes from durable state.

| Transition | If the store still has the previous generation |
|---|---|
| Live or restored retry and recurrence | Retry the same save with the original deadline, iteration and retry budget. Storage retries do not invoke the executor. |
| Checkpoint save, clear or suspension | Retry the same progress update during execution. A suspension and its optional checkpoint commit together. |
| Automatic expiry | Retry the same terminal transition and projected decision. An expired request remains ineligible for approval. |
| Explicit approval, rejection, resolution or withdrawal | Return the failure. Refresh the worker before resubmitting so the server checks permissions, revision and the applicable deadline again. |
| Start, pause, push, other cancellation or reconfiguration | Finish saving the accepted local change before releasing the worker's lifecycle lock. |

Recovery waits start at 100 ms and double up to 5 seconds. During a persistent outage the worker can retain its execution slot and control requests for that worker can wait. Shutdown cancels recovery waits. Enable debug logging for `Workable.WorkerExecution` to see which worker had a dispatch retry or deadline canceled during shutdown. After an interruption, execution can replay from the last durable boundary. Keep downstream effects idempotent.

### Storage and diagnostics

SQL Server queue schema version 6 stores the latest progress and pending request together in `WorkRecovery`. Updates check lease ownership, expiry and the previous generation. A decision and the corresponding `WorkApprovalHistory` insert share one transaction. Final queue cleanup and purge leave history subject to its independent retention policy. Treat the audit table and history endpoint as sensitive.

Held workers remain materialized by the owning Workable runtime, which renews the queue lease. They can recover after a stopped host's lease expires. A live host is necessary to process deadlines. A resumed worker competes for capacity under the configured concurrency limits. Reconfiguration preserves the revised worker settings and control revision on recovery. A provider implementing only `IWorkPersistenceStore` retains legacy queue replay behavior and cannot enable the optional lifecycle features.

### Changing application versions

Drain old workers or keep a compatible registration available before changing the lifecycle policy or checkpoint format. Increase `LifecycleVersion` when the new code cannot safely interpret old data. Workable compares the stored policy and recovery version with the registration. It does not inspect the meaning of a checkpoint or convert it for you.

On a mismatch or an unsupported saved reconfiguration, the host logs the definition, worker ID and reason, skips that worker and continues with the rest of the batch. The row keeps its original identity, disposition and recovery data. The host does not renew that lease. A compatible host can recover the worker after expiry. An incompatible host may claim it again. The built-in SQL Server provider releases the unused execution slot while the skipped row waits for lease expiry. If that release fails, the lease still bounds the reservation. Custom providers and wrappers may keep the slot until expiry. A skipped worker does not appear as a newly restored worker in that host's queries.

Changing reviewer group grants alone preserves an outstanding approval request. The host checks the current grants and the separation-of-duties rule against the original requester when a reviewer submits a decision. A change to the lifecycle policy itself can prevent recovery.

Worker snapshots expose `Suspension` and `CheckpointAt`. The checkpoint contents stay private to the worker. Watch lifecycle events such as `worker.suspended`, `worker.restored`, `worker.approve`, `worker.reject` and `worker.resolve`. Check the action status to distinguish accepted and denied requests. The `Workable.Workers` meter publishes `workable.worker.lifecycle.changes` with an `operation` tag. Track `retrying_save` separately from successful changes.
