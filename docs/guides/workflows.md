# Workflows

## Intent

Workflows let a host register a named multi-step orchestration that dispatches existing Workable work definitions and coordinates them with sequencing, parallel dispatch, and join behavior.

## Workflow Model

Workflow definitions are registered on `IWorkSystemBuilder` with `AddWorkflow(...)`.

The workflow step graph is composed from built-in step kinds:

- `DispatchWork`
- `DispatchEach`
- `Parallel`
- `Branch`
- `Join`

Workflow definitions also carry:

- authorization metadata
- input and output schemas
- revision and version metadata

Workflow runs are started by workflow name. Callers may also supply an optional workflow `WorkInput`. Child steps either use the static `WorkInput` values configured on the workflow definition or explicitly bind to the workflow-run input. Non-durable workflow run snapshots are in-memory process state. Durable workflows persist run snapshots through the registered `IWorkPersistenceStore`.

## Registering A Workflow

Workflows are registered directly inside one hosted Workable system.

```csharp
services.AddWorkableSystem(builder =>
{
    var prepareDefinition = WorkDefinition.Create("orders.prepare");
    var emailDefinition = WorkDefinition.Create("orders.email");
    var invoiceDefinition = WorkDefinition.Create("orders.invoice");

    builder.AddWork(
        prepareDefinition,
        (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));

    builder.AddWork(
        emailDefinition,
        (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));

    builder.AddWork(
        invoiceDefinition,
        (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));

    builder.AddWorkflow(
        WorkflowDefinition.Create(
            "orders.fulfillment",
            description: "Prepare the order, then send email and invoice work in parallel.",
            category: "Orders"),
        workflow => workflow
            .DispatchWork("prepare", prepareDefinition)
            .RunParallel("notify", parallel => parallel
                .DispatchWork("email", emailDefinition)
                .DispatchWork("invoice", invoiceDefinition))
            .Join("settle"),
        authorize: auth => auth
            .AllowReadToGroups("orders.read")
            .AllowOperateToGroups("orders.ops"));
});
```

Workflow names must be unique within one system and are matched case-insensitively.

## Durable Workflows

Durable workflows opt in through `WorkflowCoordinationConfiguration.Durable`.

```csharp
var prepareDefinition = WorkDefinition.Create("orders.prepare");
var emailDefinition = WorkDefinition.Create("orders.email");
var invoiceDefinition = WorkDefinition.Create("orders.invoice");

builder.AddWorkflow(
    WorkflowDefinition.Create(
        "orders.fulfillment.durable",
        coordination: WorkflowCoordinationConfiguration.Durable),
    workflow => workflow
        .DispatchWork("prepare", prepareDefinition)
        .RunParallel("notify", parallel => parallel
            .DispatchWork("email", emailDefinition)
            .DispatchWork("invoice", invoiceDefinition))
        .Join("settle"));
```

Durable workflows:

- require a named Workable system so recovery can scope runs consistently across restarts
- persist the latest workflow-run snapshot through `IWorkPersistenceStore`
- upgrade child dispatches to durable queueing so replay can reconnect child workers to the workflow run
- persist workflow-run step transitions and durable child-worker enqueue in one store-defined transaction at each durable dispatch boundary
- persist retained child completion receipts on the workflow run so joins and operator views do not depend on completed child workers remaining queryable forever
- persist accepted workflow pause and cancel requests on the workflow-run snapshot before acknowledging them
- scan for incomplete runs for that named system when the system starts and resume them from the persisted step state

## Definition Model

`WorkflowDefinition` includes:

- `Name`
- `Category`
- `Description`
- `InputSchema`
- `OutputSchema`
- `Authorization`
- `Revision`
- `Version`

## Step Kinds

### Dispatch Work

`DispatchWork(stepName, workDefinition, input)` queues one existing work definition.

- `stepName` is the stable workflow-local step name
- `workDefinition` is the target registered `WorkDefinition`
- `input` is optional static `WorkInput`

`DispatchWorkFromWorkflowInput(stepName, workDefinition)` queues one existing work definition using the input supplied when the workflow run was started. Multiple steps can bind to the same workflow input.

