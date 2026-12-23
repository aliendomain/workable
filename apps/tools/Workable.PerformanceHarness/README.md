# Workable Performance Harness

This is an opt-in runner for maintainers working on Workable runtime, query, view, and realtime internals. It is not part of the normal test suite because the output is timing-oriented and machine-dependent.

Run it from the repository root:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --workers 1000 --view-subscriptions 6 --view-iterations 50
```

Useful quick run:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --workers 100 --view-subscriptions 3 --view-iterations 10
```

Write scenario metrics to CSV:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --scenario all --csv-output .\artifacts\performance\scenario-baseline.csv
```

Repeat a scenario and include per-run plus min/median/max/mean/spread summary rows in the same CSV:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --scenario signalr-fanout-matrix --workers 10000 --repeat-runs 5 --csv-output .\artifacts\performance\signalr-repeat.csv
```

Durable queueing with persistence-backed idempotency:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --queue-mode durable-idempotent --workers 1000 --parallelism 16
```

Durable queueing without idempotency requirements:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --queue-mode durable-non-idempotent --workers 1000 --parallelism 16
```

The harness queues simple workers while concurrently recomputing overview component views. It reports worker throughput, completion latency, overview view latency, serialized payload size, event-delivery behavior, read-model diagnostics, and selected retained-memory snapshots.

## Scenario catalog

In-memory scenario suite:

- `all` runs the full in-memory named scenario suite below. `scenarios-all` is accepted as a compatibility alias for existing benchmark notes.
- `queue-only` measures authoritative queue acceptance plus read-model catchup for queued workers that do not start.
- `dequeue-only` measures the handoff from `Start` action dispatch to executor start for already-queued workers.
- `start-to-completion` measures end-to-end queue-to-completion latency for workers that start immediately.
- `completion-only` measures starting and completing a prefilled queued set.
- `mixed-queue-complete` measures a balanced mix of queueing new queued workers while starting an equally sized prefilled queued set.
- `completion-while-queue-heavy` measures completion throughput while queue traffic dominates the mixed workload.
- `queue-while-completion-heavy` measures queue throughput while completion traffic dominates the mixed workload.
- `mixed-90-10` measures a mixed workload with roughly 90% queueing and 10% completion.
- `mixed-50-50` measures a mixed workload with roughly even queueing and completion work.
- `mixed-10-90` measures a mixed workload with roughly 10% queueing and 90% completion.
- `read-model-latency` measures one-update-at-a-time latency from queue acceptance to read-model application.
- `visibility-latency` measures how long it takes newly queued workers to become query-visible.
- `index-update-cost` measures queue throughput and read-model/index catchup cost for a large queued batch.
- `memory-growth` measures retained managed and private memory growth after queueing queued workers.
- `memory-release-after-purge` measures how much in-memory worker state is released after completed workers are explicitly purged.
- `event-fanout` measures steady-state publish and subscription fanout cost across subscription counts and filter shapes.
- `event-delivery` measures publish cost while subscriptions actively drain events and report delivered versus dropped counts.
- `change-stream-fanout` measures the intended state-watcher path with active `IWorkChangeStream` readers across subscription counts and reports delivered, coalesced, and dropped changes.
- `subscription-churn` measures subscription attach/detach throughput and latency.
- `subscription-memory-release` measures retained managed and private memory after large subscription sets are disposed.
- `publish-under-churn` measures worker publish/completion throughput while subscriptions are continuously created and removed.

Focused opt-in scenarios:

- `event-fanout-matrix` runs the same event fanout matrix logic as `event-fanout`, but as a dedicated single-scenario command for focused baselines.
- `signalr-fanout-matrix` measures realtime transport fanout with a dedicated Kestrel host, live SignalR connections, low-latency publish windows, warmup validation, and bounded delivery waits.
- `durable-sql-steady` repeats verified worker, workflow and schedule persistence operations after a separate warmup for each.
- `durable-sql-batches` measures fixed-size claims and cleanup with and without persisted worker recovery data.
- `durable-worker-claim-isolation` preloads durable SQL rows outside the runtime, starts a durable worker host, and isolates startup claim/materialization time, read-model catchup, claim diagnostics, and remaining durable-row counts.
- `durable-worker-lifecycle-breakdown` measures SQL-backed durable worker admission, queue-to-executor-start latency, completion observation, read-model catchup, durability diagnostics, and durable row counts. Its `completed_per_sec` metric uses the observed window from the first queue start to the last completion observation so the reported throughput is stable even when completion observers have already drained by the time the harness awaits them. Run it with `--queue-mode durable-idempotent` or `--queue-mode durable-non-idempotent`.
- `durable-memory-release-after-purge` measures durable worker memory retention before purge, after purge-driven cleanup, and after a clean restart. Run it with `--queue-mode durable-idempotent` or `--queue-mode durable-non-idempotent`.
- `durable-workflow-memory-recovery` measures durable workflow memory retention across interrupted runs, recovery completion, and a clean restart. Run it with `--queue-mode durable-idempotent` or `--queue-mode durable-non-idempotent`. Shutdown can begin as soon as the expected queue rows exist. Compare `started_children_before_restart` with the expected branch count when interpreting the result. Some children may enter an executor for the first time after restart. The recovery timer includes waiting for the five-second purge policy to clear the store.

Legacy lifecycle benchmark:

- `lifecycle-fanout` is the original mixed runtime/query benchmark path. It can run against in-memory and durable queue modes and reports worker lifecycle plus overview fanout in one pass.

Queue-mode rules:

- All named scenarios in the in-memory suite require `--queue-mode in-memory`.
- The durable focused scenarios require a durable queue mode.
- `lifecycle-fanout` is the only non-named scenario path that supports both in-memory and durable queue modes.

When durable queueing is enabled and `--durability-connection-string` is omitted, the harness uses the same SQL discovery behavior as the SQL Server integration tests:

- `WORKABLE_SQLSERVER_TEST_CONNECTION_STRING` wins when it is set.
- Otherwise the harness looks for `docker` or `podman`, starts or reuses the `workable-sqlserver-tests` SQL Server container, and connects through the published port. OrbStack works through its Docker-compatible CLI.
- `WORKABLE_SQLSERVER_TEST_CONTAINER_RUNTIME`, `WORKABLE_SQLSERVER_TEST_CONTAINER_IMAGE`, and `WORKABLE_SQLSERVER_TEST_CONTAINER_REUSE` are honored the same way as the integration test suite.

