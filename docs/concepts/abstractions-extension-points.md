# Abstractions Extension Points

Most applications use `Workable.Abstractions` only as a consumer surface. A smaller set use it to extend Workable itself.

This document focuses on that smaller set: the public seams where advanced hosts and integrations can plug in without depending on runtime internals.

## When To Reach For These Contracts

Reach for these APIs only when one of these is true:

- you are implementing a persistence-backed durability provider
- you are implementing durable runtime-schedule storage
- you are implementing an expiring execution-diagnostics repository
- you want Workable iterations translated into your metrics pipeline
- you are adding automatic profiling instrumentation for another dependency or protocol
- you need a host lifecycle callback during shutdown
- you are advertising or replacing a realtime transport
- you need custom authorization-group resolution
- you are implementing a custom work system whose transports need exact action capability discovery

If you are only queueing, querying, or controlling work, these are not the APIs you want.

## Exact Operation Capability Source

`IWorkOperationAccessSource` is an optional companion interface for custom `IWorkSystem` implementations. Its `DescribeOperationAccess(...)` result reports the exact worker and workflow action categories available to one caller. Transports such as MCP use it to decide which individual action tools to advertise.

If a custom system does not implement this interface, Workable derives a conservative fallback from `IWorkSystem.DescribeAccess(...)`: only system-wide Operate access is expanded, and per-definition coarse Operate counts advertise no exact action. This avoids treating “the caller can operate at least one definition” as proof that every worker or workflow action is available. Implementations should evaluate the supplied `WorkRequestContext`, honor cancellation, and return only categories backed by an authoritative runtime check.

## Persistence Providers

`IWorkPersistenceStore` is the most substantial extension point in the package. It is the public contract behind durable queueing, persistence-backed idempotency, and workflow-run persistence.

The worker-oriented durability protocol has a clear shape:

1. `Initialize(...)`
2. `Enqueue(...)`
3. `ReserveIdempotency(...)`
4. `ClaimReady(...)`
5. `RenewLeases(...)`
6. `RetainFailed(...)` or `DeleteFinal(...)`

The same interface also carries the workflow-oriented persistence protocol:

1. `InitializeWorkflows(...)`
2. `BeginWorkflowTransaction(...)`
3. `ListWorkflowRuns(...)`
4. `DurableWorkersExist(...)`
5. `UpsertWorkflowRun(...)`
6. `DeleteWorkflowRun(...)`

That protocol tells you a lot about Workable's durability model:

- accepted queue requests can be persisted before local execution starts
- queue replay is lease based, not "everyone can poll the same row forever"
- durable cleanup is separate from failed-work retention
- persistence-backed idempotency can participate in the same provider
- workflow orchestration state can live beside worker durability in the same store abstraction
- workflow persistence can share one store-defined transaction with durable worker enqueue

### What The Provider Owns

At a practical level, a provider is responsible for:

- durable queue initialization for one system
- storing accepted queue entries
- optionally reserving idempotency records in persistence
- claiming ready entries for one owner
- renewing those leases while work is in flight
- retaining failed durable entries when the host chooses to keep them
- deleting final durable entries, with or without a caller-owned durability transaction
- initializing workflow persistence for one system
- beginning workflow persistence transactions that can also be passed through worker queue durability options
- listing durable workflow runs that should be materialized during startup
- checking retained child-worker existence in batches while durable joins are waiting
- storing the latest workflow-run snapshot
- deleting persisted workflow runs after their retained final lifetime ends

The persistence provider does not need to implement a notification channel. Workable-owned commits signal the local
reader automatically. Code that commits a caller-owned enqueue transaction should call
`IWorkQueueService.NotifyDurableWorkAvailable()` after the commit succeeds. That signal is local and coalesced;
provider polling remains the correctness path for other processes and missed notifications. The notification is a
trusted in-process hint and should not be exposed directly to untrusted callers.

`WorkQueueDurabilityInitializationContext` is worth noticing because Workable hands the provider the system id, optional name, and current definitions. That is the provider's chance to prepare tables, validate schema, or align definition metadata before queue traffic begins.

`WorkflowPersistenceInitializationContext` is the workflow-side equivalent. It gives the provider the configured system name, the registered durable workflow definitions for that system, and a `PersistenceScope` helper before durable workflow state is read or written.

### Important Durable Types

The durability-related record types all describe one coherent protocol:

- `WorkQueueDurabilityEnqueueRequest`
- `WorkIdempotencyPersistenceRequest`
- `WorkQueueDurabilityClaimRequest`
- `WorkQueueDurabilityEntry`
- `WorkQueueDurabilityLease`
- `WorkQueueDurabilityCleanupRequest`
- `WorkflowPersistenceInitializationContext`
- `WorkflowPersistenceTransactionRequest`
- `WorkflowPersistenceReadRequest`
- `WorkflowRunPersistenceRecord`
- `WorkflowStepPersistenceRecord`
- `WorkflowPersistenceDeleteRequest`
- `IWorkflowPersistenceTransaction`
- `IWorkflowChildCompletionTransaction`
- `ITransactionalWorkflowReceiptStore`

`WorkQueueDurabilityEntry` is the payload that comes back from `ClaimReady(...)`. It carries the lease plus the definition name, input, options, configuration, origin, and creation time needed to materialize work back into memory.

`WorkflowRunPersistenceRecord` is the workflow-side snapshot payload. It carries the run id, workflow definition version and name, optional workflow input, request context, workflow status, persisted step snapshots, timestamps, workflow messages, retained child completion receipts, and the workflow persistence scope for the run.

`IWorkflowPersistenceTransaction` extends `IWorkQueueDurabilityTransaction`, which lets one store-defined transaction span workflow-run persistence and durable child-worker enqueue.

Workable uses that transaction boundary when a durable workflow advances from one dispatch boundary to the next. The same provider transaction can hold the updated workflow-run snapshot and the child workers that were queued from that step.

### Transactional workflow receipts

A store serving workflows that dispatch `CompleteDurably` children must implement `ITransactionalWorkflowReceiptStore`. Workable rejects an unsupported start with `workable.workflow.transactional_receipts_required`. The executing host also checks the provider and transaction before attempting to delete a child, including when it claims an existing dispatch. Ordinary queue work and workflows without transactional children do not require this capability.

Implement `IWorkflowChildCompletionTransaction` on the executor's queue transaction. Its `WorkflowTransaction` property must expose the same open database transaction. The runtime borrows this view. The executor retains responsibility for commit, rollback and disposal. `Result` carries a successful `WorkExecutionResult` when supplied. See [transactional workflow results](../guides/configuration/queue-durability.md#transactional-workflow-results) for the no-result behavior.

After validating the result, the runtime calls transactional `DeleteFinal` to verify ownership. It then reads the scoped parent through `WorkflowPersistenceReadRequest.Transaction` and calls `StageWorkflowChildReceipt` at that revision. Check the revision and increment it once, preserving other receipts and the graph. Use the same open transaction for all three operations. SQL Server takes an update lock during the scoped read. The queue deletion already checked the lease, so this write does not supply a second lease check. On any failure the executor must roll back.

A subsequent read outside the transaction must return committed state and preserve child identity, completion time, messages and output. When there is no matching receipt, `RenewLeases` must reject a missing row, expired lease or changed lease ID. A failed read or renewal prevents a local retry.

### Workflow concurrency and recovery

For optimistic concurrency, return the current `RunRevision` from `ListWorkflowRuns`. Workable supplies zero for a new run and the expected revision for subsequent writes and deletes. Compare the revision inside the write transaction, advance it by one per successful upsert and verify each supplied `ReceiptLeases` entry still owns an unexpired queue row. These leases are transient write conditions. Never serialize them into the saved run. Throw `WorkflowPersistenceConflictException` on a mismatch without committing the dispatch. The runtime retires the stale local run when it cannot reconcile a conflict. Providers that ignore these fields cannot offer the same protection against competing owners. Direct SQL store callers that omit the revision retain unconditional writes.

During child recovery and receipt reconciliation, `ListWorkflowRuns` can receive a `WorkflowPersistenceReadRequest.RunId` filter. Return that run in the requested scope, including its latest committed revision and receipts. Workable also checks the scope and ID when reading from older providers that list the whole scope. A child owner can publish its result against the saved dispatch even when it has no local parent. Each write checks the original lease.

If a dispatch encounters a conflict, `WorkflowPersistenceReadRequest.Transaction` carries the open dispatch transaction. Read through that transaction so the query sees its locks and cannot wait on another connection owned by the same operation. If the only progress was independent receipts on the previous graph, the runtime can retry the conditional snapshot write with those receipts and the already staged child IDs. It does not repeat the enqueue. Incompatible graph progress causes the transaction to roll back.