```csharp
builder.AddWorkflow(
    WorkflowDefinition.Create("orders.fulfillment"),
    workflow => workflow
        .DispatchWorkFromWorkflowInput("prepare", prepareDefinition)
        .DispatchWork("notify", emailDefinition));

await workflows.Start(
    "orders.fulfillment",
    requestContext,
    WorkInput.FromValue(new FulfillmentInput("order-123")),
    cancellationToken: cancellationToken);
```

If the queue request is rejected, the workflow fails immediately.

### Dispatch Each

`DispatchEach(stepName, sourceStep, workDefinition, selector)` waits for the referenced earlier step to complete successfully, resolves a JSON array from that step's retained output, and queues one child worker per array element.

- `stepName` is the stable workflow-local step name
- `sourceStep` is a typed reference returned by an earlier `DispatchWork<TOutput>(...)` or by calling `Outputs<TOutput>()` on a `DispatchEach(...)` step
- `workDefinition` is the target registered `WorkDefinition`
- `selector` identifies the array inside the source output. `output => output.Items` resolves `/items`; `output => output` selects the root array.

Each array element becomes the `WorkInput` payload for one queued child worker.

`DispatchEach(...)` performs the fan-out queueing before it waits for the expanded children. Canceling one accepted child therefore does not prevent its accepted siblings from starting. Of the three child-cancellation policies, only `CancelWorkflow` responds by requesting cancellation of every remaining outstanding child.

`DispatchEach(...)` also accepts a `canceledChildBehavior` that controls what happens when an expanded child worker is canceled:

- `WorkflowCanceledChildBehavior.Continue` is the default. The canceled child is treated as skipped, and the workflow waits for the remaining children before continuing.
- `WorkflowCanceledChildBehavior.Block` leaves the workflow blocked at its next join or final child wait without canceling the remaining siblings.
- `WorkflowCanceledChildBehavior.CancelWorkflow` cancels the workflow and requests cancellation of its remaining outstanding child workers.

The policy applies only to workers expanded by that `DispatchEach(...)` step. Canceled workers created by ordinary `DispatchWork(...)` steps continue to block the workflow.

The operator view follows the configured policy. With `Continue`, the `DispatchEach` node remains `WaitingOnChildren` while any sibling is active and becomes `Completed` after every sibling has either completed or been canceled; its child summary still reports the canceled count. `Block` reports the node as `Blocked`, and `CancelWorkflow` reports it as `Canceled`.

The cancellation policy is part of the workflow definition fingerprint used for durable recovery. Changing it while an incomplete durable run is retained produces the same definition-mismatch handling as changing the workflow step graph.

```csharp
var loadDefinition = WorkDefinition.Create("orders.load");
var processDefinition = WorkDefinition.Create("orders.process");

builder.AddWork(loadDefinition, (_, _, _) =>
    Task.FromResult(WorkExecutionResult.Success(
        WorkOutput.FromValue(new OrderBatchOutput([new OrderItem("a"), new OrderItem("b")])))));

builder.AddWork(processDefinition, (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));

builder.AddWorkflow(
    WorkflowDefinition.Create("orders.dispatch-each.typed"),
    workflow =>
    {
        var load = workflow.DispatchWork<OrderBatchOutput>("load", loadDefinition);
        workflow.DispatchEach(
            "fan-out",
            load,
            processDefinition,
            output => output.Items,
            canceledChildBehavior: WorkflowCanceledChildBehavior.Continue);
    });
```

That authored shape still persists the same replay information, but the source step reference and selector path are now derived from typed values instead of hand-authored strings.

When each fan-out child produces a known output type, `Outputs<TOutput>()` returns a typed reference to those per-child outputs. A later `DispatchEach(...)` applies its selector to every completed child output, enabling chained fan-out without reconstructing a reference from the earlier step name.

```csharp
var processedOrders = workflow
    .DispatchEach("process-orders", load, processDefinition, output => output.Items)
    .Outputs<ProcessedOrderOutput>();

workflow.DispatchEach(
    "publish-artifacts",
    processedOrders,
    publishDefinition,
    output => output.Artifacts);
```

### Run Parallel

`RunParallel(stepName, configure)` starts its direct child steps concurrently and waits for those child structures to settle before the workflow moves on.

A parallel section can contain direct `DispatchWork(...)` steps or named sequential branches created with `Branch(...)`.

### Branch