The harness defaults to the `workable_perf` schema. Select the database and schema with `--durability-connection-string` and `--durability-schema`. Use a disposable store. Scenarios that require a clean fixture reset their rows even when `--durability-reset-store false` is supplied.

Use `--durable-enqueue-batch-size` and `--durable-enqueue-batch-window-ms` to tune SQL durable enqueue microbatching during admission sweeps. Batching is the default durable SQL enqueue path; these flags only change the size and coalescing window used by the run.

Use `--durable-claim-batch-size` to tune how many ready SQL durable queue rows each reader claim attempts to reserve before handing work back to the in-memory runtime.

Use `--durable-claim-sample-capacity` to retain a bounded set of recent per-claim diagnostic samples. The default is `0`, so detailed sampling is off unless a run explicitly enables it.

Use `--help` to see all options.

## Measuring durable SQL batches and queue traffic

Use a disposable database and set `WORKABLE_SQLSERVER_TEST_CONNECTION_STRING` first. The default setup resets the benchmark schema, including queue entries, payloads and recovery snapshots. Use a dedicated database even when running with `--durability-reset-store false`. These scenarios explicitly prepare a clean store.

```powershell
dotnet build apps/tools/Workable.PerformanceHarness -c Release
dotnet run --project apps/tools/Workable.PerformanceHarness -c Release --no-build -- --scenario durable-sql-batches --queue-mode durable-idempotent --workers 10000 --csv-output batches.csv
dotnet run --project apps/tools/Workable.PerformanceHarness -c Release --no-build -- --scenario durable-worker-lifecycle-breakdown --queue-mode durable-idempotent --workers 10000 --parallelism 16 --sql-diagnostics client --csv-output lifecycle.csv
```

`durable-sql-batches` requires a positive multiple of 80 workers **per condition**. Each wave exercises 80 ordinary rows and 80 rows with a synthetic generation-one running snapshot and checkpoint. It alternates condition order and the order of the 32- and 48-entry claims. Each condition ends with a single lease-checked cleanup of 80 entries. Setup, data checks and final row counts are outside the individual timings. The harness rejects missing or duplicate workers, wrong inputs, incorrect recovery state and leftover rows. It reports sample count, mean, p50, p95, p99 and maximum milliseconds for each operation. Use the lifecycle scenario for execution throughput. The fixed batches exercise provider calls directly and do not run handlers or measure checkpoint creation.

### Clean and churn workloads

`durable-sql-steady` and `durable-sql-batches` support `--sql-fixture` and `--sql-diagnostics indexes`. Use a separate disposable database for each side of a comparison. The fixture setting controls preparation. Index diagnostics record the physical state SQL Server actually provided.

| Fixture | Preparation |
| --- | --- |
| `current` | Default. Reset queue and workflow data as usual. SQL Server can retain recently deleted entries. |
| `clean` | Install the schema without resetting existing rows. Check that the queue and workflow data are empty and that the sampled indexes have no live records, ghosts or version ghosts before warmup. Use a new database for each run. |
| `churn` | Reset the benchmark queue and workflows. Prefill 6,400 workers and remove them with normal claims and lease-checked cleanup in groups of 80. Before the schedule phase of the steady scenario, create and clear two 260-schedule scopes through the scheduling fixture. |

Set `WORKABLE_SQLSERVER_TEST_CONNECTION_STRING` to an isolated database before each command. Use the same scenario, size and warmup for both fixtures.

```powershell
dotnet run --project apps/tools/Workable.PerformanceHarness -c Release --no-build -- --scenario durable-sql-batches --queue-mode durable-idempotent --sql-fixture clean --sql-diagnostics indexes --workers 800 --csv-output clean.csv
dotnet run --project apps/tools/Workable.PerformanceHarness -c Release --no-build -- --scenario durable-sql-batches --queue-mode durable-idempotent --sql-fixture churn --sql-diagnostics indexes --workers 800 --csv-output churn.csv
dotnet run --project apps/tools/Workable.PerformanceHarness -c Release --no-build -- --scenario durable-sql-steady --queue-mode durable-idempotent --sql-fixture churn --sql-diagnostics indexes --warmup-workers 20 --workers 240 --csv-output steady-churn.csv
```

The clean check and index diagnostics require permission to read `sys.dm_db_index_physical_stats` for the benchmark tables. The harness uses detailed, table-scoped snapshots of in-row leaf data. Each metric name starts with `queue` or `schedule`, then the phase and SQL index name. `initial` verifies the clean fixture. `before` and `after` bracket measured operations outside their timers. In the steady scenario these follow warmup and precede final schedule cleanup. Worker warmup can itself produce ghosts. A repeated run can fail the clean check even when the previous run left no live rows.

| Suffix | Meaning |
| --- | --- |
| `_records` | Leaf records currently present |
| `_ghosts` | Deleted index entries awaiting physical removal |
| `_version_ghosts` | Deleted entries retained for outstanding row versions |
| `_pages` | Allocated leaf pages across partitions |
| `_depth` | Maximum index depth |

Page counts measure index size. Use a separate execution plan capture for logical reads. SQL Server background cleanup can remove ghosts at any time, even during fixture preparation. Report observed counts with timings, retain zero-ghost samples and avoid drawing conclusions from fixture labels alone. The snapshots can warm data pages, so compare like diagnostic modes and repeat with diagnostics off. Fixture preparation and verification contribute to process wall time. The per-operation timers exclude them. Batch tests check the exhaustion signal after both the first claim and the last claim of each wave. Claim metrics also separate `_first` and `_last` samples. For example, compare `ordinary_claim_48_first_p50_ms` with `ordinary_claim_48_last_p50_ms` to isolate the case where the provider needs to check for exhaustion. A one-wave run emits only the positions it exercises.

### SQL compilation diagnostics

Use a disposable SQL Server database with permission to create, start, inspect and drop server Extended Events sessions. The harness accepts `--sql-diagnostics compilation` on durable scenarios. The default is `off`. Run timing comparisons with tracing disabled and use separate diagnostic runs to explain the results.

```powershell
dotnet run --project apps/tools/Workable.PerformanceHarness -c Release --no-build -- --scenario durable-sql-steady --queue-mode durable-idempotent --warmup-workers 20 --workers 500 --sql-diagnostics compilation --csv-output steady.csv
dotnet run --project apps/tools/Workable.PerformanceHarness -c Release --no-build -- --scenario durable-workflow-memory-recovery --queue-mode durable-idempotent --workers 16 --sql-diagnostics compilation --csv-output recovery.csv
dotnet run --project apps/tools/Workable.PerformanceHarness -c Release --no-build -- --scenario durable-sql-batches --queue-mode durable-idempotent --workers 800 --sql-diagnostics compilation --csv-output prefill.csv
```