Set `WorkQueueDurabilityEntry.IsFirstClaim` only when the store can establish that no previous owner claimed this row. The default is false. Even on a first claim, the host can read the saved run to verify the graph fingerprint, parent status and dispatched worker ID before executing the child. Make the committed dispatch visible when its queue entry becomes claimable. On a reclaim the host also checks for a matching success, even if the workflow began after host startup. The built-in SQL Server store can read parents and remaining lease times in one database round trip. Other lifecycle stores use separate parent and lease reads before invocation. Make `IWorkLifecycleStore.Load` reject stale leases. Stores without lifecycle support do not provide this second ownership check.

Only return a generation-zero `WorkRecovery` when the claim has no saved lifecycle state. A null recovery value requires a separate load from a lifecycle store. Recovery after parent cancellation must preserve existing terminal decisions. A pending approval withdrawal and the canceled state commit together under the new lease. Providers should order review and resolution writes against persisted parent cancellation inside the same transaction. Workable checks before the action, but a provider that omits the transactional check can accept a decision that races with cancellation. The built-in SQL Server provider checks both the committed cancellation request and final status. A provider without lifecycle storage still receives parent checks before execution and after ordinary success.

Durable joins coalesce outstanding-child retention checks through `DurableWorkersExist(...)`. Providers should override it with one set-based lookup; its default implementation calls `DurableWorkerExists(...)` for each id so existing providers remain compatible.

### Error Semantics

The public exceptions here matter because they communicate expected provider-level failure modes:

- `WorkPersistenceStoreUnavailableException`: the provider could not be used at all
- `WorkQueueDurabilityDuplicateException`: persistence-backed idempotency rejected a duplicate
- `WorkQueueDurabilityLeaseLostException`: the current owner lost one or more leases

That last one is especially important. Lease loss is not a generic error; it is part of the durable replay model and can lead to worker interruption and later replay.

If you are implementing a provider, study [Workable SQL Server Integration](../../packages/extensions/sqlserver/README.md) as the concrete example.

## Runtime Schedule Store

A durable queue provider can also implement `IWorkLifecycleStore` for [worker recovery and decisions](../guides/configuration/worker-lifecycle.md). Return an existing snapshot with the queue claim, a zero-generation sentinel for a known new worker, or null to let the runtime call `Load`. Reject stale leases on both reads and writes with `WorkQueueDurabilityLeaseLostException`. Reject out-of-sequence generations. Store the nullable `WorkRecovery.WriteId` with its generation and return it unchanged from `Load`. After an ambiguous save the runtime needs a current, lease-checked read to distinguish a committed transition from a competing write. Commit any approval record and recovery change atomically. Release executing capacity while a request is outstanding and implement `TryReserveExecution` for resumption. Clean up progress with final worker deletion and keep audit history independently scoped by system and worker. Configure `WorkQueueDurabilityRuntimeOptions.ApprovalHistory` in the host for a custom provider. Persist the supplied projected record and its `RetainUntil` unchanged. Filter expired decisions on reads and implement `DeleteExpiredApprovals` to delete one bounded batch per call for that logical system. Return the deletion count or zero when drained. Never expire a null deadline.

`IWorkScheduleStore` is independent of `IWorkPersistenceStore`. It persists caller-created schedules by logical Workable system and definition name, atomically enforces active and retained count/byte admission limits, leases due occurrences under per-poll row and payload budgets, records dispatch results, returns occurrence history under row and payload budgets, and deletes expired occurrence and terminal-schedule history.