`Branch(branchName, configure)` is available inside `RunParallel(...)`. Each branch has its own sequential workflow body, while sibling branches execute concurrently.

Branch bodies use the full `IWorkflowBuilder` surface. They can dispatch work, use typed `DispatchEach(...)`, create nested parallel sections, and use branch-local joins. A join inside one branch waits only for outstanding child work in that branch. If a sibling fails or suspends, it remains visible to the outer join and to workflow controls, regardless of branch declaration order.

```csharp
workflow => workflow
    .RunParallel("release-streams", parallel => parallel
        .Branch("mobile", branch => branch
            .DispatchWork("build", mobileBuildDefinition)
            .RunParallel("smoke-tests", smoke => smoke
                .DispatchWork("ios", iosSmokeDefinition)
                .DispatchWork("android", androidSmokeDefinition))
            .Join("mobile-tested")
            .DispatchWork("sign-off", mobileSignOffDefinition))
        .Branch("web", branch => branch
            .DispatchWork("build", webBuildDefinition)
            .DispatchWork("sign-off", webSignOffDefinition)))
    .Join("release-streams-complete");
```

### Join

`Join(stepName)` waits for earlier dispatched child work to settle.

If any outstanding child worker fails, pauses, or is interrupted, the join step completes as blocked. A canceled child also blocks unless its originating `DispatchEach(...)` step configures `Continue` or `CancelWorkflow`. Workable resumes a blocked join automatically when its last blocking child finishes successfully. When a completed child worker has already been purged, joins use the workflow's retained child completion receipt.

## Execution Semantics

Top-level workflow steps are processed in registration order.

- a `DispatchWork(...)` step queues child work and records the accepted child worker id on the workflow step snapshot when one exists
- a `DispatchEach(...)` step waits for its source-step outputs, expands the resolved array, and records the accepted child worker ids for the queued fan-out workers
- a `RunParallel(...)` step executes direct child dispatches and named branch bodies concurrently, and records their accepted worker ids on the parallel step snapshot
- a `Branch(...)` step executes its nested workflow steps in order while sibling branches continue independently
- a `Join(...)` step waits for the outstanding child work in its scope before later steps in that scope continue
- a durable workflow persists each dispatch or join transition before later recovery depends on it

Workflow completion waits for accepted child work. `Join(...)` is the synchronization point inside the step graph.

A top-level `Join(...)` waits for all previously dispatched work that remains outstanding across branches. A branch-local join starts a new outstanding set only within its own branch. The same rules apply when a durable run resumes on another host.

```csharp
var workADefinition = WorkDefinition.Create("work.a");
var workBDefinition = WorkDefinition.Create("work.b");
var workCDefinition = WorkDefinition.Create("work.c");
var workDDefinition = WorkDefinition.Create("work.d");

workflow => workflow
    .DispatchWork("a", workADefinition)
    .RunParallel("fanout", parallel => parallel
        .DispatchWork("b", workBDefinition)
        .DispatchWork("c", workCDefinition))
    .Join("j1")
    .DispatchWork("d", workDDefinition)
    .Join("j2");
```

In that workflow:

- `j1` waits for `a`, `b`, and `c`
- `j2` waits for `d`

If a child worker completes as failed, paused, or interrupted, the workflow run completes as `Blocked`. Canceled `DispatchWork(...)` children also block. A canceled `DispatchEach(...)` child follows that step's configured cancellation behavior. An operator can issue `Start` for a blocked workflow; when the blocking cause is a final canceled child, the run blocks again because starting it does not replace that child outcome. Workable checks each waiting branch independently. For example, suppose the left branch joins two failed workers and the right branch waits for approval. Restarting just one worker leaves the left join blocked. When both retries succeed, the left branch continues even if the approval is still pending. A branch waiting to expand a `DispatchEach(...)` can likewise continue when its source is ready. The run can return to `Blocked` while the other branch waits. The outer join still requires both branches.

Completed child workers and completed workflow runs have separate retention lifetimes. Workable records the child completion receipt on the workflow run before later cleanup depends on it, so worker retention can stay aggressive without breaking joins or workflow status views.

`DispatchEach(...)` uses the retained child completion receipts the same way joins do. That means source workers can still be expanded even after the original child worker has been purged, as long as the workflow run still retains the completion receipt.