`durable-sql-steady` resets the configured benchmark queue and workflow tables for the current and churn fixtures, even with `--durability-reset-store false`. It also uses the scheduling fixture in `workable_perf_scheduling` with a unique persistence scope that it clears afterward. The scope accumulates active schedules during measurement. Warmup and measured iterations combined may total up to 20,000. Each phase runs serially and excludes setup, warmup and final fixture cleanup from its counters and timings.

| Metric prefix | One measured iteration |
| --- | --- |
| `worker` | Enqueue one worker, verify the claimed identity and delete with its lease. |
| `workflow` | Upsert one running snapshot, read back the run ID and status and delete the run. |
| `schedule` | Create one future schedule and read back its ID. |

Other durable scenarios use the `sql` prefix and count the entire scenario, including setup, prefill, restart and cleanup. Use the steady scenario to separate recurring costs from startup. It measures provider calls directly and omits handler execution, workflow branches and schedule dispatch.

| Metric suffix | Interpretation |
| --- | --- |
| `_rpc`, `_batches` | Completed SQL RPC and language batch events. Connection resets and setup can contribute. |
| `_recompiles` | Total SQL statement recompile events. Initial compilation and plan cache misses are outside this count. |
| `_recompile_set` | Changed session options. Investigate any nonzero result in these scenarios. |
| `_recompile_deferred`, `_recompile_statistics`, `_recompile_schema`, `_recompile_other` | Deferred statement compilation, statistics changes, schema changes and remaining SQL Server causes. Compare like workloads before treating them as regressions. |

A unique application name identifies the benchmark connections. Untagged database activity is outside the measurement. A temporary `WorkablePerf_` session uses an event counter and a histogram of recompile cause IDs. These targets retain aggregates only. Missing activity, dropped events or buffers, truncated targets and inconsistent totals fail the diagnostic. The harness drops the session on exit. After a process crash, inspect the disposable instance for orphaned sessions. Startup is disabled.

### Lifecycle overlap diagnostics

The `client` and `scheduler` modes of `--sql-diagnostics` apply to `durable-worker-lifecycle-breakdown` only.

| Mode | Behavior |
| --- | --- |
| `off` | Default. No listener or server tracing. Use this for the primary comparison. |
| `client` | Observe SqlClient insert, ready claim and cleanup command intervals. Requires no Extended Events permissions. |
| `scheduler` | Also create a temporary server Extended Events session on an isolated SQL Server instance. Requires create, start, view and drop permissions. |

The scheduler option filters completed RPCs to this process and database, with a minimum duration of 2 ms. It captures session and scheduler identifiers with statement collection disabled. The in-memory ring buffer is bounded. The session name starts with `WorkablePerf_`, startup is off, and the harness drops it on exit. After a process crash check for an orphaned session on the isolated instance. Allow for a final event dispatch interval outside the timed work. A truncated or incomplete target disables scheduler attribution. If a sampled SQL session changes schedulers or has no scheduler observations, affected overlaps are unknown. A stable sampled assignment is an estimate. Short commands and changes between samples can be missed.

`sql_insert_*` groups inserts by the other observed commands already running on different SQL sessions for at least 2 ms before and after insert submission. `idle` means no qualifying overlap. `same` means at least one shared scheduler, `different` means only other schedulers and `unknown` means insufficient scheduler data, including all overlaps in client mode. An overlap alone does not establish a wait. Client command intervals end when SqlClient returns the reader or completes the command. The existing lifecycle claim duration includes consuming and materializing results. Avoid adding overlapping durations.

The listener retains at most 100,000 command samples per run. Check `sql_samples_omitted`, `sql_command_errors`, `sql_scheduler_events` and `sql_scheduler_incomplete` before interpreting timings. No payloads, parameter values, SQL statements or connection strings are included in the metrics.

### Repeatable comparison

1. Use identical SDK, runtime, SQL build, database settings, isolation, worker count, producer concurrency and host settings. Record the revisions and server topology. Use a fresh isolated database or consistently reset the benchmark schema. Avoid other load, affinity changes and connection-pool manipulation.
2. Alternate baseline-first and candidate-first pairs. Retain every run, including slow ones. Check accepted, executor, completed and remaining entry counts and reader, cleanup and lease failures. Report correctness failures separately.
3. Compare paired changes and their range alongside process medians and tail latency. Record claim attempts, empty claims, entries per claim and queue-to-start latency. Repeat with diagnostics enabled on both builds, reporting tracing overhead separately. A no-overlap subset cannot establish the overall effect.
4. Confirm on a dedicated test SQL Server with representative network and log storage before extrapolating LocalDB results. Check compilation events, CPU, logical reads and waits. Faster individual calls can increase traffic.

After building Release, run `./apps/tools/Workable.PerformanceHarness/Test-DurableSqlBenchmarks.ps1` to exercise the CLI and verify CSV counts and group totals. Add `-Indexes` on a fresh database to verify clean and churn boundaries, live-row counts and diagnostic output. Add `-Scheduler` for scheduler attribution and `-Compilation` for prefill, steady-state and workflow recovery checks on a disposable instance with Extended Events permissions. The compilation check expects zero SET recompiles and zero standalone batches for steady workflow persistence.

## BenchmarkDotNet baselines

The project also includes focused BenchmarkDotNet baselines for the hot paths identified during performance review. These are separate from the scenario harness above.

Run the default baseline set:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --benchmarks
```

The default `--benchmarks` command runs only benchmark classes whose names contain `Baseline`. That keeps the million-worker stress benchmark opt-in.

BenchmarkDotNet writes CSV, GitHub-flavored Markdown, and HTML reports under `BenchmarkDotNet.Artifacts/results`.

The benchmark command exits nonzero when BenchmarkDotNet reports a failed benchmark, a critical validation error, or no benchmark summaries. Treat an `NA` result as a failed run rather than as a timing result. Benchmarks that consume or mutate their prepared fixture must either recreate it for every invocation or use `InvocationCount(1)` so repeated measurement does not observe exhausted state.

BenchmarkDotNet multimodal-distribution warnings are not execution failures, but the affected result is not suitable for a regression decision by itself. Rerun that benchmark group in isolation and use a job whose measured iteration is long enough for the operation. If the focused distribution remains multimodal, report the modes separately or benchmark the underlying states separately instead of comparing only the combined mean.

The workflow microbenchmarks batch `4096` workflow runs inside each measured invocation and use `OperationsPerInvoke` so BenchmarkDotNet still reports per-workflow cost while ShortRun stays above the minimum-iteration guidance.

Realtime transport delivery is intentionally measured through the scenario runner rather than the default BenchmarkDotNet baseline set. The async SignalR delivery path is a better fit for the harness-style scenarios above because they can do explicit warmup, event-count validation, bounded end-to-end waits, and a dedicated low-latency host configuration.

Run a single benchmark group:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --benchmarks --filter *BaselineWorkerQuery*
```