Its protocol consists of initialization, atomic bounded create/get/list/cancel operations, a due-time-ordered `ListUpcoming(...)`, a consolidated `GetOverview(...)` management read, `ClaimDue(...)`, `ClaimDueAndObserveHost(...)`, `FindAvailableTimes(...)`, `EndHost(...)`, `BeginDispatch(...)`, lease-fenced `CompleteClaim(...)` or `ReleaseClaim(...)`, occurrence reads, and bounded occurrence and terminal-schedule cleanup. Implementations must be safe for multiple hosts creating and polling within the same persistence boundary. Host availability must be isolated by persistence scope and logical system name; observation and claiming share one operation so a provider can avoid an extra steady-state poll. Availability evidence lets a new claimant distinguish actual full-system downtime from an already-healthy host during rolling deployment. `EndHost(...)` is best-effort and must observe cancellation because core bounds graceful cleanup independently of the longer host lease. `Create(...)` must enforce every supplied count and byte limit and insert atomically. The create request's payload size includes `CancellationPayloadReserveBytes`; a store must retain that reserve with the schedule, replace it with the serialized cancellation actor when cancellation succeeds, and release it when a schedule otherwise becomes terminal. This keeps later audit enrichment within the quota admitted at creation. `List(...)` must apply `DefinitionNames` and the creation-time keyset `Cursor` before `Take`. `ListUpcoming(...)` must apply the same scope before its next-run-time keyset and return readable active, upcoming, and recurring totals. `GetOverview(...)` returns bounded pages from both provider-defined orderings together with the selected schedule and only occurrences belonging to that selected schedule; each page starts at its optional overview cursor so clients can authoritatively refresh a retained window without reproducing provider ordering. Core defensively clamps every returned collection to its requested limit and enforces occurrence-to-selection binding before returning the result. Authorization scope and paging belong in the provider rather than in a result-side filter. The interface defaults compose these guarantees from the simpler operations, but cap their compatibility scan at 1,000 readable active schedules so one management request cannot enumerate an arbitrarily large provider data set; providers supporting larger active sets must override `ListUpcoming(...)`, and should override both management methods when they can execute them more efficiently. `BeginDispatch(...)` must atomically verify the unexpired lease and mark dispatch committed; cancellation must succeed only before that marker. Expiration permits recovery when a host disappears before completing the claim. Because queue acceptance and schedule completion are not one atomic provider transaction, consumers should treat dispatch as at least once and use idempotency for duplicate-sensitive work.

Stored `WorkSchedulePersistenceRecord` values retain request identity and origin for worker audit without retaining an authorization snapshot. Successful creation is the durable authorization grant, so dispatch does not resolve the creator's current groups; it queues through the trusted scheduler path while retaining the stored context. The record also retains narrowly scoped security capabilities: whether full profile capture was authorized at creation and the definition's developer-controlled schedule security version. Later definition changes therefore cannot silently expand the grant, and a version mismatch rejects dispatch. Store implementations should honor `MaximumCount` and `MaximumPayloadBytes` on claim and occurrence-read requests; actor identity fields have already been validated against the durable 512-character bound. See [Runtime Scheduling](../guides/scheduling.md) for the public scheduler behavior.

## Execution Diagnostics Repository

`IWorkExecutionDiagnosticsRepository` is independent of `IWorkPersistenceStore`. Implement it when a host needs persistent iteration logs, profiles, instrumentation summaries, and temporary capture rules without adopting Workable's durable queue protocol.

The repository protocol has four groups of operations:

- `Initialize(...)`, `BeginIteration(...)`, `AppendLogs(...)`, and `CompleteIteration(...)` store the artifact lifecycle;
- `Query(...)` and `Get(...)` retrieve unexpired summaries and complete evidence;
- `UpsertCaptureRule(...)`, `ListCaptureRules(...)`, and `DeleteCaptureRule(...)` manage temporary system/work capture policy;
- `DeleteExpired(...)` performs bounded physical cleanup.

Workable invokes artifact writes from its bounded background writer rather than from the work-execution critical path. Query and capture-rule administration can run concurrently with that writer, and one repository instance can initialize multiple logical Workable systems, so implementations must be thread-safe and scope every operation by the supplied system identity.

An ordinary exception from `Initialize(...)` or the initial `ListCaptureRules(...)` call marks persistence unhealthy for that system, emits the server-side `ExecutionDiagnosticsInitializationFailed` error, and allows the system and application host to continue starting without persisted evidence. Cancellation still propagates. Providers should therefore throw actionable exceptions for initialization failures and must not assume that such a failure terminates the host; Workable does not call that repository again for the affected system until the process restarts.

Providers should preserve these correctness rules:

- completed artifacts become unreadable at `ExpiresAt`, even before the next physical cleanup pass;
- child logs and instrumentation are deleted with their parent artifact;
- an incomplete artifact is not expired using completed-artifact retention—`AbandonedBefore` is the cross-instance safety cutoff, while `ActiveDiagnosticIds` supplies additional protection for work known to the current process;
- capture-rule limits are enforced atomically in the store so concurrent hosts cannot exceed the configured maximum;
- rule listing returns only active rules for the requested system; Workable performs case-insensitive definition matching over that result;
- appends preserve each diagnostic's ordinal order, and missing or already-expired best-effort evidence does not turn into an application-work failure.

