# Worker and workflow lifecycle test audit

The audit at `8d6ce4e4` reviewed 2,304 fact and theory declarations across the core and SQL Server test projects. The review compared test assertions with the [recovery contract](guides/configuration/worker-lifecycle.md), [configuration interactions](guides/configuration/interactions.md) and runtime code. It found two reproducible failures, an undocumented durable enqueue behavior and eleven interactions that needed additional tests. The initial core run and selected SQL tests all passed despite the failures.

This document maps the four original audit areas and the subsequent modeling work to their regression tests. Each row describes an observable outcome. Use the [repository validation rules](../AGENTS.md) for the separate branch coverage and check-in requirements.

## 1. Start, capacity and caller waits

| Regression | What the tests establish |
| --- | --- |
| [Manual SQL claim](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L697) and [saved start policy](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L662) | At capacity one, an unstarted manual worker used to occupy the only execution slot. A peer can now run while the manual worker is queued. Manual start is denied until the slot is free. Recovery respects saved settings and approval, and an independent key can progress. Already started retries and recurring waits still compete for capacity. |
| [Deferred start wait](../tests/Workable.Tests/Configuration/WorkStartConfigurationTests.cs#L336) | Canceling the caller’s token used to leave the caller blocked until capacity became available. The wait now cancels immediately and the worker eventually runs once. A pre-start operator pause or cancel returns the accepted handle with the corresponding completion. A [running pause](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkableSqlServerPersistenceTests.cs#L3932) still holds its slot through executor cleanup. |
| [Durable enqueue and independent handle waits](../tests/Workable.Tests/Queue/LifecycleInteractionTests.cs#L48) | Every automatic start policy returns on durable acceptance, even with claims held. Canceling one handle wait previously removed the shared notification needed by a second caller. The remaining caller now observes completion. |
| [Transaction commit](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkableSqlServerPersistenceTests.cs#L5526), [rollback](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkableSqlServerPersistenceTests.cs#L5816) and [remote execution](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L10) | Enqueue can return before a caller-owned transaction commits. Rollback creates no worker. A handle waits for local materialization, so a caller must bound the wait if another owner could claim the worker. |

**Contract decision.** Preserve [acceptance-only durable enqueue](guides/configuration/start.md#durable-acceptance). Waiting for execution before returning could prevent a caller from committing the transaction that makes the work visible. In-memory queueing continues to support start and completion waits.

## 2. Durable writes and competing actions

| Regression | What the tests establish |
| --- | --- |
| [Failed → restart → fail again](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L51) | A delayed failure write used to clear the restarted worker’s SQL slot. A new attempt waits for pending retention before reserving its slot. Either ordering leaves the running attempt ready and occupying one slot. The next failure restores its own timestamp and message. Canceling a pending start wait leaves the worker failed. |
| [Approval versus deadline](../tests/Workable.Tests/Queue/LifecycleDeadlineTests.cs#L404) | Advance the deadline while a review or withdrawal holds the lifecycle lock. A committed decision survives lost acknowledgment. An uncommitted approval allows expiry. Each path records a single decision with the original request ID and rejects stale actions. Even after approval, manual work requires explicit start. |
| [SQL transaction rollback](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L141) | A constraint rejects the history insert after the recovery update. An independent connection sees the original recovery JSON, no audit and no reservation. A fresh review commits once. |
| [Cancellation during cleanup](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L182) and [completion before cancellation](../tests/Workable.Tests/Queue/LifecycleInteractionTests.cs#L8) | Withhold the cancellation acknowledgment and gate executor cleanup. A live lease blocks another owner. After forced lease expiry the replacement finalizes the canceled row without replay and runs the waiting peer. If completion won first, a late cancel cannot change it even while deletion is pending. |

## 3. Timers, transitions and retries

| Regression | What the tests establish |
| --- | --- |
| [Deadline and operator control](../tests/Workable.Tests/Queue/LifecycleDeadlineTests.cs#L100) | The same 24 cases exercise live and restored recurrence or retry, before and after expiry, with push, pause or cancel. Leaving a delay clears the former deadline. A delayed worker cannot dispatch twice from a push and the original timer. |
| [Restored manual retry](../tests/Workable.Tests/Queue/LifecycleInteractionTests.cs#L159) and [push versus reconfiguration](../tests/Workable.Tests/Queue/LifecycleDeadlineTests.cs#L359) | A missing or elapsed deadline still respects capacity. Fresh manual work remains queued. A stale revision cannot both push and disable recurrence. |
| [Retry budget and circuit breaker](../tests/Workable.Tests/Queue/LifecycleDeadlineTests.cs#L223) | With one retry per occurrence and a threshold of two, four failing attempts trigger one circuit event. An intervening successful occurrence resets the streak. The same counts hold across restart during backoff. |
| [Automatic cancellation](../tests/Workable.Tests/Queue/LifecycleDeadlineTests.cs#L292) | A captured due batch cannot cancel a newer failure or override a changed policy. A winning expiration records one accepted cancellation and permits purge. Live and restored failures follow the same rules. |
| [Independent state table](../tests/Workable.Tests/Workers/WorkerStateMachineTests.cs) | Every state has explicit success, failure, cancellation and interruption outcomes, including suspension. The expectations for final and transitional states are independent of the production predicates. |

## 4. Workflows, duplicate subjects and scheduling

| Regression | What the tests establish |
| --- | --- |
| [Suspended child and purged sibling](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L284) | A second host recovers the same workflow, child identities, completed sibling receipt and pending request. Canceling first prevents downstream work. Resolving first allows one downstream dispatch. A further restart removes the final run once its children are gone. |
| [Approval expiry on fan-out](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L596) | A recovered expired request produces one expiry audit and zero executions of the reviewed work. The parent honors `Continue`, `Block` or `CancelWorkflow`. |
| [Two suspensions, retry and subject reservation](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L486) | A replacement owner restores the checkpoint and first response on retry. A second request clears the earlier response and rejects a stale decision. A peer can run unrelated work but cannot queue the same subject during suspension, retry or retained failure. Final deletion frees the subject and removes recovery data. |
| [Interrupted schedule dispatch](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L394) | After queue acceptance and before occurrence recording, a new scheduler can reclaim the lease. An active reservation rejects duplicate delivery. Without protection or after cleanup, replay can create another worker. The stale owner cannot overwrite the occurrence or next due time. |

## Follow-up 1. Cancellation during materialization

[Durable handle race tests](../tests/Workable.Tests/Queue/DurableHandleRaceTests.cs) hold the continuation of one caller after its pending wait has canceled. The reader then publishes the worker and a second caller observes execution. Before the fix, a fast executor could finish before the first caller resumed and turn cancellation into success. The coordinator now cleans up the subscription and propagates the original cancellation. The reverse ordering preserves an already completed wait. These cases also check the original token, execution count, independent callers, registration removal and a fresh subscription. A separate ordering forces publication between the first lookup and waiter registration. The second lookup must recover the worker even though the caller missed the notification.

## Follow-up 2. Single-worker model

The [model and generator](../tests/Workable.Tests/Modeling/WorkerModel.cs) describe a run-once worker independently of the production state machine. The [runner](../tests/Workable.Tests/Modeling/WorkerModelRunner.cs) starts a fresh in-memory system per sequence. Each enqueue uses manual or automatic start. Only a successful purge permits a new worker. Requests against the old ID can still return `NotFound` before the next enqueue.

The executor waits at a gate so the test can issue commands during pause or cancellation cleanup. It can then acknowledge cancellation or return a late success or failure. After each operation the test checks the queried worker, identity, revision, state sequence, finality and execution count. It also checks action outcomes, stale revisions, execution tokens and pending or settled handle waits where applicable.

[WorkerModelTests](../tests/Workable.Tests/Modeling/WorkerModelTests.cs) includes fixed regressions and runs 100 seeds of 50 operations by default. A separate test checks that those sequences visit all 71 applicable state and command pairs, including rejected requests. For a failure, the report gives the seed, step, expected model, failing check, original prefix, reduced sequence and assertion details. Reduction removes commands while preserving valid setup and the same failing check, command, expected state and exception type. Copy the reduced sequence into a fixed test and verify it reproduces the original failure.

Run from the repository root in PowerShell. For example, to replay seed 42 from a 100-step exploration, use the following settings in a fresh shell.

```powershell
$env:WORKABLE_MODEL_FIRST_SEED = "42"
$env:WORKABLE_MODEL_SEEDS = "1"
$env:WORKABLE_MODEL_STEPS = "100"
dotnet test tests\Workable.Tests\Workable.Tests.csproj --no-restore --filter "FullyQualifiedName~WorkerModelTests" --logger "console;verbosity=minimal" --blame-hang-timeout 2m
```

For the extended run, set the first seed to 0, the seed count to 10000 and the step count to 100. Close that shell to restore the default workload.

## Follow-up 3. Timers and reconfiguration

The [timed model](../tests/Workable.Tests/Modeling/TimedWorkerModel.cs) adds a second generated workload to the same runner. Both workloads use the seed settings above. The default adds 5,000 timed operations. The extended run adds one million. For a timeout the runner keeps the original prefix to avoid repeated blocked executions.

The model uses a two-second initial backoff, a five-second cap, zero jitter, a budget of three or zero retries, recurrence intervals of ten or six seconds, and a circuit threshold of two consecutive failed occurrences. It distinguishes a transient attempt from an exhausted occurrence. The runner checks virtual deadlines, retry and iteration numbers, settings, completion, execution counts and circuit events. The default corpus must exercise all eleven selected actions at both retry and recurrence waits, including stale changes, push, control and clock advances.

The timed oracle already chose `Failed` when disabling recurrence after an unsuccessful occurrence. Its runner only exercised live workers. Counting a `Waiting` × disable pair hid the difference between a live worker with error messages and a recovered worker with only the consecutive failure count. The earlier handoff tests disabled recurrence after success.

The [recurrence histories](../tests/Workable.Tests/Queue/RecurrenceOutcomeTests.cs) now replay the same oracle against a durable test store. They enumerate reachable waits through three occurrences with a restart option at every wait. Each history ends by disabling recurrence. The 56 cases check outcome, persisted progress, deadline, event type, execution count and retention or deletion. A separate corpus assertion requires failures, successes and resets on both sides of a handoff. The two-failure circuit excludes histories that never reach another wait.

The [SQL tests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/RecurrenceRecoveryTests.cs) also stop after disabling, reclaim a retained failure and restart it explicitly. Two fixtures simulate owner loss by saving a disabled wait or a settled failure before retention and expiring the lease. They check that the replacement releases capacity, retains the same worker and does not execute it. These fixtures exercise real SQL claims and cleanup with controlled starting rows.

| Regression | Evidence |
| --- | --- |
| Disabling recurrence woke a pending retry | [Timed sequences](../tests/Workable.Tests/Modeling/WorkerModelTests.cs) leave the current deadline and budget intact, then use explicit push or expiry to resume. |
| A running live retry lost its attempt number | [Event payloads](../tests/Workable.Tests/Events/WorkEventPayloadTests.cs#L472) and queried live and restored workers agree on the retry ordinal and iteration attempt count. |
| Pause left stale retry metadata | [Live and restored controls](../tests/Workable.Tests/Queue/LifecycleDeadlineTests.cs#L100) check the caller and saved state. [Manual restart](../tests/Workable.Tests/Queue/LifecycleDeadlineTests.cs#L27) covers an older pause record carrying the abandoned retry number. |
| Late results emitted events for transitions that lost to operator control | A late success, failure or transient failure after pause or cancellation cannot announce a new wait, a circuit opening or a retry. |
| A paused execution could wake a restarted worker early | Seed 1581 exposed the timing window. [The deterministic regression](../tests/Workable.Tests/Execution/WorkerExecutionInvokerTests.cs#L11) holds the first loop until the next execution has its own delay. Both retry and recurrence must stay at two calls until the clock advances. |

## Follow-up 4. Competing workers and durable ownership

The [local pair model](../tests/Workable.Tests/Modeling/PairModel.cs) gives two subjects a single strict slot. The [runner](../tests/Workable.Tests/Modeling/PairModelTests.cs) compares both workers after each command, including a peer whose state changed indirectly. It checks the active executor, overlap, dispatch count, control revision, state sequence, completion waits and duplicate rejections. A failed worker may release capacity while retaining its subject. A canceled worker releases its local subject after cleanup. A completed local worker keeps the subject until purge.

Use the same seed variables as above with `--filter "FullyQualifiedName~PairModelTests"`. Seeds rotate through the four blocking modes. The default runs 100 sequences of 50 commands. To replay a failure use its seed, the original step count and a seed count of one. The failure includes the original command prefix and a reduced example for reproducible assertion failures.

The [SQL Server model](../tests/extensions/sqlserver/Workable.SqlServer.Tests/DurablePairModelTests.cs#L61) runs four isolated databases with two manual workers in each. Each seed starts with 12 operations covering both sides of commit, failure retention, restart, takeover and subject reuse, followed by 20 generated operations. It compares the expected generation and write ID with a lease-checked read, then inspects disposition, capacity and cleanup through an independent connection. The command trace is in the test output. Run the SQL Server project with `--filter "FullyQualifiedName~GeneratedSqlPairs"`. These sequences exercise provider operations directly. Separate two-host tests check runtime execution and reconciliation.

| Ordering | Regression coverage |
| --- | --- |
| A deferred worker changes to manual and back | [Start policy tests](../tests/Workable.Tests/Modeling/PairModelTests.cs#L43) release capacity on either side of the final policy change. The worker used to keep a deferred flag after leaving the queue. It now makes a fresh reservation and starts exactly once. |
| Two owners request the last slot | [Concurrent reservations](../tests/extensions/sqlserver/Workable.SqlServer.Tests/DurablePairModelTests.cs#L21) admit either owner, require exactly one winner and allow the other to progress after pause. |
| The owner disappears during Start | [Two running hosts](../tests/extensions/sqlserver/Workable.SqlServer.Tests/DurablePairModelTests.cs#L223) gate the original owner before save or after commit. The original executor never runs. The replacement resumes only a committed start. An uncommitted start requires a new action. Both orderings verify peer exclusion, duplicate protection, execution order and final deletion. |
| A lease expires before anyone reclaims its row | [Late owner tests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/DurablePairModelTests.cs#L332) let the peer take the slot first. SQL Server previously accepted the expired lease ID. A late renewal, failure retention or deletion now reports ownership loss. The original recovery record remains available for replay. |
| Cleanup waits in the queue during a handoff | [Pending cleanup tests](../tests/Workable.Tests/Queue/DurableQueueTests.cs#L1333) cover retention and deletion with and without a replacement lease. Queued work used to adopt the lease available at flush time. It now carries its original lease and stale requests are skipped. [Legacy retention](../tests/Workable.Tests/Queue/DurableQueueTests.cs#L1383) still permits deletion of a retained row when the provider released the lease on purpose. |

## Follow-up 5. Workflow dependencies and recovery

The [SQL Server workflow model](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowModelTests.cs#L102) starts three children. One requires approval, one needs an operator response and one fails on its first attempt. A join gates a second fan-out that publishes one result per successful child. The model predicts the child states, decision history and run status after each action.

Run the SQL Server project with `--filter "FullyQualifiedName~GeneratedWorkflowOrders"`. The theory enumerates all six orders of rejection, resolution and restart under `Continue`, plus four cases covering a permanent blocker, approval, automatic workflow cancellation and explicit parent cancellation. Each sequence runs live and with a replacement owner after the first action. The test name records the order, policy and recovery choice.

| Boundary | Observable outcome |
| --- | --- |
| A child settles while another still needs attention | The original worker IDs remain visible, the parent stays blocked and no output is published. Reusing an old version cannot repeat a decision or executor call. |
| A worker is purged before the join settles | The test waits for the SQL receipt separately from the live worker state. A new owner can publish the purged child's successful output exactly once in this sequence. A rejected child contributes no output. |
| Cancellation competes with a pending response or approval | A late response cannot restart a canceled worker. A withdrawn approval has one audit record with the original request ID. A blocked run started again cannot replace a rejected child. |
| The final children are purged | Queue reservations have been released. The live and stored parent remain until the last child is gone. |
| A branch finishes its own join before its sibling recovers | The flattened step list used to let a local join clear the entire run's pending work. [Both executors](../tests/Workable.Tests/Workflows/WorkflowRuntimeShould.cs#L1862) keep the failed sibling visible to the outer join in either declaration order. Restarting the child releases the join. Canceling the blocked run cancels the failed sibling. [SQL handoff](../tests/extensions/sqlserver/Workable.SqlServer.Tests/LifecycleTransitionTests.cs#L284) checks resolution and cancellation after the locally joined child is purged. |

## Follow-up 6. Generated workflow topologies

The [graph generator and model](../tests/Workable.Tests/Modeling/WorkflowTopology.cs) build workflows with one to three levels of parallel groups, two or three branches per group, optional joins inside branches, and either a top-level join or an implicit final wait. One worker fails on its first attempt. A recursive walk predicts which dispatches can happen, which branches stop at a join and which children belong to each group. It uses the generated tree independently of the runtime's flattened step list.

The [core runner](../tests/Workable.Tests/Modeling/WorkflowTopologyTests.cs) runs the same 24 seeds against the in-memory executor and the durable executor with a test store. It compares call counts, child identities, blocked and completed joins, branch membership and paged child queries. It then purges a completed sibling and restarts the failed child. To replay a graph, set `WORKABLE_MODEL_FIRST_SEED` to the reported seed and `WORKABLE_MODEL_SEEDS` to `1`. Filter on `GeneratedTopologiesRespectJoinScope`. Failures print the graph and execution mode.

| Reproduction | Observation |
| --- | --- |
| Seed 0, a failed worker outside a parallel group | A completed local join used to list the unrelated worker. A retry could also stall at the implicit final wait after a sibling was purged. The join page is empty and the final wait accepts the receipt. |
| Seed 1, an outer join with several completed siblings | The paged query kept resolved siblings in its count after the first failure. Only the unresolved child remains on the page. [Scope and pagination](../tests/Workable.Tests/Workflows/WorkflowRunStateShould.cs#L171) also check pending joins before and after restoring a run. |
| Seed 3, a local join followed by more work | The nested join lost the live worker lookup. Its branch appeared failed and its summary was empty. The join now identifies the failed worker, the branch shows its dispatched children and the remaining work runs after retry. |
| [Completion before registration](../tests/Workable.Tests/Workflows/WorkflowRuntimeInternalsShould.cs#L1255) | The queue reports completion before returning the handle. Registration reconciles the child immediately, so the receipt is visible at workflow completion without waiting for retention. |
| [Registration during completion](../tests/Workable.Tests/Workflows/WorkflowRuntimeInternalsShould.cs#L1283) | The executor registers the child while the observer is validating its run identifier. The observer rechecks membership and records the receipt itself. |

[SQL Server replays](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowTopologyTests.cs) use seeds 0, 1, 3 and 4 with a replacement owner. Two additional runs reject the parent's transition to `Running` with a SQL constraint after the child succeeds. The database retains the blocked parent with the successful receipt. A further restart runs only the remaining steps. The tests check the original worker IDs, duplicate start rejection, reservation release and eventual removal of the stored run. Filter on `GeneratedTopologyRestoresOnlyUnfinishedWork`.

## Follow-up 7. Multiple blockers and competing workflow actions

The [model](../tests/Workable.Tests/Modeling/WorkflowBlockers.cs) gives the left join two failed children, A and B. The right branch needs C, either at a join or as the source of a fan-out. Each branch dispatches its own output. An outer join guards the final dispatch. The [core tests](../tests/Workable.Tests/Modeling/WorkflowBlockerTests.cs) retry all three children in all six orders with both branch shapes on both executors. After each action they compare worker IDs, execution counts, the operator view, outstanding join members and durable receipts. They also reject repeated actions on stale worker versions.

| Ordering | Observation |
| --- | --- |
| A and B recover while C is blocked, or C recovers first | Auto-resume used to wait for every child in the run. It now checks each branch's waiting join or fan-out source. The ready branch dispatches once. The outer join still waits for both. |
| [SQL Server handoff](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowBlockerTests.cs) while one branch waits | A replacement owner uses the saved receipts even after successful workers disappear. Two cases reject the resume write before commit. Two more cancel the parent after takeover, reject the stale response or approval and check the withdrawal history. |
| [Sibling invisible during recovery](../tests/Workable.Tests/Workflows/WorkflowRuntimeInternalsShould.cs#L1017) | An unknown sibling keeps the parent blocked. Once the owner can see the cancellation, only `Continue` lets the successful sibling's completion release the wait. |
| Parent cancellation during the last retry or final dispatch | The worker holds cleanup open and returns success after cancellation. The child ends canceled, the parent stays canceled and pending downstream steps never start. |
| [Pause or cancel competes with final success](../tests/Workable.Tests/Workflows/WorkflowRuntimeInternalsShould.cs#L1986) | Previously a successful wait could overwrite an accepted action. Holding each write in turn verifies both outcomes. If the action wins, live and saved status agree and restarting a paused run does not repeat the child. If completion wins, the action is rejected. |

## Follow-up 8. Generated workflow faults and action sequences

The [sequence model](../tests/Workable.Tests/Modeling/WorkflowFaultSequence.cs) builds one to three levels of parallel groups. Each leaf loads a batch, dispatches one or two children and feeds their outputs to another fan-out. Some leaves have an explicit join before the second fan-out. Each enclosing group has its own join and a downstream worker. The model walks that tree after each action to predict which outputs can be published. A skipped input contributes no output.

The [core runner](../tests/Workable.Tests/Modeling/WorkflowFaultSequenceTests.cs) runs 18 seeds on each executor by default. Each seed shuffles the recovery order and selects one of six paths. The tests also purge the first source before a parent restart, reject stale worker actions and purge a successful input when available. To replay one sequence, set `WORKABLE_MODEL_FIRST_SEED` to its seed and `WORKABLE_MODEL_SEEDS` to `1`, then filter on `GeneratedWorkflowFaultsPreserveBranchProgress`. A failure prints the seed, batch policies, repair order and executed actions.

| Seed modulo 6 | Action and expected result |
| --- | --- |
| 0 | Cancel a child under `Continue`. Its sibling still blocks until it succeeds. The skipped input stays visible on the dispatch and produces no output. |
| 1 | Cancel under `Block`, repair the other children and restart the parent. The same canceled child still blocks. Cancel the parent. |
| 2 | Cancel under `CancelWorkflow`. Outstanding children are canceled and already published outputs remain intact. |
| 3 | Repair every child. Pause the parent with a worker held before the final join, then resume it. The same worker runs again and the final dispatch occurs once. |
| 4 | Cancel the parent partway through the repair order while other children still need attention. |
| 5 | Repair every child and cancel the paused parent. The final dispatch never starts. |

[SQL Server replays](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowFaultSequenceTests.cs) cover seeds 0 through 6. An approval and a suspension replace two failures. A replacement host takes over between decisions. The model checks the original worker IDs, suspension identity, execution counts, live and stored outcomes, approval history and eventual queue and run cleanup. Filter on `GeneratedWorkflowFaultsSurviveHandoff`.

Seed 0 exposed a mismatch between execution and the operator view. After one cancellation under `Continue`, three children still appeared outstanding even though only two remained. The run list, detail and join pages now omit the skipped child from pending work while the dispatch still reports its cancellation. Seed 6 holds the local join open across handoff to verify that the same rule applies with only a saved receipt.

## Follow-up 9. Generated competing action schedules

The [workflow schedules](../tests/Workable.Tests/Modeling/WorkflowScheduleTests.cs) hold both retries in their executors, then hold the first receipt write until both child successes are visible in memory. They vary five independent choices across 32 cases. The graph is flat or nested, either sibling finishes first, an explicit start or automatic resume gets the first write, pause competes before or after expansion, and purge begins at the join or after expansion. Each case checks the winning caller, saved state, retained output order, child identities, execution counts and the single final dispatch. Purge reconciles the receipt before removing the worker, so a purge submitted during the join write must wait for that write.

| Competing actions | Evidence |
| --- | --- |
| Two receipts and shutdown | Two additional core cases hold the writes separately. The first completed write cannot release shutdown while the second is pending. The stored run stays blocked with both receipts and the final queue deletions are flushed. |
| [Approval or rejection and expiry](../tests/Workable.Tests/Queue/ApprovalScheduleTests.cs) | Eight schedules vary the winner and hold the audit write before commit or before acknowledgment. Advancing the clock while the reviewer holds the lifecycle lock cannot reverse the decision. Each request has one decision and one revision change. |
| [Parent cancellation and review](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowScheduleTests.cs) | Four SQL Server cases hold an approval, rejection or withdrawal after commit and lose its acknowledgment. The competing caller waits. The winning audit survives readback, the parent and child settle canceled and the manually started work never executes. |
| [Shutdown and the last successful retry](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowScheduleTests.cs) | Four SQL Server cases hold a receipt on either side of commit with an explicit join or direct fan-out. Previously, stop could return with the queue row still present. Waiting for the receipt also exposed an automatic resume on the stopping host. The replacement now receives a blocked run, the original child receipt and an empty queue. It expands the saved output once. |

Use the filters `GeneratedWorkflowSchedules`, `ShutdownDrainsBothCompetingReceipts`, `GeneratedApprovalSchedules`, `GeneratedReviewSchedules` and `GeneratedHandoffSchedules`. xUnit reports each schedule's parameters. The [gates](../tests/Workable.Tests/Modeling/ScheduleGate.cs) release specific operations. Timeouts bound stalled tests. The shutdown probe inspects the pending wait to synchronize the test, while assertions check caller completion, system state and stored results.

## Follow-up 10. Abrupt process failure and ownership fencing

[WorkflowCrashTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowCrashTests.cs) launches the test assembly as a separate Workable host. The parent kills it at a signaled boundary, expires the abandoned queue leases in SQL Server and starts a replacement. An independent SQL table records executor calls and worker IDs across processes. The host never calls `Stop` during the crash.

| Boundary | Observations |
| --- | --- |
| Approval or withdrawal committed before acknowledgment | Recovery keeps the request ID and one decision. Approval runs the original child. Withdrawal leaves the parent blocked until canceled, with no executor calls. |
| Source executor returned, receipt pending or committed | Before commit the replacement executes the same worker again. After commit it cleans up the residual queue row and uses the saved output. Previously both paths ran the source twice. |
| Downstream transaction before commit or before acknowledgment | Rollback leaves no downstream ID. After commit recovery preserves the saved ID. Both paths send once. |
| Two hosts recover the same dispatch | Hold one before its transaction and drain the other's queue. Previously the slower host could replace the committed ID. The run revision now fences that write and rolls back the extra enqueue. |
| Replacement executing while the old receipt is pending | A revision check alone allowed the old owner to publish output. The SQL write now also verifies the child lease. The run stays unchanged until the current executor finishes. |
| Transactional completion | A successful `CompleteDurably` verifies the lease and deletes the queue row with the business write. Receipt persistence accepts this result without requiring a second lease check on a deleted row. |
| Upgrade a populated version 4 workflow table | The migration retains the run and receipt. A stale write or delete cannot undo a pending cancellation, and a stale write cannot recreate a deleted run. |

The [core runtime tests](../tests/Workable.Tests/Workflows/WorkflowRuntimeInternalsShould.cs) also check that a stale writer's waiter faults, only a committed receipt with matching identities permits cleanup, and receiving a mismatched definition twice saves the `Failed` status once at the restored revision. The [coordinator tests](../tests/Workable.Tests/Workflows/WorkflowPersistenceCoordinatorShould.cs) verify that a rolled-back transaction leaves the next checkpoint at its previous revision.

Use the filters `RecoverAfterWorkflowHostCrash`, `CompetingRecoveryCannotReplaceCommittedDispatch`, `ExpiredWorkflowOwnerCannotPublishReceiptWhileReplacementExecutes`, `WorkflowRevisionUpgrade` and `TransactionallyCompletedWorkflowChild`.

## Follow-up 11. Generated multi-owner workflow execution and recovery

[WorkflowMultiOwnerTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowMultiOwnerTests.cs) uses independent Workable service providers against one isolated SQL Server database. Each owner claims one child. The tests control eligibility for the next claim so the database grants distinct leases. Each worker completes on its own host. Gates hold the actual receipt writes on either side of commit.

`GeneratedSiblingOwnersPreserveProgress` crosses both commit orders with six schedules on a blocked fan-out. At the first commit, only one item receipt can be visible and the downstream step must have no worker IDs. At the end, both outputs must reach the correct downstream workers in input order. Each approval must have one audit record, the saved IDs must match the executor calls and the queue must drain.

| Schedule | Expected behavior |
| --- | --- |
| Live | Previously the second owner lost its local run and the parent stayed blocked. It now incorporates the committed sibling and writes its own result under its original lease. |
| Lost acknowledgment | Readback confirms the first result without an extra revision or another execution. |
| Late acknowledgment | Hold the response until the peer completes the workflow. Previously the first queue row remained. Its owner can now clean up that row and retire its local run without changing the completed snapshot. |
| Recover join | Stop both owners after the last receipt commits. A third host resumes the blocked run using both saved outputs. |
| Cancel during expansion | Hold the second owner before the downstream transaction. The stale owner's cancellation fails with a revision conflict and leaves the running snapshot unchanged. |
| Replace lease | Expire the second lease before its write. The stale result cannot advance the run. A third host replays that same worker ID, preserves the first receipt and finishes the fan-out. |

`RunningJoinFollowsSiblingCleanupOnAnotherOwner` also runs in both orders with a join already executing. The first owner removes its queue row and checkpoints one outstanding worker. Previously the second owner could treat the missing row as a missing child or checkpoint a local success before its receipt write finished. The executor now checks the saved receipt and waits for local finalization. Both cases require exactly one final dispatch.

The [coordinator tests](../tests/Workable.Tests/Workflows/WorkflowPersistenceCoordinatorShould.cs) exercise two consecutive conflicts, rejected merges and ambiguous commits. The [runtime tests](../tests/Workable.Tests/Workflows/WorkflowRuntimeInternalsShould.cs#L1462) check that a running join may lose a completed member while an unfinished member must stay in its wait list. The [executor tests](../tests/Workable.Tests/Workflows/WorkflowExecutorsShould.cs) distinguish remote success from missing state and mismatched receipts. Use the two SQL test names as filters to replay all 14 schedules.

## Follow-up 12. Distributed execution across independent branches

[WorkflowDistributedBranchTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowDistributedBranchTests.cs) generates 18 SQL Server schedules. Both branches begin with a separate approval, a local join and an output-driven fan-out. Each schedule runs with each branch first. The seed host stops with both approvals pending. Two independent runtimes restore the parent and claim one source each. A third host can claim children without having loaded the parent.

| Schedule | Boundary checked |
| --- | --- |
| Local | The first owner expands its branch while the other approval is pending. The second owner can publish its result against the advanced parent. |
| Remote | The third host starts before the parent exists and claims downstream work. It publishes only leased results for workers in the saved dispatch. |
| OpenClaims | All three hosts compete for downstream work. The test allows any winner and checks every invocation against the saved ID and input. |
| Recover | Both owners stop after the first fan-out. The next owner restores the pending approval and keeps the first branch's child IDs. |
| DuringDispatch | Hold the first branch before its transaction and commit the other receipt. The conditional snapshot write can incorporate the new receipt without enqueuing a second batch. |
| Retry | The second source fails after approval. The first branch progresses independently. Restart uses the failed worker ID and preserves one approval decision. |
| StaleCancel | The second owner attempts cancellation after the first dispatch. The revision conflict must leave the approval open with no withdrawal in its history. |
| SplitLeaves | Three different hosts each reach the receipt boundary for one child of the same fan-out. Release all three writes and verify every output survives. |
| LeaseHandoff | Hold the second source's receipt, expire its lease and allow a third host to replay the same worker ID. The stale owner must retire without replacing the accepted result. |

The common checks cover the intermediate SQL snapshot, absence of an early final dispatch, per-input execution counts, ordered child IDs, approval history, distinct receipts, completed steps and an empty queue. Before the fixes, a child owner could discard a result when it lacked a local parent, a sibling commit could prevent a dispatch from advancing, and a stale cancellation could withdraw an approval before the parent write failed.

[WorkflowCrashTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowCrashTests.cs) also kills a separate process after the source receipt commits. A peer that started before the run previously executed the source a second time. It must now remove the leftover queue row without changing the parent revision. A replacement then uses the saved result for a single downstream execution.

Use `GeneratedDistributedBranchesPreserveProgress` and `AlreadyRunningPeerCleansUpReceiptedChildAfterHostCrash` as SQL filters. The core filters `ClassifyReclaimedChildren`, `RemoteChildCanPublish`, `PreserveStagedDispatch` and `VerifyRemoteReceipt` cover identity, lease, conflict and acknowledgment checks.

## Follow-up 13. Distributed workflows and transactional child completion

[WorkflowTransactionalChildTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowTransactionalChildTests.cs) exercises 18 SQL Server cases. Before the fix, three of the four initial cases failed. The local and remote executors could commit a charge and delete the queue row before publishing the receipt. Killing the process after commit left no queue entry to replay and no result for the parent. A process killed before commit rolled back both writes.

SQL Server now stages the receipt using the executor's transaction after the queue deletion verifies the lease. The scoped parent read takes an update lock. Only the caller commits. A child with a result supplies it before commit, including the output array and messages needed for fan-out. The no-result form can stage an empty success for a child whose output is not consumed by `DispatchEach`.

| SQL filter | Cases | Observable boundary |
| --- | --- | --- |
| `TransactionalWorkflowChildCommitsBeforeReturningToExecutor` | 4 | Cross local and prestarted remote hosts with empty success and output. Hold the executor on both sides of commit. The remote parent can finish from the saved result before the worker returns. Its late return must leave the final revision alone. |
| `TransactionalWorkflowCrashPreservesOnlyCommittedBusinessWork` | 4 | Kill a [separate process](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowCrashTests.cs) immediately before or after commit. Recovery either replays the original worker ID or uses the committed receipt without a second charge. Check each downstream input and worker ID. |
| `GeneratedTransactionalSiblingsKeepBothCommits` | 6 | Two owners hold open business transactions at the same join. Release left first, right first or both together. Repeat with prestarted peers and with restored owners. Both receipts survive and the final step runs once. |
| `TransactionalWorkflowLeaseReplacementRollsBackStaleBusinessWrite` | 2 | Expire a lease after a business insert. Let another host commit before the original owner attempts completion. The ledger allows duplicate IDs so a uniqueness constraint cannot hide a stale commit. |
| `TransactionalWorkflowReceiptRejectionRollsBackAndAllowsRetry` | 2 | Reject the workflow update with a SQL constraint. The business table remains empty, the parent revision stays fixed and the original queue row is retained as failed. Remove the constraint and restart the same ID. |

The core filters `StageTransactionalReceiptOnlyForTheCurrentDispatch`, `LateTransactionalReturnCannotClaimAnotherOwnersGraph` and `TransactionalChildStagesOnlyItsOwnSuccessfulResult` cover the borrowed transaction, provisional state, rollback, committed readback, invalid identity, changed definitions, cancellation, duplicates and rejection of missing transactional results. See [transactional workflow results](guides/configuration/queue-durability.md#transactional-workflow-results) for the API and its limits.

## Follow-up 14. Ambiguous transaction outcomes and competing lifecycle actions

[WorkflowTransactionOutcomeTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowTransactionOutcomeTests.cs) also covers a restarted child committing while the parent finishes recording a blocked join. The second blocked write must merge the committed receipt and let the original host resume. In the original investigation, sixteen of the first twenty generated cases failed. A local source could still complete without staging the output needed by its consumers. A late executor failure or retry could contradict a committed receipt, and a rolled-back transaction could leave the worker without lease tracking.

Every transactional `DispatchEach` source must now supply a successful result that resolves to an array for each consumer before queue deletion. An empty array is valid. Durable workflows using transactional completion require [transactional receipt support](concepts/abstractions-extension-points.md#transactional-workflow-receipts). After the executor exits, a matching committed receipt supplies the authoritative result. An absent receipt permits retry only after the worker renews the original lease. An inconclusive read or lease check interrupts the local attempt.

| SQL filter | Cases | Observable boundary |
| --- | --- | --- |
| `GeneratedWorkflowTransactionOutcomes` | 20 | Cross local and prestarted remote execution with missing or empty results, identical timeouts after commit or rollback, late failure, cancellation, retry after either outcome, changed output and success after rollback. Check the row inside the transaction for rejected results. Verify the original worker ID on retry, ledger count without a uniqueness constraint, saved messages and output, downstream inputs and eventual queue cleanup. |
| `TransactionalChildAndWorkerActionHaveOneWinner` | 6 | Pause or cancel the worker before staging, while staged or after commit before the executor returns. An earlier control wins even when the executor ignores cancellation. Later controls report a conflict. Check restart after pause and the final business and workflow state. |
| `WorkflowControlDuringRemoteTransactionKeepsCommittedCharge` | 2 | Pause or cancel the parent while a remote transaction holds the run lock. Both controls initially failed with revision conflicts. Incorporate only added receipts when the graph and controls remain unchanged. Resume must avoid another charge. Cancellation keeps the charge, suppresses downstream work and allows normal cleanup. |
| `ControlPausedParentDuringRemoteCompletion` | 3 | Pause settles before a remote commit. Resume and cancellation previously failed on the newer revision. Resume must use the saved output once. Cancellation must preserve the receipt through the final write and allow cleanup, whether the child commits before the ownership check or between that check and the final write. |
| `UnavailableWorkflowReadbackFencesTheUncertainWorker` | 2 | Fail receipt readback after commit or rollback. Suppress the requested retry. A replacement recovers the committed result or reclaims the original worker after lease expiry. |

The core filters `RejectUnsupportedReceiptStoreBeforeCreatingTheRun`, `WorkflowChildRejectsAQueueOnlyTransactionBeforeDeletion`, `TransactionalChildStagesOnlyItsOwnSuccessfulResult`, `DoNotTreatIncompatibleReadbackAsCommitOrRollback`, `ResolveBusinessTransactionBeforeClassifyingExecution` and `ResolveWorkflowOutcomeBeforeAllowingAnotherAttempt` cover provider validation, selector checks, receipt identity, executor outcomes and lease renewal.

## Follow-up 15. SQL connection loss and competing recovery

When competing replacement hosts split ownership of the run and its children, normal retention can remove a completed run immediately. The transport test holds deletion while it verifies the stored revision, downstream results and the stale owner's outcome, then releases retention.

[WorkflowTransportTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowTransportTests.cs) starts a durable workflow through `IWorkflowCommandDispatcher` and runs its child on a peer. The [test relay](../tests/extensions/sqlserver/Workable.SqlServer.Tests/SqlTestTransport.cs) passes bytes between SqlClient and the isolated test database. Once completion has staged the charge, queue deletion and child receipt on a dedicated connection, the relay drops either the next request or the next reply and closes the connection. Both cuts must cause a real `SqlException` from `CommitAsync`. An independent connection checks the ledger, receipt and queue before allowing the executor to unwind.

Use the SQL filter `WorkflowCommitConnectionLoss`. Nine cases cover these orderings.

| Order | Cases | Expected observations |
| --- | --- | --- |
| `Resolve` | 2 | The dropped request leaves the original queue row and no charge. Restart the failed worker under its original ID. The dropped reply leaves a committed charge and receipt. The caller sees the saved output and messages without another charge. |
| `ReadOffline` | 2 | Reject the original host's readback connection. The worker is interrupted. Restore from the committed receipt or reclaim the expired row. |
| `ReplacementsFirst` | 2 | Hold the original executor after the failed commit call. Two other hosts recover before it can read back the result. Its late return cannot change the settled run revision or claim the other executor's result. |
| `ReplacementClaimed` | 1 | After rollback and lease expiry, hold the replacement inside the business transaction. The old owner sees no receipt yet. Its renewal must fail and interrupt the attempt. |
| `Expired` | 1 | Expire the original lease before readback with no replacement yet. The old lease cannot authorize a retry. A new claim on the same host recovers the worker. |
| `OriginalReclaims` | 1 | Deny readback after rollback, then restore connectivity and expire the lease. The same host must execute again with the original worker ID and reject a purge using its earlier version. |

In the five replacement cases, the first replacement loses its connection during workflow loading. Startup must fail cleanly, leave the system stopped and preserve the run revision. Retry that host alongside another host. Both must load the same revision and reach the queue claim before either proceeds. The ledger accepts duplicate IDs. Verify exactly one charge, one send for each saved input, the receipt identities, the final graph and an empty queue.

`OriginalReclaims` exposed a stalled worker. The host claimed a fresh SQL lease, then skipped the worker because its interrupted record was still in memory. Ready and retained-failure recovery now replace a settled lease-loss record only after loading durable state. [WorkerPersistenceCoordinatorShould](../tests/Workable.Tests/Workers/WorkerPersistenceCoordinatorShould.cs) covers both dispositions and protects active, shutting-down, unwinding and unsignaled workers with `ReclaimOnlySettledLeaseLossOnTheSameHost`. Two `DiscardLateRecoveryWhenAnotherClaimAlreadyReplacedTheInterruptedWorker` cases hold a ready or retained-failure read while a newer claim takes its place. The delayed read must leave the newer record and its lease intact.

## Follow-up 16. Sustained outages and mixed backlog recovery

[MixedOutageTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/MixedOutageTests.cs) exercises `MixedOutageRestoresBacklogWithoutRepeatingEffects` through the normal worker queue, workflow dispatcher, authorized sessions and SQL Server provider. Both schedules begin with twelve durable queue rows. Six have leases, four limited workers are queued behind an active worker, and two workflow children are ready after a transactional charge.

The original host loses access to its persistence connections. One case expires its leases in SQL for rapid reproduction. The other waits for SQL Server's clock to expire all six leases and requires a reported renewal failure. Both set persisted deadlines in the past. A replacement loses connectivity while loading the run. On retry it races another runtime to drain the backlog. The relay rejects connections again during an authorized approval write.

| Boundary | Observations |
| --- | --- |
| Stale executor and capacity | One replacement holds the sole execution slot while the original executor is still alive. A late business write from the original rolls back on lease loss. Each of the five worker IDs commits once. A fresh worker can enter and complete afterward. |
| Overdue deadlines | The retry succeeds on the second call. Recurrence runs once more and waits with a future deadline until canceled. The expired approval records one decision under its original request ID without execution. The retained failure auto-cancels without re-executing. |
| Workflow backlog | Keep the committed charge, saved messages and output. Execute the two previously dispatched children with their original IDs and inputs. Inspect the saved final graph before normal retention can purge it. The business tables allow duplicate IDs so the counts can reveal a repeated write. |
| External operation | The test destination records a write on a separate autocommit connection. The replacement sees that operation key and requests an explicit review. Verify access denial for an outsider, a read-only actor, a general operator and the original submitter. A failed authorized write leaves the same version pending and no decision. Only a fresh authorized submission records the approval. |
| Reconnection | The old host reports lease loss for the suspended, retrying, recurring and executing workers and drops the retained failure. The queue, payload and recovery tables empty. Two approval records remain. |

The shared transaction ledger originally had a primary key on the worker ID. Phase 16 removed that constraint and reran Phases 13 through 15 so duplicate attempts could commit and be counted. For the sustained case, allow a full lease interval plus recovery time. The SQL test fixture uses an isolated database. No SQL service restart or machine-wide network change is needed.

## Follow-up 17. Application upgrades with durable work in flight

[ApplicationUpgradeTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/ApplicationUpgradeTests.cs) starts independent systems against one isolated SQL database per case. Apply the current schema once and disable automatic deployment on all hosts. The eight cases use the normal system startup, queue, approval and workflow entry points.

| Transition | Evidence |
| --- | --- |
| Ready or retained failed batch | A writer saves three typed checkpoints. One registration now requires approval, one bumps the lifecycle version and one remains compatible. Deliver the incompatible claims first in the real SQL batch. Previously an exception prevented the compatible worker from materializing. Check its saved cursor, per-worker error logs, unchanged recovery JSON for the skipped rows and original IDs on rollback. Retained failures require an explicit restart. |
| Pending approval | Change the reviewer grant and optionally roll back before a decision. The previous reviewer and the requester cannot approve. The current reviewer can approve once under the original request ID and version. Verify one execution and the saved audit identities. |
| Committed source, queued fan-out | Retain the committed source receipt and two dispatch IDs. Vary whether the changed host started before or after dispatch and whether the original owner claims against a stale local run. The unrelated tail completes. A compatible replacement finishes the pending children only if startup has not already failed the parent for a graph mismatch. |
| Open child transaction | Pause after the SQL business insert. Let the changed host fail the parent, then attempt transactional completion on the original owner. Verify a revision conflict, rollback, no receipt, the same retained worker ID and no further revision change on restart. |

Core regressions check the lease and pending cleanup counts, preserve final outcomes and original steps, reject a newly required approval on queue-only recovery and validate saved settings before advancing a saved pause. A non-durable workflow cannot enqueue durable fan-out children without a durable parent. The Phase 14 unavailable-readback test starts denying reads immediately after the transaction finishes so the new pre-execution graph lookup succeeds first.

The older JSON fixture uses the recovery shape at `9482bfb0`. The tests remove only the later `writeId` property from a live writer's JSON. Definition changes use different application registrations on the current runtime. Lease expiry is forced on isolated rows. This exercise does not run older binaries, downgrade the database, convert checkpoint payloads, or guarantee fair routing among continuously competing versions. A terminal definition mismatch can leave child rows requiring operator review. No automatic migration, replay or deletion policy is implied.

## Follow-up 18. Recovery fairness with one execution slot

[ConstrainedUpgradeTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/ConstrainedUpgradeTests.cs) reproduces a SQL Server starvation case. An older worker with a saved checkpoint wins the only slot. The new application rejects that lifecycle version. Before the fix the same row won again on each forced expiry, and **zero of three** compatible workers executed, both per definition and per concurrency key. The two retained-failure controls passed because retained failures do not take an execution slot on claim.

A rejected ready claim now gives back the unused SQL reservation under the worker ID and unexpired lease ID. The skipped row stays leased and the reader can claim the next eligible worker. It does not renew, rewrite, delete or requeue the skipped row. The SQL claim order, schema and public provider contracts stay unchanged.

| Scenario | Evidence |
| --- | --- |
| Three consecutive claims | Each fresh host admits the compatible follower during startup. Check the live slot count, lease rotation, exact saved JSON and recovered checkpoint offset. A returning owner cannot execute during the newer worker's held execution. Retained failures need an explicit restart once capacity is available. |
| Two keys in one provider batch | The same lease ID covers both rows. Releasing one reservation twice frees only its key. The other follower waits until the original worker leaves. Expired and replaced tokens cannot release a slot. |
| Competing graphs | A prestarted peer and a changed startup graph skip the incompatible child while ordinary work in the same group runs. The original child can finish under the matching graph if its parent is still active. An established mismatch failure stays final even after rollback. |
| Unavailable release | [Coordinator tests](../tests/Workable.Tests/Workers/WorkerPersistenceCoordinatorShould.cs) inject a timeout on release. A warning identifies the row and the next compatible entry in the batch is accepted. With logging disabled the same batch still drains after an injected timeout on an incompatible child. Cancellation during release stops the drain before the next worker is accepted. These faults are simulated. |

The SQL cases share an isolated database per case, use application registrations in one process, and force expiry on selected rows. They verify progress for a finite backlog and controlled owners. A compatible owner can still lose repeated claims for its own row to incompatible peers. No scheduling preference between application versions is implied. External stores and wrappers without the internal SQL capability retain their previous behavior.

### Isolated claim timings

The existing performance harness's unrestricted batches do not exercise reservation rejection or parent validation. [UpgradeClaimCostTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/UpgradeClaimCostTests.cs) uses the SQL integration fixture and provider directly. For each condition, two Release runs on SQL Server LocalDB used six warmup pairs and 80 measured pairs per run. Pair order alternated. Each cell lists the first and second run in milliseconds. No coverage collector was attached.

| Operation | p50 | p95 |
| --- | ---: | ---: |
| Next claim with the slot still occupied, no progress | 4.85 / 4.93 | 6.49 / 54.38 |
| Release of one unused reservation alone | 3.54 / 3.78 | 38.51 / 46.02 |
| Release and next claim, one follower admitted | 8.49 / 8.63 | 67.21 / 66.12 |
| One first lease, claim alone | 15.32 / 14.95 | 59.22 / 59.07 |
| One scoped parent read alone | 3.15 / 3.29 | 46.50 / 43.90 |
| One first lease with parent read | 18.50 / 18.23 | 63.92 / 61.95 |
| 32 first leases, claim alone | 17.30 / 17.14 | 64.87 / 61.48 |
| 32 sequential reads of one parent alone | 236.30 / 190.08 | 411.90 / 359.01 |
| 32 first leases with parent reads | 253.09 / 208.27 | 444.06 / 368.09 |

The release path makes one additional call per rejected ready claim with persistent concurrency. Compatible claims skip this call. The parent fixture uses synthetic dispatch records, verifies first leases, reads the scoped run and checks membership per child. Timings exclude setup, cleanup, application execution and host startup. The control measures provider claims alone. These local distributions have variable tails and do not estimate production throughput or network latency.

Run the following from the repository root with the isolated SQL integration fixture configured. Without the environment variable each test checks one pair and asserts outcomes without timing thresholds.

```powershell
$env:WORKABLE_MEASURE_UPGRADE_CLAIMS = '1'
try {
    dotnet test tests\extensions\sqlserver\Workable.SqlServer.Tests\Workable.SqlServer.Tests.csproj --no-restore -c Release --filter "FullyQualifiedName~UpgradeClaimCost" --logger "console;verbosity=detailed" --blame-hang-timeout 2m
}
finally {
    Remove-Item Env:WORKABLE_MEASURE_UPGRADE_CLAIMS
}
```

## Follow-up 19. Workflow claim validation under load

[WorkflowClaimValidationTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowClaimValidationTests.cs) holds the response from a real SQL parent read. The original reader entered the charge executor after another owner took the lease, after that owner committed, after cancellation and after startup with a changed graph. The SQL transaction fence prevented duplicate commits, but the stale code had already run.

The built-in SQL Server provider now reads multiple claimed workers together, matching each worker and lease and returning the persisted parent once per run. This initial read helps the reader decide which records to recover. Each initializer and executor must pass a fresh check **after** factory resolution. Concurrent starts from the claim batch can share this second read. Canceling one caller stops its wait while the provider read continues under the system lifetime. A provider failure reaches the waiting callers. A later start, restart or retry cannot reuse a previous result. [The coordinator tests](../tests/Workable.Tests/Workers/WorkerPersistenceCoordinatorShould.cs) hold one read open and verify that a new check observes the changed parent before the earlier read settles. The provider reads the queue before the parent, in the same order as transactional completion. The runtime subtracts elapsed request time from the remaining lease duration reported by SQL Server. A slow query can conservatively decline a valid lease.

| Schedule | Observable result |
| --- | --- |
| Old response delivered after handoff, committed replacement, cancellation or graph mismatch | No stale charge enters the business transaction. The committed replacement leaves one charge with the original ID and its output drives the expected fan-out. |
| Final SQL reply delayed beyond a shortened lease | Wait for database time to reach expiry. The worker is interrupted and the ledger stays empty. |
| Eight children from one `DispatchEach` and unrelated work | Hold eight SQL execution reservations. Interrupt the initial or final read, change lifecycle version, cancel the parent or replace all eight leases. The probe completes, all slots return and the old reader executes no child. For recoverable runs the matching host records all eight original IDs once. |
| Concurrent dispatch while validating | The first prototype deadlocked in the generated handoff tests. The revised query seeks only submitted queue rows before reading parents. An unrelated sibling held under a SQL write lock cannot stall the other leases. A replaced token and an unrelated system receive no grants. |
| Slow preparation | [Invocation tests](../tests/Workable.Tests/Execution/WorkerExecutionInvokerTests.cs) revoke permission before initialization, during initialization and inside the executor factory. [Coordinator tests](../tests/Workable.Tests/Workers/WorkerPersistenceCoordinatorShould.cs) also cover missing, expired, canceled and unavailable observations and the separate-read fallback. |

[WorkflowClaimWaveTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowClaimWaveTests.cs) starts the reader before dispatch and holds all executors until the last child arrives. Concurrent remote sibling writes previously hit a SQL deadlock with 30 or 31 of 32 receipts and unfinished cleanup after 20 seconds. The reader now serializes remote publication for each parent on that host. Cross-host writes still require the current lease and revision. The test checks durable receipt IDs independently of queue cleanup and captures the stored row immediately before normal retention can remove a completed parent.

Two preliminary timing samples found fewer visible receipts than calls immediately after cleanup. The original fixture did not record whether normal retention had already removed the parent. Repeated checks with pre-purge capture verified every ID. Follow-up 20 reproduced both visible counts by controlling retention. The original samples did not record purge events, so their precise cause remains unconfirmed.

The interrupted reads inject timeouts at controlled boundaries around real SQL operations. The lease changes, competing transactions and deadlocks use the actual SQL provider. This phase does not simulate a network disconnect. A grant is a point-in-time decision. It cannot revoke already authorized code, constructors or external effects. The tests do not establish deadlock freedom between arbitrary processes or fairness for unbounded fan-outs.

### Provider and execution timings

The table uses local Release builds without coverage and no other test suites running. Shared runs use one parent with sibling dispatches. Separate runs use one parent per child. All times are milliseconds.

- **First, last and cleanup** show the previous reader → revised reader. Each is the median of five measured runs after one warmup. Only three 32-sibling runs completed on the previous reader before the cleanup failure. There was no 96-child baseline. Timers start at `NotifyDurableWorkAvailable` after the dispatches have committed. They include claiming, validation, scheduling and actual executor entry. Cleanup ends when no queue rows remain. Verified includes reading back the receipt identities. Parent completion and host startup are outside the measurement.
- **Sequential and two sets** show SQL read p50 / p95 from [the paired provider test](../tests/extensions/sqlserver/Workable.SqlServer.Tests/UpgradeClaimCostTests.cs). Each pair uses the same leased synthetic records, alternating order over six warmup pairs and 80 measured pairs. Sequential reads the scoped parent once per child. Two sets performs two complete batched reads including lease validation. The real single-child path uses one scoped read and one validation. Staggered invocations can require more batches.

| Children | First | Last | Cleanup | Verified | Sequential | Two sets |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 shared | 7.26 → 12.04 | 7.26 → 12.04 | 90.25 → 92.06 | 94.85 | 2.45 / 46.03 | 7.85 / 54.96 |
| 8 shared | 7.88 → 17.78 | 22.78 → 17.79 | 108.01 → 93.77 | 96.86 | 53.65 / 144.83 | 12.74 / 54.94 |
| 8 separate | 8.31 → 16.69 | 25.02 → 16.69 | 102.47 → 91.69 | 96.07 | 49.37 / 136.37 | 13.08 / 56.65 |
| 32 shared | 7.74 → 17.92 | 67.71 → 20.93 | 496.86 → 232.42 | 235.20 | 282.84 / 396.38 | 14.68 / 58.43 |
| 32 separate | 8.71 → 30.94 | 90.86 → 30.96 | 181.10 → 122.54 | 126.76 | 231.74 / 342.13 | 14.96 / 64.47 |
| 96 shared | — → 41.88 | — → 47.68 | — → 811.10 | 815.27 | — | — |

The extra permission check costs time on single-child runs and the brief grouping interval can delay the first executor. Large waves get to the last executor faster. The per-parent write gate still makes receipt publication a significant part of shared-parent cleanup. These small local samples do not predict production throughput or set timing thresholds for CI.

To repeat, use the Release command in Follow-up 18 with `WORKABLE_MEASURE_UPGRADE_CLAIMS=1` and replace the filter with `"FullyQualifiedName~WorkflowValidationReadCost|FullyQualifiedName~WorkflowClaimWave"`. Without the variable the tests verify outcomes once per case.

## Follow-up 20. Concurrent receipt publication across independent processes

[WorkflowProcessPublicationTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowProcessPublicationTests.cs) starts a durable workflow through the command dispatcher and runs three to five child hosts in distinct OS processes on one machine. The parent stays available to observe progress. When it takes over canceled work after process loss, the fixture limits recovery to one child per claim so every expired sibling requires another claim. Real SQL claims partition the work in a controlled order. A barrier releases overlapping publication attempts after every child has entered its executor. SQL Server can serialize commits. Each case has its own database. The business table permits duplicates and records process ID, worker ID and input. The assertions match those rows to the original dispatch order, persisted outputs and live worker outcomes, check the final parent both live and in storage, and require an empty queue and zero occupied execution slots.

| Schedule | Evidence |
| --- | --- |
| Ordinary and transactional waves | 32 and 96 siblings per wave, plus a 64-child wave split between both modes. All results were visible before retention. Each worker had one business row. |
| Kill the owner before or after SQL commit | Killing the process with a staged transaction left no effect. Killing it after commit and before executor return left one result. A fifth host executed eight or seven remaining children respectively for that owner. Both runs finished with the original 32 IDs and one effect each. |
| Replace eight leases while the original owner remains live | The old attempts were interrupted at the transaction fence. Only the replacement committed those eight effects. |
| Kill an ordinary publisher after SQL commits its first receipt but before acknowledgment | The replacement skipped that child. The other seven effects on that host had committed without receipts and ran again. The final ledger had 39 rows for 32 distinct children and 32 receipts. Ordinary effects still require idempotency. |
| Cancel after one transactional commit | Previously, 31 workers failed after their transactions rolled back. With cancellation complete, all 31 rows were retained as failures. Holding the acknowledgment of the running parent's persisted Cancel command also reproduced 31 live failures. The application still receives a conflict and must roll back and propagate it. The runtime now treats that specific cancellation conflict for the same worker as cancellation after the executor unwinds. The first result remains visible. |
| Kill a child host after parent cancellation | Seven ready rows previously remained stranded. The surviving host now takes a fresh lease and cleans them up without executing. The other 24 live children cancel. The first committed result survives. |

The initial fix was limited to previously claimed transactional children with empty recovery state. Follow-up 21 expands cancellation to all compatible unfinished children. Neither change reopens the parent. The tests force expiry on selected SQL rows. They kill real processes while SQL Server stays available.

[WorkflowClaimWaveTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowClaimWaveTests.cs) separately uses two runtimes in a single process to hold the last acknowledgment and permit exactly one of one or two of eight separate parents to be purged. Before purge, all original receipt IDs were present. A later read found zero and six respectively. This reproduces the observations from Follow-up 19 without establishing what happened in the original samples.

### SQL publication and cleanup cost

A 96-child ordinary wave produced SQL Server deadlock error 1205 during final queue deletion. The existing retry eventually drained the queue. In a separate [locked-sibling regression](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowClaimValidationTests.cs), checking a replaced lease for a receipt could block on an unrelated worker for the entire five-second test deadline. The receipt write now seeks the submitted worker keys using the existing queue primary key, retaining update and serializable locks. The regression publishes a valid receipt under the sibling lock, rejects the stale token and verifies that the committed receipt survives.

These are median milliseconds from releasing the barriers through observing settled peers, the expected persisted parent status and an empty queue. Each column uses three matched Release runs on local SQL Server, with the cancellation fixes in place. Timings include process communication and polling. They exclude setup, initial claims and final ledger checks. Ordinary workers can begin their business writes before the publication barrier. Transactional workers begin their transactions after release. Compare each row across the two versions.

| Children and owners | Before receipt lease seek | With receipt lease seek |
| --- | ---: | ---: |
| 32 ordinary, 4 owners | 505 | 503 |
| 96 ordinary, 4 owners | 12,115 | 931 |
| 32 transactional, 4 owners | 270 | 226 |
| 96 transactional, 3 owners | 760 | 771 |
| 32 cancel, 4 owners | 187 | 174 |
| 32 pending cancellation, 4 owners | 170 | 171 |
| 32 cancel with owner loss, 4 owners | 168 | 165 |

The earlier 96-child ordinary samples ranged from 1.11 to 14.65 seconds. One additional diagnostic run caught the deadlock directly. Seven instrumented runs with the seek finished in 0.93–1.15 seconds with no cleanup error. The samples do not identify the cause of every slow run or establish freedom from deadlocks. Machine load varied during the measurements. No latency thresholds were added.

To repeat the interaction tests, run the SQL Server test project in Release with the filter `"FullyQualifiedName~IndependentProcessesPublishSiblingReceipts|FullyQualifiedName~CompletedRemoteReceiptsCanDisappear|FullyQualifiedName~WorkflowClaimDoesNotWait"` and detailed console logging.

## Follow-up 21. Cancel every unfinished child

The multi-process pending-cancellation schedule holds acknowledgment of the committed request until remote children have left the queue and the joining host reads back the pending cancellation. The join can see a missing worker in that interval. The accepted cancellation must still settle as canceled, with the original committed effect intact and no occupied execution slots.

Canceling the workflow ends the right to resume its unfinished children, including children that would normally need a reviewer, timer, manual restart or external reconciliation. Keep completed children completed. An external operation and a workflow child have separate outcomes. An operator may still need to reconcile the operation after the workflow stops.

[WorkflowCanceledObligationTests](../tests/extensions/sqlserver/Workable.SqlServer.Tests/WorkflowCanceledObligationTests.cs) exercises the command dispatcher and worker sessions against isolated SQL Server databases. Four cases launch and kill a separate .NET child process. The remaining cases use separate Workable systems in the test process. Expiry is forced on the isolated queue rows. The tests keep the database running.

| Boundary | Reproduction and regression |
| --- | --- |
| Lose the child owner before canceling the workflow | The replacement previously skipped every tested child. A fresh claim now settles a pending approval, delayed retry, retained failure or external reconciliation with a checkpoint. The same worker ID is canceled and cannot restart. Cleanup drains the queue and recovery rows. |
| Cancel while another host owns the worker | A live owner previously renewed outstanding work without observing cancellation. Periodic checks now reach idle children and request cooperative cancellation of running work independently of lease renewal. |
| Review before, across or after parent cancellation | Originally, a reviewer who entered the save before cancellation could commit afterward. Hold that authorized save, commit parent cancellation, then release it. SQL rejects the late decision. The withdrawal is recorded exactly once under the original request ID. An approval committed first retains its decision. A reader cannot approve or read the audit. |
| Operator tries to resume | Previously, a retained failure could accept Start and a retry could accept Push after cancellation. The owner now rejects those requests and a resolution of an external input request. No additional effect is recorded. |
| Old owner held after withdrawal and canceled receipt | A matching canceled receipt previously prevented cleanup. Hold the old delete, expire its lease and require a replacement to drain the queue before releasing it. The original withdrawal survives once. |
| Ordinary effect commits before parent cancellation, executor returns afterward | The worker previously reported success after cancellation. A fresh parent check on ordinary success now settles the child as canceled. The separately committed application row is still outstanding. Transactional completion uses the receipt committed with the effect as tested in Follow-up 20. |

The external destination is modeled by a separate autocommit connection and a table without a uniqueness constraint. The test records an outstanding obligation before suspension. The application row survives. The canceled worker retains its checkpoint timestamp for the normal lifetime of its snapshot. A pending approval uses the configured projection and independent history retention. A plain request for input creates no approval record. Normal final cleanup removes private recovery data. Applications must keep external receipts and unresolved obligations in their own durable records.

[Coordinator tests](../tests/Workable.Tests/Workers/WorkerPersistenceCoordinatorShould.cs) cover first claims, missing inline recovery, compatibility failures, loss of ownership during withdrawal, stored terminal states, and providers without optional lifecycle storage. [Approval schedules](../tests/Workable.Tests/Queue/ApprovalScheduleTests.cs) exercise a conflicting save and repeated decision. The custom-store test injects the conflict. Only SQL Server was tested for the actual ordering of transactions.

The poll runs every five seconds and groups up to 256 leased children per read with SQL Server. Its interval does not bound settlement during outages, contention or uncooperative execution. Execution permission and ordinary success checks are point-in-time observations. Transactional completion is needed to order the effect itself against cancellation. Nothing here compensates external operations, migrates incompatible records or reopens canceled parents.

## Remote completion during pause and receipt retries

[`RemoteReceiptTests`](../tests/extensions/sqlserver/Workable.SqlServer.Tests/RemoteReceiptTests.cs) starts a peer before dispatch so it owns a child without a local parent. Two hosts share an isolated SQL database in one process. The tests hold the parent's final pause write, let an ordinary or transactional child finish, then check the receipt, queue cleanup, durable pause and same-host resume. Downstream rows and worker identities show whether the original output was consumed once. Separate cases inject one or two timeouts before a receipt write. These are simulated errors while SQL Server remains available. A separate case locks a queue key during the peer's only explicit wake, verifies an empty claim and then releases the lock. The fixture uses a one-second fallback poll so recovery can finish within its five-second observation window. The production default remains five seconds. Another case changes the SQL lease ID just before publication, leaving the parent revision unchanged. The stale peer must forget the child without publishing a receipt or deleting the replacement's queue row.

[`WorkflowPersistenceCoordinatorShould`](../tests/Workable.Tests/Workflows/WorkflowPersistenceCoordinatorShould.cs) checks that a changed pause request or dispatch prevents merging, that declined publication protects the queue row and that retirement releases checkpoint payloads while fencing queued writes and deletes. [Generated schedules](../tests/Workable.Tests/Modeling/WorkflowScheduleTests.cs) also race pause and purge against dispatch after a join.

## Shutdown and restart during durable claims

The full performance comparison exposed two ways to strand work. The SQL shutdown test holds a child claim during the scoped parent read, begins shutdown and releases the read during interruption of another worker. The stopping host must leave the child unmaterialized, with no cancellation receipt or business effect. After lease expiry a replacement completes the original child and its dependent work. The coordinator tests cover both ready and retained claims.

The same-instance restart test observes a real SQL lease renewal for a new worker. The interrupted worker's original deadline must remain unchanged. The test then expires that lease and verifies recovery and cleanup by worker ID.

For transactional children, the SQL provider can append one receipt to the validated parent revision in the caller's transaction. Tests cover rollback, stale revision, sibling preservation, large output and cancellation. Concurrent sibling notifications may share a read only if all joined before the read began. A later notification must see a newer cancellation decision.

## Boundaries of the evidence

Each SQL integration case uses a separate database. Ordinary connections share a pool scoped to that database, which the fixture clears before dropping it. The transport relay disables pooling and connection retries so an existing session cannot hide a connection refusal. Startup probes also use fresh connections.

- The single-worker clock model, local pair model and SQL provider model run independently. The pair model uses one slot, strict capacity and two subjects. It does not generate arbitrary concurrent schedules or combine every timer with durable handoff. Approval deadlines and failed-worker auto-cancellation use focused tests.
- The Phase 5 model covers ten action sequences on a fixed fan-out graph. Phase 6 varies the graph with one failed dispatch per run. Phase 7 varies repair order on a fixed two-branch graph. Phase 8 combines nested groups and multiple faults with sequential commands at controlled boundaries. Phase 9 enumerates specific overlaps on two workflow shapes and two SQL scenarios. It does not explore arbitrary thread schedules, a process crash during the write, or a canceled stop request. The final action races use controlled persistence writes in the core suite. The SQL constraint models a rejected resume write. It does not simulate a lost acknowledgment of that write.
- The branch report includes the defensive step-kind check in `GetStepWorkerIdsPage`. Dispatch, fan-out, branch and parallel pages have already returned at that point. All remaining valid steps are joins. No coverage exclusions were added.
- The timer tests use a controlled clock and wait for timer registration before advancing time. The automatic cancellation tests deliver a captured batch directly to the runtime. Separate scheduler tests cover wake-up and batching.
- The SQL tests use isolated databases, held writes, explicit lease expiry and separate owners. The scheduling test constructs the first incomplete dispatch through the store and queue APIs. The replacement uses the normal scheduler. Phase 10 kills a Workable host while SQL Server remains available. Phase 11 injects a lost acknowledgment after a confirmed commit. It uses separate runtimes in one test process and an orderly stop for the third-host handoff. Phase 12 allows unrestricted downstream claims in one schedule after assigning the source approvals to different hosts. It does not explore every initial claim order, simultaneous control requests across all owners, database failover, transport loss during commit or simultaneous process deaths.
- Phase 13 kills a process at known commit boundaries. Phase 14 injects the same timeout after real SQL commits and rollbacks and separately fails receipt readback. It does not cut the SQL connection during commit, fail over the database, kill the host during a competing control request or verify third-party providers.
- Phase 15 was exercised with SQL Server LocalDB over current-user Windows named pipes. The TCP path for container SQL Server was not exercised here. The cut closes a live transport. The unavailable-read cases reject new connections. Lease expiry is imposed on the isolated queue row. The database remains running throughout. These tests do not establish behavior across database restart, replica failover or a long outage spanning repeated renewals. The competing Workable systems run in one test process.
- Phase 16 denies new persistence connections through the local relay. SQL Server and independent business connections stay available. Only the sustained variant waits for real lease expiry. The test adjusts retry, recurrence, failure and approval dates in the isolated database. Its external operation uses a test table in the same database and an application-defined review protocol. It does not prove exactly-once delivery to an arbitrary service, cover simultaneous writes at the destination or prevent an expired executor from continuing to run code.
- The tests count executor calls for specific orderings. Durable delivery remains at least once. External business operations still need idempotency or [transactional completion](guides/configuration/queue-durability.md).
- For future lifecycle changes, add the new ordering alongside its closest regression. Check the caller, durable state and competing owner both while progress is blocked and after it settles.