Run the opt-in million-worker query stress benchmark:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --benchmarks --filter *StressMillionWorkerQuery*
```

Current benchmark groups:

- `BaselineWorkerQueryBenchmarks` measures broad first-page worker queries, exact identifier-index queries, and identifier key-type facets at 100, 10,000, and 100,000 queued workers.
- `BaselineActorWorkerQueryBenchmarks` measures exact originating-actor queries at approximately 100% and 1% selectivity across the same worker-count scale.
- `BaselineReadModelPublishBenchmarks` measures the cost of flushing one new worker update into already-large read-model snapshots at 100, 5,000, and 25,000 queued workers.
- `BaselineAuthorizedBulkActionBenchmarks` measures authorized `ExecuteAll(Cancel)` over queued workers at 100, 1,000, and 5,000 workers.
- `BaselineDurableLifecycleBenchmarks` measures representative SQL-backed queue, complete, queued-start action, and caller-owned transaction commit/notify paths.
- `BaselineSqlSchemaInitializationBenchmarks` measures application-host startup with an installed SQL schema across 1, 8, and 32 Workable systems, isolating whether schema validation scales per host or per system. `BaselineUnavailableDiagnosticsStartupBenchmarks` measures the corresponding fail-open path against one unavailable diagnostics database and verifies that later systems reuse the failed deployment result.
- `BaselineSqlScheduleCreationBenchmarks` measures schedule creation with 0, 1,000, and 10,000 retained schedule records. `BaselineSqlScheduleHistoryCompletionBenchmarks` measures occurrence completion and retention enforcement with 0, 10,000, and 100,000 retained occurrences. `BaselineSqlScheduleCompletionContentionBenchmarks` compares sequential and concurrent completion inside one system so system-scoped retention-lock contention remains visible.
- `BaselineSqlScheduleQueryBenchmarks` measures the maximum 1,000-row initial and continued schedule-list provider surfaces plus a consolidated 100-row management overview command. `BaselineSqlScheduleOccurrenceQueryBenchmarks` measures bounded occurrence-history reads at configured retention scales.
- `BaselineSqlScheduleBacklogBenchmarks` measures the real polling and dispatch loop with 25, 100, and 1,000 simultaneously due schedules. `BaselineIdleSchedulerQueueBenchmarks` compares a 100,000-worker in-memory queue batch with SQL scheduling disabled and enabled-but-idle.
- `BaselineExecutionDiagnosticsHealthBenchmarks` measures steady-state reads of not-configured, healthy, and unhealthy persistence status plus dynamic capabilities after initialization failure. `BaselineExecutionDiagnosticsHealthHttpBenchmarks` measures the authorized HTTP diagnostics response that exposes that status.
- `BaselineDurableSoakBenchmarks` measures larger SQL-backed queue, completion, and follow-up query batches to catch durable memory or latency regressions.
- `BaselineWorkflowDispatchBenchmarks` measures single-dispatch workflow startup and completion overhead and reports per-workflow cost from batched invocations.
- `BaselineWorkflowParallelJoinBenchmarks` measures parallel branch fan-out and join bookkeeping across branch counts and reports per-workflow cost from batched invocations.
- `BaselineWorkflowChildControlBenchmarks` measures pause propagation across 32,768 authoritative workflow children, waiting for read-model quiescence before and after the measured operation so background publication cannot race the result.
- `BaselineDurableWorkflowRecoveryBenchmarks` measures startup recovery for interrupted durable workflow runs.
- `BaselineDurableChildReconnectBenchmarks` measures startup with a persisted child receipt and verifies the identity and execution count of each recovered branch.
- `BaselineHttpApiBenchmarks` measures end-to-end HTTP queue, worker action, and workflow control requests.
- `BaselineHttpQueryBenchmarks` measures HTTP worker detail and worker-summary query routes over seeded data.
- `BaselineMcpBenchmarks` measures MCP workflow and worker control tool routing.
- `BaselineMcpQueryBenchmarks` measures MCP worker query, summary, and detail tools over seeded data.
- `BaselineAuthorizationBenchmarks` measures authorization-sensitive queue, query, and workflow execution paths.
- `BaselineAuthorizationResolutionBenchmarks` isolates matching-snapshot session creation, mismatched-snapshot fallback resolution, and access description, including allocation counts for the asynchronous authorization entry points.
- `BaselineIdempotencyBenchmarks` measures persistence-backed idempotency acceptance, duplicate rejection, and duplicate contention.
- `BaselineProfilingAdmissionBenchmarks` measures bounded automatic-node omission accounting, temporary full-capture rule misses at zero and maximum active rules, the worst case where 1,000 matching rules have pending exhausted leases, and completion of 1,000 one-shot rules.
- `BaselineProfilingExecutionBenchmarks` compares complete worker execution with profiling explicitly off, bounded to 10 automatic nodes, and full capture. Each worker performs 100 application profile steps and emits 100 HTTP activities. The synchronous cases leave diagnostic persistence unregistered to isolate profile collection and publication; the persisted cases measure profiling off versus full capture when profile snapshot materialization and persistence run on the diagnostics writer.
- `BaselineExecutionDiagnosticsLoggingBenchmarks` compares 100 structured logs per work with persistence off, full persistent capture, a 10-log artifact bound, and a deliberately blocked/saturated diagnostics writer.
- `BaselineExecutionDiagnosticsPolicyBenchmarks` measures cached persistent-capture policy resolution with no rules, 1,000 unrelated rules, and 1,000 matching rules.
- `BaselineProfilingHttpBenchmarks` measures the process-wide listener tax, admitted and post-cap HTTP activity overhead, concurrent HTTP sampling at the profile cap, and the actual admitted-request path with a 1,000,000-character URI.
- `BaselineProfilingHttpUriBenchmarks` measures sanitized URI capture at 128, 32,768, and 1,000,000 path characters.
- `BaselineProfilingFinalizationBenchmarks` measures profile publication with zero, 100, and 1,000 settled pending instrumentation operations.
- `BaselineProfilingSnapshotBenchmarks` measures large flat and deeply nested profile snapshot publication plus bounded deep-tree text rendering.
- `BaselineProfilingTeardownBenchmarks` measures unregistering one system while a shared HTTP observer tracks active requests for eight systems.
- `BaselineSqlProfilingBenchmarks` measures successful, failed, and unsupported-value SQL profile context capture.
- `BaselineSqlProfilingListenerBenchmarks` measures SqlClient event admission with no SQL listener, outside a Workable profile, and inside an eligible Workable profile. It batches 50,000,000 checks per invocation and reports per-check cost.
- `BaselineIterationStatusReplayBufferBenchmarks` compares the original front-removal replay buffer with indexed eviction and isolates aggregate payload-byte accounting overhead.
- `BaselineIterationStatusPublishBenchmarks` measures actual publication across payload sizes and subscriber counts.
- `BaselineIterationStatusConcurrencyBenchmarks` measures parallel publication through one system stream and independent system streams.
- `BaselineIterationStatusSystemRetentionBenchmarks` measures steady-state publication at the full system replay limit across 4,096 to 65,536 iteration buffers.
- `BaselineIterationStatusReplayBenchmarks` measures completed-stream replay for short resume windows and the full default buffer.
- `StressMillionWorkerQueryBenchmarks` measures broad and indexed first-page queries over 1,000,000 queued workers. This benchmark is intentionally excluded from the default filter.

### Durable worker costs and restart

Use a disposable SQL database. The fixture resets the queue and workflow tables, and the approval case writes synthetic decision history subject to normal retention. The transition group is opt-in. Run it with the reconnect group from the repository root.

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --benchmarks --filter '*DurableWorkerTransitionBenchmarks*' '*DurableChildReconnectBenchmarks*'
```

