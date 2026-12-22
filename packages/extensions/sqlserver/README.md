# Workable SQL Server Integration

`Workable.SqlServer` provides SQL Server persistence for durable queueing, runtime schedules, persistence-backed idempotency, persistence-backed concurrency, durable workflow-run persistence, and expiring execution diagnostics.

See also:

- [Documentation Index](../../../docs/README.md)
- [Getting Started](../../../docs/guides/getting-started.md)
- [Persistent Execution Diagnostics](../../../docs/guides/configuration/execution-diagnostics-persistence.md)
- [Runtime Scheduling](../../../docs/guides/scheduling.md)
- [Queue Durability Configuration](../../../docs/guides/configuration/queue-durability.md)
- [Configuration Interactions](../../../docs/guides/configuration/interactions.md)

## Worker lifecycle

Queue schema version 6 includes `WorkRecovery` and `WorkApprovalHistory`. The upgrade from version 5 adds an indexed, nullable `RetainUntil` to history. Existing decisions remain indefinitely. New decisions default to 24 hours from the terminal decision. Configure `WorkableSqlServerQueueDurabilityOptions.ApprovalHistory` to change the duration or project sensitive data before insertion. The runtime needs permission to delete expired history. Final cleanup deletes the recovery row in the same transaction as the owned queue entry. The audit table has independent retention and can contain submitted input. See [configuration and permissions](../../../docs/guides/configuration/worker-lifecycle.md).

## Runtime Configuration

Register SQL Server for runtime schedules, persistent iteration logs, profiles, instrumentation summaries, and temporary capture rules without enabling durable queueing:

```csharp
services.AddWorkableSqlServerPersistence(
    connectionString,
    schemaName: "workable",
    persistenceScope: "my-application");
```

This is host-level service registration: one SQL connection/schema pair supplies the repository for all Workable systems in the service collection. One host-scoped schema initializer coordinates those systems so one completed deployment result is reused and each used schema component is validated once per application host. A component failure is shared across the other systems encountering that same startup failure, while a repeated initialization attempt for the same system retries it. Canceled initialization is not cached and can be retried immediately. The persistence scope and logical Workable system name form each system's stable, isolated query boundary across application restarts. See [Persistent Execution Diagnostics](../../../docs/guides/configuration/execution-diagnostics-persistence.md) for work/system policy, expiry, background writing, and query surfaces.

Enable runtime scheduling separately on each Workable system with `EnableScheduling(...)`. SQL Server stores active schedules plus expiring terminal schedules and dispatch-occurrence history by persistence scope and logical system name. It also records a small row per scheduler-host run so missed-execution policy reflects logical-system availability across rolling deployments; host observation is folded into the existing claim command and does not use a shared heartbeat lock. It enforces configured active, retained, per-creator, serialized-byte, and rolling occurrence-history limits transactionally across hosts. Rolling occurrence totals use one compact usage row per persistence scope and logical system; completion traverses ordered history only when adding an occurrence would cross a quota. Schedule creation reserves bounded space for later cancellation identity data, preventing cancellation from expanding retained storage beyond its admitted byte quota, and rejects definition names beyond the 450-character durable column bound before issuing SQL. Authorized definition scopes are applied in SQL before list limits, so hidden schedules cannot displace readable results. List queries select bounded schedule summaries rather than retained inputs and worker options; occurrence queries enforce both row and aggregate message-byte bounds. The management overview returns bounded, optionally cursor-anchored pages for recent and upcoming schedules, exact readable schedule totals, and the selected schedule's occurrence history in one SQL command. Later upcoming pages use the due-time index and a stable `NextRunAt` plus schedule-id cursor. When a caller cancels an overview or upcoming-schedule query, the adapter normalizes SQL Client's cancellation-shaped `SqlException` to `OperationCanceledException`. Due rows are selected under per-poll count and serialized-payload budgets, then use fenced leases and an atomic dispatch-start marker so multiple hosts can share a schedule boundary without a stale claimant dispatching after lease loss or an accepted cancellation racing with queueing. See [Runtime Scheduling](../../../docs/guides/scheduling.md) for authorization, recurrence, capacity, downtime, retention, and at-least-once behavior.

