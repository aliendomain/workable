# Work Observability

The [durable worker lifecycle](../guides/configuration/worker-lifecycle.md) adds restored and suspended worker events, per-decision action events and the `workable.worker.lifecycle.changes` counter. The `operation=retrying_save` series counts verification attempts after lifecycle writes or their verification reads fail. Sustained increases can indicate a storage outage. Exclude this series when counting successful changes. Use the audit API for retained decisions.

## Intent

Workable events provide a live, low-cost view of worker activity. They are intended for notification, filtering, timelines, operational tools, diagnostics, and consumers that need low-level `WorkEvent` envelopes. They are not intended to replace detail queries or to be the default state-refresh path for UIs.

Each `IWorkSystem` exposes an event stream:

```csharp
IWorkEventStream events = workSystem.Events;
```

The stream is subscription based. A subscription receives events published after the subscription is created. Events are not replayed to later subscriptions.

The intended usage pattern is:

1. subscribe
2. react to lightweight events
3. query detail when the consumer actually needs heavier state

That keeps the event stream cheap while still letting richer UIs stay accurate.

## Raw Events And State Changes

Use raw events when the consumer needs the event envelope, payload, event type, or exact sequence of worker activity. Good fits include event viewers, diagnostic tools, log-style timelines, and low-level integrations.

Use `IWorkChangeStream` when the consumer only needs to know that state changed and should be queried again. Each `IWorkSystem` exposes it through `workSystem.Changes`, and authorized sessions expose the caller-scoped equivalent through `session.Changes`. The change stream publishes compact keys such as worker, definition, subject, concurrency, identifier, originating actor, diagnostics, and system changes. Worker-derived keys retain their producing definition scope internally, so a session with partial Read access receives no identifiers or invalidation signals from hidden definitions. Repeated changes for the same key coalesce while a reader is behind, which makes it the preferred primitive for UI refresh, worker overview updates, and view invalidation.

SignalR follows the same split: `WatchMyWorkers`, `WatchWorkers`, `WatchWorkerOverview`, and generic view subscriptions use change-stream semantics, while `WatchEvents` is the raw-event surface for diagnostics and low-level consumers. Prefer `WatchMyWorkers` for the authenticated user's live collection, `WatchWorkers` for an operator-selected actor, and `WatchView` for advanced component and workflow views.

Iteration status streams are a third, deliberately separate surface. Use them for ordered application-defined progress that must be retained before a subscriber arrives and replayed by sequence after reconnect, such as assistant text deltas. See [Iteration Status Streams](../guides/iteration-status-streams.md).

## Subscription Contract

`Subscribe(...)` returns an `IWorkEventSubscription`. The subscription itself is just the owner of the stream registration. `Read(...)` is what produces the async event sequence:

```csharp
await using var subscription = workSystem.Events.Subscribe();
await using var reader = subscription.Read(cancellationToken).GetAsyncEnumerator();
```

Important semantics:

- the subscription starts receiving only future events
- each subscription has bounded delivery; unfiltered broad `DropOldest` subscriptions may share a source-event cursor log
- canceling the read loop ends event reads; disposing the reader or subscription removes the subscription
- disposing the subscription removes the subscription
- one slow subscriber does not block other subscribers

This is a live notification stream, not a replay log or durable event store.

## Event Shape

Each `WorkEvent` identifies where the event came from and what happened.

```csharp
public sealed record WorkEvent(
    DateTimeOffset OccurredAt,
    WorkSystemId WorkSystemId,
    string? WorkSystemName,
    WorkerId? WorkerId,
    WorkDefinitionId? WorkDefinitionId,
    string? WorkDefinitionName,
    WorkSubjectId? SubjectId,
    WorkConcurrencyKey? ConcurrencyKey,
    IReadOnlySet<WorkIdentifier> Identifiers,
    string EventType,
    JsonElement? Data,
    WorkEventDefinitionKind DefinitionKind = WorkEventDefinitionKind.Work,
    WorkflowDefinitionId? WorkflowDefinitionId = null);
```

The envelope is stable and filterable. It carries the system id, optional system name, worker, typed definition namespace, the corresponding stable work or workflow definition id, definition name, subject, concurrency key, identifiers, event type, and selective event data. Work and workflow definitions may share a name; `DefinitionKind` and the typed definition ids keep their identities and authorization scopes separate.

Event data is selective and bounded. Worker lifecycle events include a worker summary and lightweight `keys` when keys are available, plus targeted enrichments for realtime consumers such as retained summary counts, latest iteration data, and structured log details. They still do not include worker input, full worker messages, full logs, full iteration history, or full worker detail. Query worker detail when a consumer needs those heavier fields.