Each transition iteration warms one worker outside the measurement and then queues **16 workers serially**. BenchmarkDotNet reports elapsed time and allocations per completed worker. The harness checks successful completion, worker identity and attempt count. Use the existing durable soak and lifecycle scenarios for concurrent throughput.

| Case | Measured work |
| --- | --- |
| `Complete` | A single successful execution through the SQL queue |
| `RetryOnce` | One transient failure, a configured 1 ms delay with zero jitter and one successful retry. The elapsed time includes timer scheduling. |
| `StartAndComplete` | Queue with automatic start disabled, wait for the worker to become queryable, start at the observed revision and wait for completion. The fixture waits 10 ms between unsuccessful queries. |
| `SaveCheckpoints` | 32 sequential integer checkpoint writes and one read of the latest value per worker. Setup also verifies the last value and generation in SQL before the warm-up worker finishes. |
| `ApproveAndReadHistory` | Hold before execution, approve as a distinct authenticated reviewer, read exactly one matching decision and complete. The fixture uses in-process sessions with authorization disabled and measures neither external identity resolution nor human wait time. |

For cross-version comparisons, keep the measured methods, warm-up and assertions identical. Treat unavailable operations as N/A. Comparing a checkpointed or approved worker with `Complete` on the same revision estimates the extra cost of that workload. It does not isolate one SQL write.

The reconnect case starts either two or eight parallel children. Setup waits for a running workflow with a saved completion receipt for branch zero and durable rows for exactly the remaining children. It rechecks those conditions after shutdown and expires leases before timing. The measurement includes host startup and waits for workflow execution to finish without the status polling interval. The run must complete with zero replays of the finished child and one execution of each outstanding child under its original worker ID. These counts describe this controlled handoff. Delivery remains at least once. Compare only runs with the same setup and completion barrier.

### Scheduling baseline

The initial scheduling baseline on 2026-09-10 ran on an Apple M5 Max with .NET 10.0.8 and BenchmarkDotNet 0.15.6. The SQL cases used the auto-managed SQL Server 2022 container. Representative storage results were:

| Operation | Empty/small store | Medium store | Large store |
| --- | ---: | ---: | ---: |
| Create schedule, retained schedules 0 / 1,000 / 10,000 | 28.31 ms | 55.54 ms | 123.91 ms |
| Complete occurrence, retained occurrences 0 / 10,000 / 100,000 | 30.75 ms | 80.88 ms | 434.10 ms |
| List recent schedules, retained schedules 1,000 / 10,000 | 40.28 ms | 125.57 ms | — |
| List recent occurrences, retained occurrences 100 / 10,000 / 100,000 | 19.13 ms | 35.39 ms | 193.51 ms |

The end-to-end polling and dispatch benchmark, with observation limited to four SQL checks per second, measured:

| Simultaneously due schedules | Drain time | Managed allocation |
| ---: | ---: | ---: |
| 25 | 1.360 s | 7.35 MB |
| 100 | 8.293 s | 30.08 MB |
| 1,000 | 103.306 s | 521.41 MB |

The 1,000-schedule result had a 0.359-second standard deviation across the three measured iterations, so the approximately 9.7-completion-per-second ceiling was repeatable. Enabling an otherwise idle scheduler did not regress the 100,000-worker in-memory queue baseline: scheduling disabled measured 1.248 seconds and enabled measured 1.210 seconds, within short-run variance.

The follow-up replaced the exclusive application lock and repeated full-history count/sum with a compact occurrence-usage row per persistence scope and work system. The row keeps the exact count and payload totals transactional, while ordered history is traversed only when a completion actually crosses a retention limit. Twenty-five simultaneous completions at the 10,000-occurrence count boundary initially improved from 887.55 ms to 200.69 ms; the sequential comparison improved from 1,460.13 ms to 749.65 ms. Completing one occurrence with 100,000 retained entries improved from 434.10 ms to 328.82 ms despite intentionally exercising the pruning path.

The final deadlock-hardening pass made schedule creation, occurrence completion, and terminal cleanup acquire the same per-system coordination range before schedule-table locks. Its focused rerun measured 25 simultaneous completions at 276.55 ms and sequential completion at 865.78 ms, still 3.21x and 1.69x faster than the original implementation. Final schedule creation measured 35.79 ms with no retained schedules, 64.86 ms with 1,000, and 134.75 ms with 10,000. The consistent lock order prevents creation and cleanup from taking opposing primary-key and due-index ranges while leaving different Workable systems independent.

The scheduler next changed to dispatch each claimed batch concurrently and measure its one-second rate limit from the start of the polling interval. A final greenfield pass separated backlog draining from fallback polling: while due work remains, the scheduler now claims the next bounded batch immediately. The one-second poll remains only for idle cross-process discovery and error backoff. Repeating the end-to-end backlog benchmark at each stage produced:

| Simultaneously due schedules | Initial | One-second batches | Continuous drain | Final lock order | Final change | Final allocation |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 25 | 1.360 s | 581.3 ms | 579.5 ms | 572.7 ms | 2.37x faster | 7.40 MB |
| 100 | 8.293 s | 3.696 s | 1.654 s | 1.689 s | 4.91x faster | 27.61 MB |
| 1,000 | 103.306 s | 39.904 s | 12.054 s | 14.226 s | 7.26x faster | 430.16 MB |

The final 1,000-item result has a 0.180-second standard deviation and drains at approximately 70 schedules per second on the baseline machine. `MaximumDispatchesPerBatch` and `MaximumClaimedPayloadBytesPerBatch` continue to bound concurrent host and database pressure without imposing an artificial per-second ceiling.

The 2026-09-11 review fix added per-host availability intervals and piggybacked their one-second observation on the existing claim query. The focused backlog rerun measured 590.1 ms for 25 due schedules, 1.655 seconds for 100, and 12.737 seconds for 1,000, keeping throughput within or better than the final lock-order run. The 100,000-worker idle comparison measured 1.427 seconds with scheduling disabled and 1.445 seconds enabled, within short-run variance. Corrected maximum-page schedule-list benchmarks measured recent/active queries at 43.44/41.72 ms with 1,000 retained schedules and 129.65/121.32 ms with 10,000 retained schedules. After adding keyset pagination and its matching active-list index, the focused query suite measured recent/active/continued-active pages at 33.36/27.96/26.91 ms with 1,000 retained schedules and 44.78/43.33/41.23 ms with 10,000 retained schedules.

The consolidated management overview now has its own benchmark with 100-row recent and upcoming pages. After restricting exact metric aggregation to active rows, it measured 102.48 ms and 593.82 KiB with 1,000 retained schedules, and 124.29 ms and 569.30 KiB with 10,000 retained schedules. The same final run measured recent/active/continued-active maximum pages at 27.98/26.55/23.50 ms with 1,000 retained schedules and 41.61/36.27/37.96 ms with 10,000 retained schedules.

The complete `*Baseline*` run of the intermediate one-second-batch implementation executed all 186 cases in 41 minutes 27 seconds with no failed reports or critical validation errors. The continuous-drain change was then measured with the focused three-case scheduling backlog suite because it changes only non-empty scheduler-loop behavior. The final lock-order change was measured with the nine directly affected schedule-creation and completion-contention cases plus another three-case backlog run.

### Profiling optimization comparison

The profiling performance pass on 2026-08-04 used the same `MediumRun` BenchmarkDotNet cases before and after the implementation changes on an Apple M5 Max with .NET 10.0.8. The most representative results were:

| Case | Before | After | Change |
| --- | ---: | ---: | ---: |
| Admitted HTTP request | 2.894 μs, 5.75 KB | 2.600 μs, 5.41 KB | 1.11x faster |
| Sanitized URI, 128-character path | 385.4 ns, 904 B | 385.2 ns, 904 B | unchanged common path |
| Sanitized URI, 32,768-character path | 50.21 μs, 132.41 KB | 6.82 μs, 28.27 KB | 7.36x faster |
| Sanitized URI, 1,000,000-character path | 1.697 ms, 3.82 MB | 6.82 μs, 28.27 KB | 249x faster |
| Miss across 1,000 exhausted matching capture rules | 10.72 μs | 85.88 ns | 125x faster |
| Miss with 1,000 unrelated capture rules | 73.98 ns | 67.82 ns | 1.09x faster |
| Render a 1,000-level profile | 727.6 μs, 8.88 MB | 100.7 μs, 667.33 KB | 7.23x faster |
| Unregister one of eight active systems | 64.18 μs, 24.02 KB | 22.73 μs, 8.06 KB | 2.82x faster |
| Finalize 1,000 settled pending operations | 85.76 μs, 8.11 KB | 81.91 μs, 8.11 KB | no regression; the profile registration drain no longer spins |

The listener-only and post-cap measurements remained within run-to-run variance. Snapshot materialization for 10,000 flat nodes and 5,000 nested scopes also remained effectively unchanged; the rendering improvement comes from applying explicit output bounds rather than changing immutable snapshot contents.

A follow-up pass on the same machine measured the remaining automatic-capture hot paths with identical before/after cases:

| Case | Before | After | Change |
| --- | ---: | ---: | ---: |
| Complete one of 1,000 one-shot capture rules | 15.32 μs, 41.81 KB | 224.2 ns, 40 B | 68.3x faster; allocations reduced by more than 99.9% |
| Admitted HTTP request with 1,000,000-character URI | 46.89 μs, 33.23 KB | 11.93 μs, 33.3 KB | 3.93x faster; source inspection is bounded |
| Successful representative SQL context | 8.694 μs, 75.73 KB | 9.137 μs, 27.8 KB | latency within run variance; 63.3% less allocation |
| Failed representative SQL context | 10.057 μs, 84 KB | 8.975 μs, 30.07 KB | 1.12x faster; 64.2% less allocation |
| Unsupported value with 100,000-character whitespace statement | 33.085 μs, 3.51 KB | 13.995 μs, 3.51 KB | 2.36x faster |
| SQL event check outside a Workable profile | enabled, 1.6698 ns | rejected, 3.3223 ns | adds a 1.65 ns admission check and prevents provider payload emission |
| SQL event check inside an eligible profile | enabled, 1.7145 ns | enabled, 5.4372 ns | adds 3.72 ns only while SQL profiling is active |

The SQL-listener benchmark measures only the provider's `IsEnabled` decision. Its outside-profile improvement is the change from an enabled event to a rejected event: the slightly more expensive predicate prevents SqlClient from constructing and publishing the much larger diagnostic payload. Focused tests assert the enabled/rejected states in addition to the timing benchmark.

The persisted-profile writer refactor was measured on 2026-08-08 on the same Apple M5 Max and .NET 10.0.8 runtime. These cases complete the worker without waiting for profile snapshot materialization, summary construction, or the repository call:

| Persisted diagnostics case | Mean | Allocation |
| --- | ---: | ---: |
| Profiling off | 63.03 μs | 82.62 KB |
| Full profiling, profile queued to writer | 119.09 μs | 315.53 KB |

Full persisted profiling is 1.89x the persisted-off worker latency in this instrumentation-heavy case. The earlier synchronous full-capture case measured 175.18 μs and 411.49 KB, so moving finalization to the writer reduced observed worker completion latency by 32.0% while retaining the complete profile. Allocations reported by this benchmark include concurrent writer work and should be treated as process cost rather than exclusively worker-thread allocation.