## Authorization

Workflow authorization uses the same builder and metadata model as work authorization.

```csharp
var childDefinition = WorkDefinition.Create("sample.child");

builder.AddWorkflow(
    WorkflowDefinition.Create("workflow.demo"),
    workflow => workflow.DispatchWork("dispatch", childDefinition),
    authorize: auth => auth
        .AllowReadToGroups("workflow.read")
        .AllowOperateToGroups("workflow.ops"));
```

Workflow controls enforce the same fine-grained grants and synchronous requirements as work controls:

- starting a new workflow run requires `WorkOperationPermissions.Queue`
- resuming a paused or blocked run requires `WorkOperationPermissions.Start`
- pausing a run requires `WorkOperationPermissions.Pause`
- canceling a run requires `WorkOperationPermissions.Cancel`

`AllowOperateToGroups(...)` and `AllowOperateToKnownAuthenticatedUsers()` grant all of those operations. Use `AllowQueue...`, `AllowWorkerActions...`, or `AllowOperations...(mask)` when a workflow needs narrower audiences. Queue requirements evaluate the proposed workflow input. Worker-action requirements evaluate the retained original workflow input and receive the workflow action and run id through the existing work-authorization requirement contexts. The context's definition projection carries the workflow's name, description, category, schemas, metadata, and authorization metadata.

Read remains independent from operation authorization. Read controls workflow catalog and retained-run queries; it is not required to start or control a run. Read and operation grants both imply discoverability. Requests for a workflow name or run id that the caller cannot discover return the same not-found outcome as nonexistent targets, while a discoverable target can return unauthorized when the caller lacks the requested operation.

The workflow graph is also its child-execution declaration. `DispatchWork(...)`,
`DispatchWorkFromWorkflowInput(...)`, and `DispatchEach(...)` may queue the work definitions named by
those steps using the workflow's accepted execution authority. Workflow registrations therefore do not
also call `AllowChildExecution(...)`, and the caller does not need direct queue permission on each child.

That delegation exists only while Workable executes the registered workflow graph:

- queueing the child directly still requires the child's queue permission
- reading a child worker still requires the child's read permission
- direct child-worker actions still require the child's worker-action permission
- workflow pause, resume, and cancel may propagate to that run's own outstanding children without
  granting the caller direct control of those workers
- child input and configuration validation, capacity, concurrency, idempotency, and durability still apply

The initiating actor, origin, and authentication state remain attached to each dispatched child for audit.
For durable workflows, recovery retains that accepted graph-execution authority; it does not create a
general permission to queue or control the child outside the workflow.

Workflow operator projections enforce that same child Read boundary. Child ids, definition names,
states, samples, summaries, and paged totals include only child definitions the viewing caller may
Read, including when a completed child is represented by a retained workflow receipt.

Parent workflow state also does not copy arbitrary child queue, completion, cancellation, or exception
messages across that boundary. An unsuccessful child is represented by a stable workflow-owned status
message, and a rejected child dispatch or cancellation uses a stable workflow-owned rejection message.
The child's retained output and diagnostic messages remain available only through child-authorized reads;
workflow engine exceptions and malformed dispatch-each JSON errors likewise use non-diagnostic text.

## Starting From In-Process Code

In-process services can start workflows through `IWorkflowCommandDispatcher`.

```csharp
var result = await workflows.Start(
    "orders.fulfillment",
    requestContext,
    new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted),
    cancellationToken);
```

To provide data to steps bound with `DispatchWorkFromWorkflowInput(...)`, pass `WorkInput` when starting the workflow.

```csharp
var result = await workflows.Start(
    "orders.fulfillment",
    requestContext,
    WorkInput.FromValue(new FulfillmentInput("order-123")),
    new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted),
    cancellationToken);
```

The dispatcher resolves the target Workable system, applies workflow operate authorization using the supplied `WorkRequestContext`, starts the workflow by name, and can either return after acceptance or wait for terminal workflow completion.

ASP.NET Core endpoints can use `IHttpContextWorkflowCommandDispatcher` to build the request context from the current `HttpContext`.

## Child Work Provenance

Workflow-started child work stores the caller's actor, origin, and authentication state in `WorkRequestContext` and adds a workflow correlation identifier to the queued `WorkInput`:

- `workflow-run`

This system-reserved value is searchable correlation metadata, not authorization evidence. Ordinary queue requests
cannot supply it. Workable separately assigns and durably retains system-owned workflow provenance for lifecycle
handling, worker-to-workflow navigation, and delegated workflow control.

Authorized worker readers receive only the trusted workflow run id needed for correlation and navigation. Workflow
definition and step provenance remains internal to Workable's containment checks and trusted persistence boundary;
reading those workflow details still requires workflow read permission.

Stored authorization snapshots are not retained.

## Runtime Storage

Non-durable workflow run snapshots and step status are in-memory process state.

Stopping the process clears:

- active non-durable workflow run state
- historical non-durable workflow run snapshots

Durable workflows persist run state and retained child completion receipts through `IWorkPersistenceStore`. On startup, Workable lists durable workflow runs for the same named system, rehydrates the runs that still have retained lifetime, resumes waiting joins or trailing child-work completion from the persisted step snapshots, and checks which blocked branches can resume using retained receipts and current worker state.

If the process exits after a successful child receipt commits, recovery can clean up the matching queue row without running that child again. If it exits before the receipt commits, the same worker can execute again. Make external effects idempotent. SQL Server checks both the run revision and any new child receipt leases before accepting a snapshot. An incompatible write retires the stale local run and rolls back any uncommitted child enqueue. A caller still waiting on that host can receive `WorkflowPersistenceConflictException`.