Durable queue registration also registers this diagnostics repository:

```csharp
services.AddWorkableSqlServerDurableQueue(
    connectionString,
    schemaName: "workable");
```

When both methods are used, they must identify the same SQL Server connection and schema. The explicit `AddWorkableSqlServerPersistence(...)` options supply the diagnostics persistence scope regardless of registration order; conflicting stores or conflicting explicit persistence configurations fail during service registration. If the two registrations specify different automatic-deployment values, schema deployment is enabled when either registration enables it.

By default, the SQL Server integration auto-deploys the required schema when the first Workable system needs it. Execution diagnostics and runtime scheduling use the shared `SchemaVersion` table with their own component versions, separate from queue durability and workflow persistence. Successful deployment and validation results are reused by later systems in the same host. A failed result is reused for other systems initializing that component, preventing an unavailable database from receiving a burst of identical startup connections; retrying initialization for the system that already observed the failure makes a fresh attempt. A diagnostics deployment failure does not suppress the first queue-durability, workflow-persistence, or scheduling deployment attempt.

Any execution-diagnostics provider initialization failure produces an `Error`-level log and disables persisted diagnostics for the affected Workable system until the process restarts; the system and application host continue starting. This includes an unavailable SQL Server or database, configuration or permission errors, and a missing or incomplete Workable diagnostics schema. Cancellation still interrupts startup. Durable queue and workflow initialization keep their own failure behavior when they share this initializer; durable queueing retains its existing store-unavailable fallback and retry behavior.

Disable runtime schema deployment when schema changes are managed outside the app:

```csharp
services.AddWorkableSqlServerDurableQueue(
    connectionString,
    schemaName: "workable",
    autoDeploySchema: false);
```

When `autoDeploySchema` is `false`, startup validates that the required schema is already installed and fails if it is missing or incomplete.

The package also exposes an options-object overload when the host wants to bind the integration from configuration:

```csharp
services.AddWorkableSqlServerDurableQueue(new WorkableSqlServerQueueDurabilityOptions
{
    ConnectionString = connectionString,
    SchemaName = "workable",
    AutoDeploySchema = true,
    ClaimBatchSize = WorkableSqlServerQueueDurabilityOptions.DefaultClaimBatchSize,
});
```

When worker profiling is enabled, the SQL Server integration can also capture `Microsoft.Data.SqlClient` command execution as profile timing nodes:

```csharp
services.AddWorkableSqlServerProfiling();
```

This registration is separate from `AddWorkableSqlServerDurableQueue(...)`. Configuring SQL profiling only makes SQL capture available; Workable still emits SQL nodes only for workers whose profiling is enabled. One shared provider observer serves all started Workable systems in the host. It covers direct `SqlConnection` / `SqlCommand` usage and higher-level data access code that ultimately executes through `Microsoft.Data.SqlClient`.