The final execution-diagnostics hardening pass added explicit log-path and rule-cache baselines on 2026-08-08:

| Execution diagnostics case | Mean | Median | Allocation |
| --- | ---: | ---: | ---: |
| 100 structured logs, persistence off | 158.0 μs | 155.9 μs | 149.04 KB |
| Persist all 100 structured logs | 314.4 μs | 315.1 μs | 416.97 KB |
| Stop materializing after the 10-log artifact bound | 200.1 μs | 205.3 μs | 212.58 KB |
| Blocked writer with bounded queue/drop behavior | 156.8 μs | 161.2 μs | 228.73 KB |

The deliberately saturated writer case is multimodal as the bounded channel transitions from accepting to dropping evidence. Its median is the useful result: repository backpressure does not block work completion. Normal full capture still pays the expected synchronous cost of formatting and taking stable snapshots of accepted logs; after the artifact bound is reached, later log state is not materialized.

| Cached capture-rule resolution | Mean | Allocation |
| --- | ---: | ---: |
| No rules | 20.07 ns | 32 B |
| 1,000 unrelated rules | 20.18 ns | 32 B |
| 1,000 matching rules | 21.47 ns | 72 B |

The rule count is absent from the steady-state lookup cost because repository rules are periodically refreshed into an immutable index and each definition resolution is cached until the selected rule expires.

A post-hardening verification pass on 2026-08-09 re-ran the diagnostics-critical benchmarks after the final expiration, registration, and SQL index changes:

| Execution diagnostics case | Mean | Median | Allocation |
| --- | ---: | ---: | ---: |
| 100 structured logs, persistence off | 151.4 μs | 160.8 μs | 138.75 KB |
| Persist all 100 structured logs | 309.6 μs | 307.9 μs | 307.95 KB |
| Stop materializing after the 10-log artifact bound | 178.0 μs | 196.4 μs | 211.45 KB |
| Blocked writer with bounded queue/drop behavior | 133.0 μs | 115.4 μs | 220.33 KB |

The full-capture allocation fell by 26.1% from the preceding pass while latency remained effectively unchanged. The off, bounded, and saturated cases also remained at or below their recorded allocation. The off, bounded, and saturated timing distributions were multimodal, so their medians and the allocation trend are more useful than small mean differences.

| Cached capture-rule resolution | Mean | Allocation |
| --- | ---: | ---: |
| No rules | 20.05 ns | 32 B |
| 1,000 unrelated rules | 20.08 ns | 32 B |
| 1,000 matching rules | 21.48 ns | 72 B |

The default persisted-profile run crossed tiered-JIT phases during measured iterations. A diagnostic rerun with 30 warmups and 20 measured iterations produced 56.28 μs / 71.98 KB with profiling off and 128.00 μs / 318.64 KB with full profiling queued to the writer. A controlled comparison that temporarily removed the new queued-completion lifetime protection measured 124.44 μs, with overlapping confidence intervals; the protection was retained because it prevents expiration cleanup from racing a queued completion. Finalizing 1,000 settled pending profile operations measured 84.71 μs / 8.12 KB, within the preceding run's variance.

### Diagnostics startup and schema initialization comparison

The host-scoped SQL schema initialization pass on 2026-08-31 used the same `ShortRun` benchmark source before and after the change on an Apple M5 Max with .NET 10.0.8. The database already contained the current schema and runtime deployment was disabled, isolating validation plus normal per-system diagnostics initialization:

| Workable systems in host | Before | After | Change | Before allocation | After allocation |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 33.29 ms | 29.28 ms | within run variance | 298.44 KB | 285.07 KB |
| 8 | 225.88 ms | 133.39 ms | 41.0% faster | 2,213.59 KB | 983.31 KB |
| 32 | 870.75 ms | 430.24 ms | 50.6% faster | 8,730.37 KB | 3,392.41 KB |

The remaining growth is expected per-system lifecycle work, including loading that system's persisted capture rules. Schema validation itself is now shared by the host. Against one intentionally missing diagnostics database, the final batched benchmark measured 10.57 ms for one system, 10.18 ms for eight systems, and 12.20 ms for 32 systems. That nearly flat failure curve confirms later systems reuse the first failed deployment result instead of repeating the database connection attempt.

The session-creation A/B covered the dynamic diagnostics capability read added to new sessions. Matching-snapshot session creation remained approximately 483 ns at 64 definitions before and after. Focused mismatched-snapshot reruns measured 480–488 ns on both versions, so the earlier noisy 672 ns sample was not reproducible. No timing regression was identified.

### Diagnostics persistence health reporting sweep

The follow-up health-status pass on 2026-08-31 used `ShortRun` on the same Apple M5 Max and .NET 10.0.8 environment. The first focused run found that each status read created a 48-byte record. The final implementation reuses immutable state snapshots:

| Health read | Initial mean | Initial allocation | Final mean | Final allocation |
| --- | ---: | ---: | ---: | ---: |
| Not configured | 3.89 ns | 48 B | 0.83 ns | 0 B |
| Healthy | 4.74 ns | 48 B | 0.80 ns | 0 B |
| Unhealthy | 4.67 ns | 48 B | 0.83 ns | 0 B |
| Unhealthy through session diagnostics | 4.38 ns | 48 B | 0.38 ns | 0 B |

Creating a new session measured 49.31 ns / 456 B with healthy diagnostics and 49.91 ns / 456 B after diagnostics initialization failure. The cached unavailable-capability projection therefore adds no measurable allocation or latency penalty. After extended warmup stabilized tiered compilation, an authorized `GET /workable/diagnostics` request measured 19.21 μs / 24.2 KB end to end.

The installed-schema startup rerun measured 28.49 ms, 120.63 ms, and 454.51 ms for 1, 8, and 32 systems, respectively; the preceding post-change run measured 27.82 ms, 119.98 ms, and 461.51 ms. The unavailable-database rerun measured 10.50 ms, 10.20 ms, and 11.16 ms versus 10.57 ms, 10.18 ms, and 12.20 ms previously. Both startup paths remain within run variance, and the unavailable path remains nearly flat as system count grows.

After narrowing failed-result reuse so durable components and repeated same-system initialization can recover independently, the unavailable-database benchmark measured 10.14 ms, 10.59 ms, and 11.25 ms for 1, 8, and 32 systems. The curve remains nearly flat, confirming that the retry correction does not restore the multi-system connection burst.

### Iteration status stream comparison