A `CompleteDurably` child saves its receipt in the business transaction. A join on a different host can advance as soon as that transaction commits. Every transactional `DispatchEach` source must pass the successful result to [transactional completion](configuration/queue-durability.md#transactional-workflow-results) before commit, including when the source and parent share a host. Workable rejects a workflow start if the registered store lacks transactional receipt support for a step that needs it.

Canceling a workflow cancels **every unfinished child**, including retained failures, approvals, suspensions and retries. The `DispatchEach` canceled-child policy governs the opposite direction, when an individual child is canceled. Completed children keep their results. A remote host checks outstanding leases periodically, so the parent can reach `Canceled` before all owners finish cleanup. An unavailable owner can be replaced after lease expiry. Already running code must cooperate with its cancellation token. An external operation can still have taken effect. Keep its reconciliation record independently of the [worker lifecycle](configuration/worker-lifecycle.md).

If a parent accepts cancellation while a remote transactional child is running, a receipt that committed first stays on the run. A later attempt to stage success gets `WorkflowPersistenceConflictException`. Roll back the transaction and let the exception propagate. Workable recognizes the cancellation of that exact dispatch and settles the child as canceled. A conflict with another graph, an unrelated worker or an earlier receipt does not supply this evidence.

A completed run can disappear from storage once its last worker has been removed. When investigating delivery, inspect the run and its receipts before retention or check the business ledger. A query after queue cleanup alone cannot establish whether the receipt was saved.

Different hosts can finish siblings of the same durable join. If both start from the same revision, Workable rereads the saved run and combines independent receipts when the workflow and dispatched children still match. The retry checks the original leases. A running join can use a saved receipt after a peer removes the worker's queue row. Losing the acknowledgment of a committed receipt can also be resolved by readback. These checks do not synchronize all hosts' in-memory views. A host with an old snapshot can still lose a competing control action.

Parallel branches can also progress on different hosts. For example, one host may fan out a list while another still holds a sibling approval. A worker host that started before the parent existed can publish a result for its leased child against the saved dispatch. This does not give it control of the parent. If another result commits during fan-out, the dispatching host can keep the same staged worker IDs when the previous graph is unchanged. A host canceling a paused or blocked workflow checks its revision before withdrawing child approvals.

Stopping a host cancels its local workflow handle. During graceful shutdown, Workable waits for in-progress child finalization before flushing queue deletions. If the last blocking child finishes during shutdown, the stopping host saves its receipt and leaves automatic resume to the next host. That host can use the saved output even after the child queue row is gone. An operator's cancellation remains durable.

Accepted pause and cancel requests on durable workflows are stored on the persisted run snapshot. If a process recycles after the action is accepted but before the execution loop observes it, recovery reapplies the stored control request before workflow execution resumes.

Final workflow runs remain visible while their child workers are still retained. Once the last child worker for that final run is purged, Workable removes the workflow run too. Durable providers keep the persisted workflow row for that same lifetime and delete it when the final run no longer has any retained child workers.

## Workflow Run Lifecycle

Workflow runs use these public statuses:

- `Running`
- `Paused`
- `Blocked`
- `Completed`
- `Failed`
- `Canceled`

`Paused` means the workflow accepted a pause request and stopped before dispatching later steps. `Blocked` can mean a child failed, paused or suspended, or a canceled `DispatchEach(...)` child used the `Block` policy. When a child requests a response, resolve the suspension on that child. The workflow waits for the same child to complete and then continues automatically without dispatching a replacement. A successful retry can release a join once its other dependencies are satisfied. A canceled child is already final, so starting a workflow blocked by that cancellation does not make the child successful; an operator can leave the run blocked for inspection or cancel the workflow run.

Workflow actions follow the workflow-run status:

- `Pause` applies to `Running` runs
- `Start` applies to `Paused` and `Blocked` runs
- `Cancel` applies to `Running`, `Paused`, and `Blocked` runs

If the last child succeeds while Workable is accepting a parent action, the order matters. An accepted `Cancel` leaves the run canceled, even if a remote peer removes its canceled child before the parent receives acknowledgment. An accepted `Pause` leaves it paused until `Start`, which can finish the run without dispatching the child again. If Workable commits completion first, it rejects either action.

A child on another host can finish after Workable accepts a pause and before the parent stores its paused state. The parent can incorporate new receipts while settling that same pause if the saved graph, dispatch identities and pause request still match. On resume, downstream steps can use those results even after worker cleanup.

At startup Workable compares the saved graph fingerprint with the registered durable workflow. A mismatch on an unfinished run fails it with `workable.workflow.definition_mismatch`. Completed, failed and canceled runs retain their original outcomes and steps until normal retention removes them.

A host checks the persisted parent and dispatch before executing a claimed durable child, including on the first lease. With the built-in SQL Server provider, a batch read during recovery cannot by itself authorize execution. The host checks the current lease and parent again before invoking each initializer or executor. A committed cancellation request or canceled run blocks a new invocation at that check. A later cancellation or handoff can still race with code already authorized. Keep constructors free of business effects and use transactional completion or idempotency for those effects. A peer that started before a run was created can skip an incompatible child without changing the parent. If the parent is still active, a compatible host can claim the child after lease expiry. Once startup has failed the parent for a mismatch, rolling back the registration does not reopen it or run pending children. Their rows can remain in storage. Drain active runs before changing graphs. Application upgrades do not migrate in-flight graphs or reverse external effects.

Non-durable workflows cannot dispatch child work whose effective queue configuration enables durable queueing.

## Workflow Run Status Surfaces

Workable exposes operator-oriented workflow run views that summarize the live state of a workflow and the child workers it launched.

The workflow run list view includes:

- run id and workflow definition name
- workflow run status
- start origin and timestamps
- current top-level step
- outstanding child-worker summary by worker state

The workflow run detail view includes:

- the workflow run summary fields
- the top-level workflow step graph
- nested parallel child step nodes
- child-worker summaries and compact child-worker samples per node

Parallel child step nodes are reconstructed from the workflow definition and the child workers' system-assigned
workflow provenance. That keeps the detail view aligned with the authored workflow shape while still using the
authoritative child worker state at read time.

When a completed child worker has already been purged, the workflow views continue to show its resolved state from the retained child completion receipt. The implicit wait at the end of a workflow uses those receipts too, including after a failed sibling is restarted.

A blocked join shows the children that still need attention. Workers that completed after a sibling blocked the join drop out of the join's child page. A child canceled under `Continue` also drops out of join pages and outstanding counts, including after recovery. Its dispatch still shows it as canceled. A child canceled under `Block` remains on the waiting join. A completed join has an empty child page. Select the dispatch, branch or parallel node to inspect the workers it launched. If a local join blocks, its enclosing branch and parallel nodes show `Blocked` and retain their child summaries.

`currentStepName` and `currentStepStatus` identify the first active top-level workflow node in registration order. A parallel node can remain active while a later join node is also waiting on the same child workers.

### HTTP

The HTTP API exposes workflow run status with:

- `GET /workable/workflow-runs`
- `GET /workable/workflow-runs/{runId}`
- `GET /workable/workflow-runs/{runId}/steps/{stepName}/children`
- `POST /workable/workflows/{workflowName}`
- `POST /workable/workflow-runs/{runId}/actions/start`
- `POST /workable/workflow-runs/{runId}/actions/pause`
- `POST /workable/workflow-runs/{runId}/actions/cancel`

When starting a workflow over HTTP, the request body can include `input` for steps bound with `DispatchWorkFromWorkflowInput(...)`.

```json
{
  "input": {
    "orderId": "order-123"
  },
  "completion": "WaitForCompletion"
}
```

`POST /workable/workflow-runs/{runId}/actions/stop` remains available as a compatibility alias for `pause`.

`GET /workable/workflow-runs` accepts:

- `includeFinal`
- `definitionName`
- `childSampleSize`
- `skip`
- `take`

`GET /workable/workflow-runs/{runId}` accepts:

- `childSampleSize`

`childSampleSize` defaults to `3` and must be between `0` and `25`, inclusive. HTTP rejects values
outside that range with `400 Bad Request`; MCP and SignalR return their normal invalid-request errors.
Workflow-run lists default to `skip=0` and `take=50`; `skip` must be between `0` and `10000`, and
`take` must be between `1` and `100`. The response includes `totalCount`, `skip`, and `take`.
The runtime selects the bounded page from lightweight run state before resolving child snapshots.
List and detail projections retain at most 256 distinct child-worker ids and matching completion receipts per run before building summaries or samples. This keeps one high-fan-out run from making HTTP, MCP, or recurring SignalR view work proportional to its complete child history. Use the paged step-children route when an operator must traverse a larger fan-out.

`GET /workable/workflow-runs/{runId}/steps/{stepName}/children` accepts `skip` from `0` through
`100000` and `take` from `1` through `100`. It returns a paged worker slice for the selected workflow
node, including branch and parallel structure nodes, without snapshotting unrelated steps or receipts.

### MCP

The MCP adapter exposes matching workflow run queries with:

- `workable_query_workflow_runs`
- `workable_get_workflow_run`
- `workable_start_workflow`
- `workable_start_workflow_run`
- `workable_pause_workflow_run`
- `workable_cancel_workflow`

`workable_start_workflow` creates a new run by workflow name. `workable_start_workflow_run` resumes an existing paused or blocked run by run id.

`workable_stop_workflow` remains available as a compatibility alias for `workable_pause_workflow_run`.

### SignalR

The SignalR adapter exposes matching live workflow operator views through `WatchView`:

- `workflow-runs`
- `workflow-run`

`workflow-runs` uses one `workflowRuns` component and accepts:

- `includeFinal`
- `definitionName`
- `childSampleSize`
- `skip`
- `take`

`workflow-run` uses one `workflowRun` component and accepts:

- `runId`
- `childSampleSize`

SignalR workflow options are strict JSON objects. Unknown properties, wrong value types, blank string
values, child sample sizes outside `0` through `25`, and run pages outside the bounds above reject the watch before it consumes a
subscription slot.

These live views refresh when the workflow runtime changes and when child-worker state changes, so operator screens can show the authored workflow graph while still reflecting authoritative child-worker progress.

## Workflow Events

Workflow runs publish raw events through the normal Workable event stream:

- `workflow.started`
- `workflow.resume`
- `workflow.pause`
- `workflow.cancel`
- `workflow.step.updated`
- `workflow.paused`
- `workflow.blocked`
- `workflow.completed`
- `workflow.failed`
- `workflow.canceled`

The event envelope uses the workflow definition name as `WorkDefinitionName`, sets `DefinitionKind` to `Workflow`, carries the stable `WorkflowDefinitionId`, and includes this identifier:

- `workflow-run`

`workflow.step.updated` is useful for graph refresh triggers, and the final events are useful for list refresh, notifications, or audit-style monitoring.
Workflow events are thin workflow-authorized change notifications: they omit child-worker counts and
sanitize raw unhandled-exception text and metadata propagated from child completions. Query the child
worker through its own Read-authorized surface when exact child cardinality or retained failure detail is
required.