The repository receives already-bounded log and profile payloads, but it remains responsible for parameterizing store operations and safely persisting open-ended structured JSON. See [Persistent Execution Diagnostics](../guides/configuration/execution-diagnostics-persistence.md) for policy, security, retention, and agent-query semantics. The SQL Server repository is the reference implementation.

## Metrics Sink

`IWorkMetricsSink` is intentionally small:

```csharp
public interface IWorkMetricsSink
{
    void IterationRecorded(WorkDefinitionId definitionId, WorkerIterationSnapshot iteration);
}
```

Workable calls it when an iteration result is recorded. That makes it the clean public seam for translating Workable execution into application metrics such as:

- duration histograms
- success, failure, and cancellation counters
- per-definition throughput measurements
- recurring-iteration activity dashboards

The important detail is that the hook is iteration based, not queue-request based. For recurring work and transient retry, one worker can produce multiple iteration records over time.

## Profiling Instrumentation Factory

`IWorkProfilingInstrumentationFactory` is the public seam for integrations that automatically contribute dependency timings to active worker profiles:

```csharp
public interface IWorkProfilingInstrumentationFactory
{
    IDisposable Create(
        WorkSystemId systemId,
        IWorkProfilingContextAccessor profilingContextAccessor);
}
```

Register factory implementations as `IWorkProfilingInstrumentationFactory` singletons. Workable calls the factory once for each started system and disposes the returned instrumentation when that system stops. A factory can subscribe to a provider's `ActivitySource`, `DiagnosticListener`, or another process-wide hook without coupling that subscription to executor code.

The returned object can be a system-scoped registration lease over shared instrumentation. The built-in HTTP and SQL client integrations use that pattern to maintain one process-wide provider observer for all started Workable systems in the host instead of installing an observer per system.

The returned instrumentation must use `IWorkProfilingContextAccessor` before recording an operation. Capture only when the ambient context exists and its `SystemId` matches the factory's system id. That check keeps process-wide telemetry correctly isolated when multiple Workable systems share a host.

After resolving the matching `WorkProfilingContext`, automatic integrations should use `TryStartAutomaticTiming(...)` and `TryAddAutomaticInfo(...)` instead of calling `context.Profiler` directly. Pass a non-empty, stable, collision-resistant instrumentation key and do not reuse Workable's reserved `application`, `workable.profiling`, `sql.client`, or `http.client` values. Workable retains the exact key in the required `WorkProfileSnapshotNode.Instrumentation` property, uses it for shared-budget omission reporting, and allows diagnostic clients to filter nodes without inspecting labels or captured context. Prefer the overloads that accept a context factory. Workable invokes the factory only after admitting the node through the shared per-profile automatic instrumentation budget, avoiding parsing and allocations for omitted operations. The methods report `false` when the node was omitted. Workers resolved to `WorkProfileCaptureMode.Full` admit every automatic node.

For operations that may still be active when worker execution ends, implement `IWorkProfilePendingInstrumentation` and register it when `context.Profiler` exposes `IWorkProfilePendingInstrumentationRegistry`. Registration and unregistration must use the registry's short entry/exit protocol, and every successful entry must be paired with an exit in a `finally` block. Workable waits for active registration windows through a drain signal, then calls `FinalizeForProfileSnapshot()` before materializing the immutable snapshot. This lets an integration mark the operation `Incomplete`, prevents a late provider callback from mutating published profile context, and avoids active spinning while publication waits for a concurrent registration.

Use [Profiling](profiling.md) for the built-in HTTP client registration and the SQL Server integration as concrete examples.

## Lifecycle Observer

`IWorkSystemLifecycleObserver` is the host-facing shutdown hook:

```csharp
Task SystemStopping(
    IWorkSystem system,
    WorkOrigin origin,
    CancellationToken cancellationToken = default);
```

Workable invokes it when a system begins stopping. The observer receives both the system and the `WorkOrigin` of the stop request.

Use it when the host needs to:

- flush or detach related resources before shutdown completes
- mirror Workable shutdown into another subsystem
- perform app-specific coordination as system stop begins

This is not a worker event subscription replacement. It is the lifecycle seam for host coordination.

## Realtime Capability Provider

`IWorkRealtimeCapabilityProvider` is the public way to advertise whether a host has a realtime surface:

```csharp
public interface IWorkRealtimeCapabilityProvider
{
    WorkRealtimeCapability GetCapability();
}
```

`WorkRealtimeCapability` reports:

- whether realtime is enabled
- transport name
- hub path

That matters when another surface, usually HTTP or a custom admin UI, wants to ask "does this host expose realtime and how should I connect to it?" without hard-coding SignalR assumptions.

Most applications will never implement this directly. It matters when you are building or replacing a realtime transport and want the host to advertise that capability coherently. A host replacement can be registered before or after `AddWorkableSignalR()`; when multiple providers are present, the last registration owns the advertised capability under normal Microsoft dependency-injection replacement ordering.

## Authorization Group Provider

`IWorkAuthorizationGroupProvider` lives in `Workable.Abstractions` because authorization-group resolution is part of the host contract, not just an ASP.NET Core convenience.

```csharp
public interface IWorkAuthorizationGroupProvider
{
    ValueTask<IReadOnlySet<string>> GetGroups(
        WorkActor actor,
        string? systemName,
        CancellationToken cancellationToken = default);
}
```

Hosts register this actor-based provider when Workable groups should come from:

- database-backed permission resolution
- tenant-aware group expansion
- application-specific policy projection
- a non-claims identity system

The lookup is asynchronous because these sources commonly require database, directory, or service calls. Workable calls it with the actor saved in the `WorkRequestContext`, so the same implementation works during durable queue and workflow rehydration when no HTTP request exists.

Register the provider as a singleton. Workable systems are singleton services and can resolve groups concurrently for HTTP requests, background workers, and durable recovery. The implementation must therefore be thread-safe. If group resolution needs a scoped resource such as `DbContext`, inject `IDbContextFactory<TContext>` or another thread-safe scope factory rather than capturing a scoped service in the provider.

The provider should honor `CancellationToken` and perform one lookup attempt per call. Workable retries transient provider failures with bounded exponential backoff while a durable workflow remains active; cancellation stops those retries and leaves the persisted run recoverable for the next host start.

```csharp
services.AddSingleton<IWorkAuthorizationGroupProvider, ApplicationWorkGroupProvider>();

public sealed class ApplicationWorkGroupProvider(IApplicationPermissions permissions)
    : IWorkAuthorizationGroupProvider
{
    public async ValueTask<IReadOnlySet<string>> GetGroups(
        WorkActor actor,
        string? systemName,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsKnown)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return await permissions.GetWorkableGroups(
            actor.Id!,
            systemName,
            cancellationToken);
    }
}
```

ASP.NET Core integration additionally resolves groups from the current authenticated user's claims when that user matches the actor being evaluated. It does not replace the actor-based provider. When a durable operation is rehydrated outside HTTP, Workable falls back to the host's `IWorkAuthorizationGroupProvider`.

Invocation adapters can contribute ambient groups through `IWorkAuthorizationGroupContextProvider`. Its nullable result is intentional: return `null` when the current invocation context does not apply to the requested actor, and return an empty set when it does apply but the actor has no groups. Providers run by ascending `Order`; host providers default to `0`, while Workable's default ASP.NET Core claims provider runs at `1000`. Workable uses the first applicable provider before falling back to `IWorkAuthorizationGroupProvider`. Context providers are also singleton services and must follow the same concurrency, scoped-resource, cancellation, and bounded-retry rules.

Adapter code that needs the effective groups should depend on `IWorkAuthorizationGroupResolver`, not call either provider contract directly. The resolver preserves the authoritative order: a matching authorization snapshot already stored on the request context, then an applicable invocation-context provider, then the actor-based provider used by durable and background execution.

Provider failures other than cancellation or fatal runtime exceptions are wrapped as an authorization-group resolution failure. Durable workflow recovery retries that failure with bounded exponential backoff while the run remains active; ordinary request/session creation reports it to the caller. Providers should therefore perform one bounded lookup per call rather than layering an unbounded retry loop underneath Workable.

This is the seam between "the host knows who the actor is" and "Workable needs normalized group names to evaluate."

## Choosing The Right Level

These contracts matter because they keep advanced integrations on the supported public side of the package boundary.

Use `Workable.Abstractions` as a pure consumer surface by default. Drop into these extension points only when you are deliberately extending one of Workable's hosting responsibilities: persistence, metrics, profiling instrumentation, lifecycle, realtime capability, or authorization-group resolution.