The iteration status stream performance review on 2026-08-07 ran on an Apple M5 Max with .NET 10.0.8 and BenchmarkDotNet 0.15.6. The replay-buffer comparison isolates the original `List.RemoveRange(0, ...)` eviction algorithm from indexed eviction; the remaining cases exercise the production stream implementation.

| Replay-buffer append case | Original front removal | Indexed item eviction | Indexed item + payload-byte eviction |
| --- | ---: | ---: | ---: |
| 256-item capacity, no payload | 25.157 ns | 3.734 ns | 3.177 ns |
| 256-item capacity, 1,024-byte payload accounting | 24.949 ns | 3.694 ns | 3.156 ns |
| 4,096-item capacity, no payload | 320.461 ns | 3.703 ns | 3.333 ns |
| 4,096-item capacity, 1,024-byte payload accounting | 319.901 ns | 3.527 ns | 3.307 ns |

At the default 4,096-item replay capacity, indexed eviction is approximately 97x faster than front removal. Aggregate payload-byte accounting did not produce a measurable regression relative to item-only indexed eviction, and all buffer cases allocated zero bytes per append.

The hardening pass added system-wide item and byte budgets, type accounting, subscription quotas, and per-iteration synchronization. Representative before/after production-stream measurements were:

| Case | Before hardening | After hardening | After allocation |
| --- | ---: | ---: | ---: |
| Publish without payload or subscribers | 38.04 ns | 55.08 ns | 128 B |
| Publish a 128-character payload to one subscriber | 75.47 ns | 96.14 ns | 448 B |
| Publish a 128-character payload to 16 subscribers | 174.52 ns | 192.77 ns | 568 B |
| Publish a 128-character payload to 256 subscribers | 1.874 us | 1.927 us | 2,488 B |
| Publish a 4,096-character payload to one subscriber | 530.38 ns | 603.01 ns | 8,384 B |
| Replay 64 retained statuses | 978.7 ns | 838.8 ns | 1.22 KB |
| Replay the full 4,096-item default buffer | 48.901 us | 41.533 us | 1.22 KB |

The system-budget counters add 17 ns to an empty, listener-free publication and progressively less relative overhead as payload or fanout work grows. Replay improved by 14-15% because reads now synchronize only on their iteration buffer.

The payload ceiling changed from 65,536 to 32,768 UTF-8 JSON bytes after the 64 KiB case showed a roughly 131 KB allocation and Gen 2 collections. At the new 32 KiB boundary, one-subscriber publication measured 3.040 us and 65,720 B with no Gen 2 collections; 256-subscriber publication measured 5.064 us and 67,760 B. Payload fanout remains approximately linear.

Parallel publication before and after replacing the single system lock with per-iteration locks was:

| Parallel publishers | Shared stream before | Shared stream after | Independent streams after |
| --- | ---: | ---: | ---: |
| 1 | 65.44 ns/status | 71.57 ns/status | 72.93 ns/status |
| 4 | 155.19 ns/status | 206.66 ns/status | 91.62 ns/status |
| 16 | 213.69 ns/status | 254.91 ns/status | 163.24 ns/status |

Per-iteration buffer mutation no longer passes through one broad stream lock. Publications still coordinate briefly around aggregate retention ordering and counters, adding 19-33% to the former shared-stream measurements in these short runs. The four-publisher hardened case remains approximately 4.8 million statuses per second.

A final high-cardinality review replaced the aggregate-limit scan with an ordered, compacting retention index. The production BenchmarkDotNet case publishes continuously while the system item budget is full:

| Active iteration buffers | Mean per publish | Allocation |
| ---: | ---: | ---: |
| 4,096 | 142.8 ns | 128 B |
| 16,384 | 278.1 ns | 128 B |
| 65,536 | 661.6 ns | 128 B |

The 65,536-buffer short run was noisy, with a 542.1 ns median, but remained sub-microsecond. An isolated old/new algorithm probe showed why the index matters: publication at 4,096, 16,384, and 65,536 buffers fell from 0.194 ms, 0.355 ms, and 2.076 ms with the full scan to 0.005 ms, 0.002 ms, and 0.003 ms with indexed retention. Normal publication pays a small fixed bookkeeping cost: the empty no-subscriber case moved from 44.75 ns to 92.83 ns, 4 KiB payload cases increased 6-13%, 32 KiB cases increased 3-7%, and high-fanout cases were effectively unchanged. This trades tens of nanoseconds on ordinary publication for eliminating an eventual millisecond-scale scan as historical iteration count grows.

Re-run these cases with:

```powershell
dotnet run --project apps\tools\Workable.PerformanceHarness --configuration Release -- --benchmarks --filter *BaselineIterationStatus*
```

Experimental opt-in benchmarks:

- `ExperimentalSignalRConnectionBenchmarks` measures connection and watch/unwatch setup only. Use `--scenario signalr-fanout-matrix` for realtime delivery and fanout measurements.

## WorkOS Connect

From this directory run the signed request benchmarks after building Release. Store artifacts outside the checkout.

```powershell
dotnet run -c Release --no-build -- --benchmark --filter '*WorkOSBenchmarks*' --inProcess --warmupCount 8 --iterationCount 16 --invocationCount 2048 --unrollFactor 1 --artifacts "$env:TEMP/WorkOS-bench"
```

TestServer verifies an RS256 bearer on each request. An in-memory HTTP handler supplies synthetic directory and token responses. Setup checks the number of directory reads and that two exchanges to the same destination in one request result in one provider call. A 30-second cache is warm. Zero disables permission caching. Neither mode shares delegated tokens between requests.

Local Windows Release measurements on December 22, 2026, in-process, 25 seconds total. Times are mean ± standard deviation. Allocation is per request.

| Scenario | Cache seconds | Time (µs) | KB |
| --- | ---: | ---: | ---: |
| Authenticate | 0 | 72.74 ± 17.65 | 37.31 |
| Delegate once | 0 | 66.56 ± 1.18 | 42.98 |
| Delegate twice | 0 | 66.21 ± 0.41 | 43.46 |
| Authenticate | 30 | 49.04 ± 2.06 | 28.89 |
| Delegate once | 30 | 58.17 ± 2.58 | 34.57 |
| Delegate twice | 30 | 53.66 ± 1.06 | 35.04 |

An initial short warmup was sensitive to startup. Uncached authentication still showed substantial variance in the longer run. Use the allocation and verified call counts when evaluating reuse. Timing differences between one and two exchanges are inconclusive. These numbers exclude network, directory service latency, browser refresh and SQL. Choose the cache duration based on the acceptable delay in revocation.