Captured SQL metadata includes the operation kind, bounded SQL statement text, command shape, and bounded parameter previews. Binary parameter values are never retained; their metadata is shown with a `<binary omitted>` value marker and `IsBinaryOmitted` flag. Obvious secret-like parameter names such as `password` or `accessToken` are redacted automatically. Statements are inspected and retained only up to 8,192 characters, at most 32 parameters are retained, aggregate parameter context is limited to approximately 4,096 characters, individual text values are limited to 1,024 characters, exception messages to 1,024 characters, and individual metadata fields to 512 characters. Unsupported application-defined parameter values are represented by a type placeholder without invoking application `ToString()` code. A failure adds its bounded exception details to the original timing node without duplicating the command context. Truncation is reported in the captured context. Commands still active when the worker profile is published are finalized as `Incomplete`. SqlClient command-start diagnostics are disabled outside an eligible Workable profile; completion events remain enabled only while a profiled command is outstanding or an eligible profile is active. See [Work Profiling](../../../docs/concepts/profiling.md#automatic-sql-client-timing) for the complete capture, privacy, and limit behavior.

## Integration Tests

The SQL Server integration test project at `tests/extensions/sqlserver/Workable.SqlServer.Tests` is cross-platform.

- Set `WORKABLE_SQLSERVER_TEST_CONNECTION_STRING` to point at an existing SQL Server instance when you want to manage the database host yourself.
- Or create `tests/extensions/sqlserver/Workable.SqlServer.Tests/appsettings.local.json` with a `Workable:SqlServerTests:ConnectionString` value when you want a local file instead of an environment variable.
- Otherwise the test fixture auto-starts a local SQL Server 2022 container through `docker` or `podman` and reuses it across runs.
- The managed container is named `workable-sqlserver-tests`.
- Set `WORKABLE_SQLSERVER_TEST_CONTAINER_REUSE=false` when you want the fixture to stop containers it creates for the current run instead of keeping them warm for reuse.

That means the same SQL persistence suite can run on Windows, macOS, Linux, and CI runners that have a Docker-compatible runtime available.

The test project includes `appsettings.local.example.json` with a LocalDB-shaped connection string. On Windows, a convenient local setup is:

1. Copy `tests/extensions/sqlserver/Workable.SqlServer.Tests/appsettings.local.example.json` to `tests/extensions/sqlserver/Workable.SqlServer.Tests/appsettings.local.json`.
2. Start LocalDB with `sqllocaldb start MSSQLLocalDB`.
3. Run the SQL integration tests outside the Codex sandbox.

The SQL integration tests create and drop temporary databases on the target instance, so the configured login must be able to connect to `master` and execute `CREATE DATABASE` / `DROP DATABASE`.

## Durable Queue Runtime Behavior

The SQL Server durable queue writes accepted durable workers to the configured schema before returning from enqueue. Without a caller transaction, the integration commits its own insert before returning. With `WorkerOptions.WithSqlServerQueueDurabilityTransaction(connection, transaction)`, the insert participates in the caller's transaction and the queue reader cannot claim the work until that transaction commits. This caller-owned enqueue transaction path requires `QueueDurably()`; persistence-backed idempotency without durable queueing rejects queue requests that supply the queue durability transaction option.

Durable workflows use the same SQL Server store for workflow-run snapshots. Workable initializes workflow persistence support only when a system has durable workflow definitions, persists durable workflow runs in `workable.WorkflowRuns`, scopes recovery by the configured Workable system name, persists accepted workflow pause and cancel requests on that run snapshot, persists retained child completion receipts in `ChildReceiptsJson`, materializes durable workflow runs for the same persistence scope during system startup, resumes ready branches of recovered blocked workflows even while a sibling still needs attention, batches outstanding-child existence checks into one set-based query, and uses one SQL transaction to advance the workflow-run snapshot and enqueue durable child workers at each durable dispatch boundary.

Workflow schema version 5 adds `WorkflowRuns.RunRevision`. The ordered upgrade from version 4 sets existing runs to revision 1. Apply the schema before starting updated hosts if automatic deployment is disabled. Stop older writers before enabling competing recovery because they do not check revisions. SQL Server rejects a stale revision or an expired or replaced child lease in the same transaction that saves the run. If a host dies after saving a successful receipt, the replacement cleans up the matching queue row without replaying that work. Execution before the receipt commit remains at least once.

Upgrading the database schema leaves application compatibility checks in place. A worker with incompatible saved lifecycle settings or a workflow child with an incompatible parent stays in the queue without renewal by that host. For a rejected ready claim with persistent concurrency, a separate SQL update clears only that worker's execution reservation under the matching unexpired lease. The next claim can use the freed capacity. The lease and checkpoint stay intact. If the update fails, lease expiry still releases capacity. The provider groups durable child claims by parent and rechecks the saved dispatch, receipt and unexpired lease at invocation. Concurrent invocations from the same claim batch may share a fresh read. A single child also pays for the final check. No extra table, lease extension or configuration is required. Drain affected work before changing registrations. See [changing application versions](../../../docs/guides/configuration/worker-lifecycle.md#changing-application-versions) and [workflow recovery](../../../docs/guides/workflows.md).

When hosts finish different children at the same revision, Workable reads the affected run by scope and ID. It can combine compatible sibling results and retry with the original leases. Receipt publication seeks the submitted queue keys and holds their update locks through the parent write. An unrelated sibling being cleaned up does not need to participate in this lease check. If a peer already advanced the parent after a confirmed receipt, the earlier owner can finish queue cleanup without overwriting the parent. A peer that started before the parent existed can publish a leased result against its saved dispatch. When an independent receipt arrives during fan-out, the dispatch transaction reads the current revision on its own connection and can save the existing staged IDs with that receipt. These operations use the version 5 workflow table.

SQL Server orders child approvals, rejections, expirations and resolutions against parent cancellation by locking the leased queue row before the workflow row. A cancellation already stored on the parent blocks the decision. A pending approval can still be withdrawn. A replacement can finish cancellation of unfinished children, including retained failures and suspended workers. Existing approval history keeps its configured retention. No schema upgrade is required for these checks.

If a remote parent accepts cancellation before a transactional child stages success, roll back the transaction and propagate the conflict. The runtime can then settle the affected child as canceled. A committed result remains visible until normal retention. See [transactional workflow results](../../../docs/guides/configuration/queue-durability.md#transactional-workflow-results) for recovery after owner loss.

During graceful shutdown, Workable waits for in-progress workflow child receipt writes before flushing queue deletions. When the last blocking child completes during shutdown, the next host can resume the workflow from its saved output without requiring the original queue row.

Claims received too late to join the shutdown interruption snapshot stay recoverable. Restarting the same instance does not renew abandoned leases. Allow time for the old lease to expire and a reader to reclaim the worker. See [stopping and restarting a durable system](../../../docs/guides/configuration/worker-lifecycle.md#stopping-and-restarting-a-durable-system).

SQL Server enforces capacity during claim for automatically started work. An unstarted `DoNotStart()` worker can be claimed for control and reserves capacity only on explicit start. Restarting a failed worker waits for pending failure retention before reserving a new slot. A running executor retains its slot through pause cleanup. After lease expiry, another owner can claim a saved pause, suspension or terminal cleanup without reserving an execution slot. This allows approval expiry to proceed even at the concurrency limit. The owner must still reserve capacity before resuming execution. See [worker recovery](../../../docs/guides/configuration/worker-lifecycle.md).

Configure persistent coordination with `CoordinatePersistently()`, enable durable queueing, and use `WhileExecuting` blocking with `DeferStart` limit behavior when multiple runtimes share the same SQL Server queue.

The queue reader is signal-first. Durable enqueues that Workable commits itself wake the local reader, which coalesces bursts briefly and drains ready rows in configurable batches of 7,500 by default until the queue is empty. After committing a caller-owned transaction, explicitly notify the queue used to enqueue the work so the local reader can start it promptly:

```csharp
var handle = await session.Queue.Enqueue(
    "orders.capture-payment",
    input,
    WorkerOptions.Default.WithSqlServerQueueDurabilityTransaction(connection, transaction),
    cancellationToken);

await transaction.CommitAsync(cancellationToken);
session.Queue.NotifyDurableWorkAvailable();
```

Call the notification only after `CommitAsync` succeeds. Notifications are synchronous and safe to repeat; calls are coalesced while one wake remains pending, but a later call can schedule another drain after the reader consumes that wake. Treat this as a trusted in-process hint rather than exposing it directly to untrusted clients. Notifications wake only the local runtime; rows committed by another process and missed notifications remain covered by fallback polling. Waiting on the returned worker handle issues one immediate notification but does not lower the configured polling interval. Configure that fallback per durable work definition:

```csharp
configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(5));
```

The default fallback polling interval is five seconds. The minimum supported interval is one second.

Durable completion is opt-in for work that needs successful business writes and Workable's final durable cleanup to commit together. It is usually paired with durable queueing:

```csharp
configuration.QueueDurably().CompleteDurably();
```

When durable completion is enabled, executor code must create the SQL transaction and explicitly complete Workable's durable row inside that transaction before committing it:

```csharp
await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

await using var command = connection.CreateCommand();
command.Transaction = transaction;
command.CommandText = "INSERT INTO dbo.Orders (OrderId) VALUES (@OrderId)";
// add parameters, then execute

await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, cancellationToken);
await transaction.CommitAsync(cancellationToken);
return WorkExecutionResult.Success();
```

`CompleteDurablyWithSqlServerTransaction` deletes Workable's durable row using the same lease-fenced transaction. If executor code returns a successful result without calling durable completion, Workable fails the execution instead of marking the worker completed. If the transaction rolls back, the business writes and Workable's durable completion roll back together.

For durable workflow children, the same SQL transaction saves the parent receipt. Pass the successful result before committing if the workflow uses output or messages.

```csharp
var result = WorkExecutionResult.Success(WorkOutput.FromValue(new[] { orderId }));
await context.CompleteDurablyWithSqlServerTransaction(
    connection, transaction, result, cancellationToken);
await transaction.CommitAsync(cancellationToken);
return result;
```

Roll back on error. **Every transactional `DispatchEach` source must use this overload.** Each consuming selector must resolve to an array before Workable deletes the queue entry. The SQL Server store implements `ITransactionalWorkflowReceiptStore` using the version 5 workflow table. The runtime reads back the saved result before resolving an ambiguous execution outcome. See [transactional workflow results](../../../docs/guides/configuration/queue-durability.md#transactional-workflow-results) for migration and recovery details.

Completion cleanup is intentional:

- `Completed` and explicit API `Canceled` workers delete their durable row.
- `Failed` workers keep their row for inspection and later retry or explicit cancellation.
- Shutdown-interrupted workers keep their row. Workable records `WorkerState.Interrupted`, publishes `worker.interrupted`, and allows another runtime to replay the row after its lease expires.

Durable workflow-run cleanup is separate from durable worker-row cleanup. Durable workflow snapshots remain available for startup materialization while their run lifetime is still active. When a workflow reaches a final state, Workable keeps the persisted workflow row until the run no longer has any retained child workers. Completed child workers can age out independently because the workflow run already retains the child completion facts it needs for joins and operator views.

Executor code can tell interruption from explicit cancellation by checking `IWorkExecutionContext.IsInterrupted` when the execution `CancellationToken` is canceled. `IWorkExecutionContext.InterruptionReason` distinguishes shutdown interruption from a lost durable queue lease.

SQL Server requires a matching `LeaseId` and an unexpired lease for renewal, failed-row retention and final cleanup of leased queue entries. This includes cleanup within a caller-owned transaction. At expiry a peer can immediately take the execution slot. A late owner cannot renew or finalize the expired row, even before its replacement claims it. The provider reports lost leases to Workable, which interrupts the affected local workers with `WorkInterruptionReason.LeaseLost`.

## SQL command compilation and reader behavior

Queue, lifecycle, workflow, schedule and execution-diagnostics commands that require DML session settings now apply them before compiling a parameterized inner batch through `sys.sp_executesql`. SQL text and values are bound separately. This allows plan reuse under the required settings within the same command and transaction. Normal recompilation for statistics changes or deferred compilation is still possible. Existing leases, recovery reads, approval history and at-least-once delivery semantics are unchanged. No new schema, stored procedure deployment or server-wide settings are required.

For new persistence commands, bind every value first and call `WithDmlOptions()` once immediately before execution when the statement requires the indexed-table settings. Keep the seven options out of the inner SQL body. The wrapper compiles that body after the options take effect, in the existing transaction. A separate setup command on every write adds another round trip. Workflow writes, transactional enqueues and idempotency reservations now rely on command-scoped options and leave caller session options intact. Keep transaction semantics such as isolation and `XACT_ABORT` explicit where required. Schema scripts establish their settings in a separate batch.

Test new transactional paths against SQL Server with incompatible session settings. Verify commit, rollback, caller settings and expected command round trips. Use the [compilation diagnostics](../../../apps/tools/Workable.PerformanceHarness/README.md#sql-compilation-diagnostics) to compare warmed workloads and the full scenario before attributing recompiles to session options.

Scheduling schema version 3 adds `Status` and `DefinitionName` to the included columns of `IX_WorkableWorkSchedules_RetainedCreator`. The admission query uses a scoped seek on this index with update and serializable range locks. The seven quotas share one aggregate, so work still grows with schedules retained in that system. Existing versions 1 and 2 upgrade in order without losing schedules. The index rebuild can block writes and requires space. Plan the upgrade accordingly. Run `schema apply` before switching providers when automatic deployment is disabled. Validation checks both the version and included columns.

An unrestricted SQL claim reads one extra candidate in ready-index order. If that candidate exists the provider leases only the requested batch and keeps the reader draining. Otherwise it checks for more visible work after leasing. Queue schema version 6 and the ready index definition are unchanged. The reader uses the provider's final-entry exhaustion indication to avoid a redundant query. Other providers keep draining until empty by default. See [queue notifications](../../../docs/guides/configuration/queue-durability.md#operational-notes) and [SQL benchmark diagnostics](../../../apps/tools/Workable.PerformanceHarness/README.md#measuring-durable-sql-batches-and-queue-traffic).

## Schema CLI

The SQL Server integration includes a CLI project at `apps/tools/Workable.SqlServer.Cli`.

`schema generate` emits the complete current schema for a fresh installation. `schema apply` and runtime auto-deployment first inspect the component versions in `SchemaVersion`: an empty database receives the current schema directly, while a versioned database runs only the ordered migrations newer than its installed queue, workflow, diagnostics, or scheduling version. A database containing Workable tables without version metadata is rejected as an ambiguous legacy or partial deployment instead of being silently treated as fresh.

Generate the schema script:

```powershell
dotnet run --project apps\tools\Workable.SqlServer.Cli -- schema generate --schema workable --output workable.sql
```

Print the schema script to stdout:

```powershell
dotnet run --project apps\tools\Workable.SqlServer.Cli -- schema generate --schema workable
```

Apply the schema directly:

```powershell
dotnet run --project apps\tools\Workable.SqlServer.Cli -- schema apply --connection-string "Server=(localdb)\MSSQLLocalDB;Database=Workable;Integrated Security=true;TrustServerCertificate=true" --schema workable
```

Generate the schema only when a project or solution contains Workable configuration that needs SQL Server persistence:

```powershell
dotnet run --project apps\tools\Workable.SqlServer.Cli -- schema generate --solution .\Workable.slnx --schema workable --output workable.sql
```

Deploy after scanning a project or solution:

```powershell
dotnet run --project apps\tools\Workable.SqlServer.Cli -- schema apply --project .\src\MyApp\MyApp.csproj --connection-string "Server=(localdb)\MSSQLLocalDB;Database=Workable;Integrated Security=true;TrustServerCertificate=true" --schema workable
```

`--project` can be repeated, and `--solution` scans all non-test projects in the solution. Pass `--include-tests` when a test project is intentionally part of the scan. `schema apply` also accepts repeated `--connection-string` values so the same detected schema requirements can be deployed to multiple databases.

The scanner looks for runtime scheduling, durable queue configuration, persistence-backed idempotency configuration, persistence-backed concurrency configuration, durable workflow configuration, and execution-diagnostics persistence registration or work configuration. If connection strings or schema names are supplied dynamically through application configuration, pass them to the CLI explicitly; literal `AddWorkableSqlServerPersistence("...", schemaName: "...")` and `AddWorkableSqlServerDurableQueue("...", schemaName: "...")` values can be discovered automatically.

You can also provide the connection string with `WORKABLE_SQLSERVER_CONNECTION_STRING`:

```powershell
$env:WORKABLE_SQLSERVER_CONNECTION_STRING="Server=(localdb)\MSSQLLocalDB;Database=Workable;Integrated Security=true;TrustServerCertificate=true"
dotnet run --project apps\tools\Workable.SqlServer.Cli -- schema apply --schema workable
```

The generated current schema and the ordered upgrade migrations are owned by the same `WorkableSqlServerSchema` helper used by the runtime initializer, so the CLI and runtime stay in sync.