`worker.purge` is even smaller. It carries only the purge timestamp and purged worker ids; it does not include a worker summary or keys.

## Event Types

The current worker event types are:

- `worker.queued`: a worker was accepted into the system.
- `worker.start`: a start action was applied to a worker.
- `worker.started`: the worker entered active execution for the first time, either because automatic start dispatched it or because an accepted start action resumed it.
- `worker.pause`: a pause action was applied to a worker.
- `worker.paused`: execution completion resolved into the paused state.
- `worker.cancel`: a cancel action was applied to a worker.
- `worker.canceled`: execution completion resolved into the canceled state.
- `worker.completed`: execution completion resolved successfully.
- `worker.failed`: execution completion resolved as failed.
- `worker.interrupted`: execution completion resolved as interrupted, such as shutdown or lease loss.
- `worker.waiting`: a recurring worker finished an iteration and is waiting for its next recurrence interval.
- `worker.retrying`: a transient exception failure moved the worker into retry delay.
- `worker.iteration.started`: an iteration began. This includes the first execution attempt, retry iterations, and recurring next iterations.
- `worker.iteration.completed`: an iteration finished successfully.
- `worker.iteration.failed`: an iteration finished as failed.
- `worker.recurrence.circuit_opened`: recurring execution stopped because the recurrence circuit breaker opened.
- `worker.log`: a worker log entry was captured.
- `worker.push`: a push action was applied to a waiting or retrying worker.
- `worker.purge`: one or more final workers were removed from retention tracking and memory.
- `worker.reconfigured`: a worker reconfiguration request was accepted.

Action events such as `worker.cancel`, `worker.pause`, and `worker.push` describe the immediate action outcome. Completion events such as `worker.completed`, `worker.failed`, `worker.paused`, `worker.interrupted`, and `worker.canceled` describe the lifecycle result. Shutdown interruption publishes `worker.interrupted`; explicit API cancellation publishes the cancel action event and then the canceled completion event.

Workflow runs also publish event types through the same event stream:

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

`workflow.resume` is published for explicit starts of paused or blocked runs and for automatic resumes. A single branch becoming ready can trigger a resume. The run can block again if a sibling still needs attention.

Workflow events keep `WorkDefinitionName` equal to the workflow definition name, set `DefinitionKind` to `Workflow`, carry `WorkflowDefinitionId`, and use the system-reserved `workflow-run` identifier so event consumers can filter one workflow run without introducing a separate transport. Ordinary workers cannot claim this identifier. Step events carry the step name in their event payload.

## Payloads

`Data` uses camel-case JSON property names. Enum values are strings. Null properties are omitted.

Most worker events share a common base worker payload and then add a few event-specific fields when needed. The payload families below document the base shape once, then show only the JSON fields each event family adds or changes.

### Base Worker Payload

Used by all non-purge worker payload families as the `worker` block.

Shape:

```json
{
  "worker": {
    "id": { "value": "00000000-0000-0000-0000-000000000000" },
    "revision": 1,
    "stateSequence": 1,
    "definitionId": { "value": "00000000-0000-0000-0000-000000000000" },
    "definitionName": "email.welcome.send",
    "definitionCategory": "Email",
    "subjectId": { "type": "user", "value": "user-123" },
    "concurrencyKey": { "type": "tenant", "value": "tenant-456" },
    "identifiers": [
      { "type": "order", "value": "order-789" }
    ],
    "state": "Running",
    "createdAt": "2026-05-17T12:00:00Z",
    "stateChangedAt": "2026-05-17T12:00:01Z",
    "updatedAt": "2026-05-17T12:00:01Z",
    "version": {
      "workerId": { "value": "00000000-0000-0000-0000-000000000000" },
      "revision": 1
    },
    "configDifferenceCount": 0,
    "logSummary": {
      "total": 1,
      "critical": 0,
      "error": 1,
      "errors": 1,
      "warning": 0,
      "warnings": 0,
      "information": 0,
      "debug": 0,
      "trace": 0
    },
    "timelineSummary": {
      "total": 2,
      "userActionCount": 0,
      "systemEventCount": 1,
      "failureCount": 1
    },
    "queueDuration": "00:00:01",
    "totalExecutionDuration": "00:00:00"
  },
  "keys": [
    { "kind": "Subject", "type": "user", "value": "user-123" },
    { "kind": "ConcurrencyKey", "type": "tenant", "value": "tenant-456" },
    { "kind": "Identifier", "type": "order", "value": "order-789" }
  ]
}
```

Notes:

- `queueDuration` is included after the worker has started at least once. It is omitted for work that is still queued and has never begun execution.
- `nextRunAt` is included when the worker already has a scheduled future run. In practice that means recurring work in the `Waiting` state and transient-retry work in the `Retrying` state.
- `retryAttempt` is included when the worker is currently retrying or executing a retry attempt.
- `interruptionReason` is included when the worker is in the `Interrupted` state.
- `configDifferenceCount` is the worker-level count of effective configuration differences from the current definition defaults.
- `logSummary` is the retained worker-level aggregate across known retained iteration logs.
- `timelineSummary` is the retained worker-level aggregate across the worker overview timeline model.
- Every payload family below includes this full base worker payload unless noted otherwise.

### Event Origin Payload

Used by events that represent a caller request rather than a passive state transition.

Shape:

```json
{
  "origin": {
    "channel": "HttpApi",
    "actor": {
      "id": "user-123",
      "name": "Greya",
      "email": "greya@example.test"
    },
    "description": "Retry welcome email after support verified the corrected address.",
    "url": "/workable/work/email.welcome.send"
  }
}
```

Notes:

- `actor` is omitted when the origin does not carry caller identity.
- `description` and `url` are included only when the source request supplied them.
- Built-in HTTP and MCP transports can supply `description` through their request payloads or tool arguments, but Workable does not fabricate one automatically.

### Queue Payload

Used by:

- `worker.queued`

Includes the base worker payload plus:

```json
{
  "origin": { "...": "same as Event Origin Payload" }
}
```

Notes:

- `worker.queued` always includes `origin`.
- `origin.actor` is included only when the queue request carried caller identity.

### Start Payload

Used by:

- `worker.started`

Includes the base worker payload plus:

```json
{
  "iteration": {
    "sequence": 1,
    "startedAt": "2026-05-17T12:00:00Z",
    "completedAt": "2026-05-17T12:00:00Z",
    "executionDuration": "00:00:00",
    "status": "Executing",
    "attemptCount": 1
  }
}
```

Notes:

- `worker.started` includes the latest in-flight iteration snapshot for the execution attempt that just began.
- `completedAt` and `executionDuration` reflect the observed state when the event payload was built.
- `output` and `failure` are omitted because the iteration has not settled yet.

### Log Payload

Used by:

- `worker.log`

Includes the base worker payload plus:

```json
{
  "iteration": {
    "sequence": 1,
    "startedAt": "2026-05-17T12:00:00Z",
    "completedAt": "2026-05-17T12:00:00Z",
    "executionDuration": "00:00:00",
    "status": "Executing",
    "attemptCount": 1
  },
  "log": {
    "id": "1dcf3f2ef3e74e6b92dbe56f3679d8cc",
    "ordinal": 1,
    "category": "MyApp.Workers.EmailWelcomeSend",
    "level": "Error",
    "eventId": {
      "id": 42,
      "name": "email_sent"
    },
    "message": "SMTP connection failed while sending the welcome email.",
    "exceptionType": "System.InvalidOperationException",
    "exceptionMessage": "SMTP connection failed."
  }
}
```

Notes:

- `OccurredAt` on the event envelope is the captured log timestamp.
- The event payload includes the core captured log fields.
- `log.id` is a stable retained log entry id suitable for client-side identity and de-duplication.
- The `iteration` block identifies the in-flight iteration that captured the log entry.
- `exceptionType` and `exceptionMessage` are present only when the captured log included an exception.
- Retained iteration logs on `WorkerSnapshot.Iterations[*].Logs` carry the same structured log entry fields as the event payload.

### Action Payload

Used by:

- `worker.start`
- `worker.pause`
- `worker.cancel`
- `worker.push`

Includes the base worker payload plus:

```json
{
  "origin": { "...": "same as Event Origin Payload" },
  "action": "Cancel",
  "actionStatus": "Accepted"
}
```

Notes:

- `action` is the action that was applied.
- `actionStatus` is the immediate action outcome, such as `Accepted`, `Conflict`, or `Invalid`.

### Completion Payload

Used by:

- `worker.completed`
- `worker.failed`
- `worker.paused`
- `worker.interrupted`
- `worker.canceled`

Includes the base worker payload plus:

```json
{
  "completionStatus": "Completed",
  "iteration": {
    "sequence": 1,
    "startedAt": "2026-05-17T12:00:00Z",
    "completedAt": "2026-05-17T12:00:01Z",
    "executionDuration": "00:00:01",
    "status": "Completed",
    "attemptCount": 1,
    "output": {
      "json": "{\"done\":true}",
      "contentType": "application/json"
    }
  }
}
```

Notes:

- Completion lifecycle events now include the latest retained iteration snapshot.
- `worker.failed`, `worker.paused`, `worker.interrupted`, and `worker.canceled` follow the same shape, with `iteration.failure` and `iteration.output` present when they are relevant to the retained latest iteration.

### Waiting Payload

Used by:

- `worker.waiting`

Includes the base worker payload plus:

```json
{
  "recurrenceInterval": "00:00:04",
  "iteration": {
    "sequence": 1,
    "startedAt": "2026-05-17T12:00:00Z",
    "completedAt": "2026-05-17T12:00:01Z",
    "executionDuration": "00:00:01",
    "status": "Completed",
    "attemptCount": 1
  }
}
```

Notes:

- `worker.waiting` includes the latest retained iteration snapshot so consumers can correlate the wait with the iteration that just settled.
- `iteration.output` is included when the retained iteration produced output.

### Retrying Payload

Used by:

- `worker.retrying`

Includes the base worker payload plus:

```json
{
  "retryDelay": "00:00:00.8000000",
  "iteration": {
    "sequence": 1,
    "startedAt": "2026-05-17T12:00:00Z",
    "completedAt": "2026-05-17T12:00:01Z",
    "executionDuration": "00:00:01",
    "status": "Failed",
    "attemptCount": 2,
    "failure": {
      "kind": "Failure",
      "message": "Retry me once.",
      "code": "events.retrying.transient",
      "declaredByWork": true
    }
  }
}
```

Notes:

- `worker.retrying` includes the failed iteration snapshot that caused the retry delay.
- `iteration.failure` is included when the retained failed iteration resolved a structured failure.
- `iteration.output` is included only when the failed iteration retained output.

### Iteration Start Payload

Used by:

- `worker.iteration.started`

Includes the base worker payload plus:

```json
{
  "iteration": {
    "sequence": 1,
    "startedAt": "2026-05-17T12:00:00Z",
    "completedAt": "2026-05-17T12:00:00Z",
    "executionDuration": "00:00:00",
    "status": "Executing",
    "attemptCount": 1
  }
}
```

Notes:

- This payload uses the current in-flight iteration snapshot rather than a retained completed iteration.
- `completedAt` and `executionDuration` reflect the observed in-flight state when the payload was built.
- Iteration-heavy fields such as `output`, `failure`, `messages`, and `logs` are still omitted from the start payload.

### Iteration Completion Payload

Used by:

- `worker.iteration.completed`
- `worker.iteration.failed`

Includes the base worker payload plus:

```json
{
  "completionStatus": "Completed",
  "iteration": {
    "sequence": 1,
    "startedAt": "2026-05-17T12:00:00Z",
    "completedAt": "2026-05-17T12:00:01Z",
    "executionDuration": "00:00:01",
    "status": "Completed",
    "attemptCount": 1,
    "output": {
      "json": "{\"done\":true}",
      "contentType": "application/json"
    }
  }
}
```

Notes:

- `worker.iteration.completed` includes retained output when the completed iteration produced output.
- `worker.iteration.failed` includes `iteration.failure` and may also include `iteration.output` when the failed iteration retained output.

### Recurrence Circuit Payload

Used by:

- `worker.recurrence.circuit_opened`

Includes the base worker payload plus:

```json
{
  "iteration": {
    "sequence": 3,
    "startedAt": "2026-05-17T12:10:00Z",
    "completedAt": "2026-05-17T12:10:01Z",
    "executionDuration": "00:00:01",
    "status": "Failed",
    "attemptCount": 3
  }
}
```

Notes:

- This event includes the latest retained iteration snapshot, but it does not add `completionStatus`.

### Reconfiguration Payload

Used by:

- `worker.reconfigured`

Includes the base worker payload plus:

```json
{
  "origin": { "...": "same as Event Origin Payload" },
  "reconfigurationStatus": "Accepted",
  "reconfiguration": {
    "recurrence": {
      "isEnabled": false
    }
  }
}
```

Notes:

- `reconfiguration` contains the accepted change request shape, with only the supplied fields present.

### Purge Payload

Used by:

- `worker.purge`

Shape:

```json
{
  "purgedAt": "2026-05-17T12:00:00Z",
  "workerIds": [
    { "value": "00000000-0000-0000-0000-000000000000" }
  ],
  "origin": { "...": "same as Event Origin Payload" }
}
```

Notes:

- `worker.purge` is the only current event type that does not use the base worker payload.
- `origin` is included only for explicit non-system-user purge requests. Retention and other system-driven purge events omit it.

When a consumer knows the event payload shape, `WorkEvent.DeserializeData<T>()` can deserialize the `Data` field directly:

```csharp
MyCompletedEventData? data = completed.DeserializeData<MyCompletedEventData>();
```

That is a convenience for event consumers that want typed payload access while still working against the stable `WorkEvent` envelope.

## Filtering

Use `WorkEventFilter` to subscribe only to events the caller can use.

```csharp
await using var subscription = workSystem.Events.Subscribe(
    new WorkEventFilter(
        DefinitionNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sendWelcomeEmail.Name },
        Keys: new HashSet<WorkEventKeyFilter>
        {
            new(WorkKeyKind.Identifier, "order", "order-789")
        },
        EventTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "worker.completed",
            "worker.failed"
        }));
```

Filters can match:

- one worker id
- one definition name or a set of definition names
- one subject id
- one concurrency key
- one identifier
- a set of key filters
- one event type or a set of event types

Key filters can target a specific key kind (`Subject`, `ConcurrencyKey`, or `Identifier`) or omit the kind to match any key with the same type and value.

For subscriptions with a selective routing anchor, such as a worker id, definition name, subject, concurrency key, identifier, key filter, or event type, filters are applied before events enter the subscription buffer. For lazy-published events on those routed paths, Workable checks cheap metadata before constructing the event body, so filtered-out events do not pay the JSON payload cost.

Unfiltered broad `DropOldest` subscriptions read from a shared source-event cursor log. Those subscriptions apply their filter while the reader advances through the log, so they avoid per-subscriber write fanout but still require the event envelope to be materialized once for the shared log.

## Buffering

Each subscription has bounded delivery. The default overflow behavior is `DropOldest`. Selectively routed subscriptions default to a capacity of `256`; default unfiltered broad `DropOldest` subscriptions use a larger source-event cursor capacity of `8192`. If you pass `WorkEventSubscriptionOptions` explicitly, the supplied capacity is respected.

For selectively routed subscriptions, capacity is the per-subscription event buffer. For shared cursor-log subscriptions, capacity is the retained source-event window the reader can fall behind before older source events are skipped.

```csharp
await using var subscription = workSystem.Events.Subscribe(
    options: new WorkEventSubscriptionOptions(
        Capacity: 512,
        OverflowBehavior: WorkEventOverflowBehavior.DropOldest));
```

Overflow behavior options are:

- `DropOldest`: keep newer events when the reader falls behind.
- `DropNewest`: preserve older buffered events when the reader falls behind.
- `DropWrite`: reject the incoming event when the buffer is full.

For lazy-published events, a full `DropWrite` subscription can be skipped before the event body is constructed. This is useful for lossy diagnostic subscribers that should not add materialization cost to the worker lifecycle when they fall behind.

One slow subscriber does not block other subscribers.

Choose overflow mode based on what the subscriber values:

- `DropOldest` for dashboards and live operator screens that care more about "current enough" than perfect history
- `DropNewest` for consumers that would rather preserve earlier context while they catch up
- `DropWrite` for lossy subscribers that should never push extra event materialization cost back onto worker execution

## Reading Events

Create the subscription before the event you want to observe.

```csharp
await using var subscription = workSystem.Events.Subscribe(
    new WorkEventFilter(
        DefinitionName: sendWelcomeEmail.Name,
        EventType: "worker.completed"));

await using var reader = subscription.Read(cancellationToken).GetAsyncEnumerator();

await workSystem.Queue.Enqueue("email.welcome.send", cancellationToken: cancellationToken);

if (await reader.MoveNextAsync())
{
    WorkEvent completed = reader.Current;
}
```

Dispose the reader, dispose the subscription, or dispose the system to remove the subscription. Canceling a read loop typically leads to reader disposal in normal `await foreach` or `await using` patterns.

## Common Consumer Pattern

Most realtime consumers work best with a two-step pattern:

- use events to know that something changed
- use queries to fetch the exact current detail the UI or tool wants to show

For example, a dashboard can subscribe to `worker.completed`, `worker.failed`, and `worker.reconfigured`, then refresh `SystemWorkerCounts`, `SystemFailedWorkers`, or one `WorkerSnapshot` on demand. That is usually better than trying to treat the event payload itself as the system of record.

## Ownership Rules

- Events are delivered only to subscriptions active at publish time.
- Subscriptions are independent.
- A subscription belongs to the system that created it.
- Disposing a subscription completes its reader.
- Disposing the reader or subscription removes the subscription.
- Detail UIs should treat events as change notifications and query detail when they need full input, output, messages, logs, action history, iterations, or profile data.
- Workflow events omit child-worker cardinalities and sanitize raw child exception details so workflow Read does not bypass the child definition's Read boundary.
