# Execution Engine

The execution engine owns runtime coordination after work is accepted: queue coordination, dispatch, capacity management, durable materialization, worker execution, and automatic retention. The queue acceptance, execution, and handle interaction lifecycle is described in [Work Lifecycle](lifecycle.md).

## Engine Components

```mermaid
flowchart TD
    Queue["WorkQueueService"] --> Ops["WorkerOperations"]
    Ops --> Record["WorkerRecord"]
    Ops --> Persistence["WorkerPersistenceCoordinator"]
    Ops --> Dispatcher["WorkerDispatcher"]
    Ops --> Concurrency["WorkConcurrencyCoordinator"]
    Ops --> Retention["WorkerRetentionScheduler"]
    Ops --> Publisher["WorkerEventPublisher"]
    Persistence --> Acceptance["WorkQueueAcceptanceCoordinator"]
    Persistence --> Durability["WorkQueueDurabilityCoordinator"]
    Acceptance --> Idempotency["WorkIdempotencyCoordinator"]
    Acceptance --> Concurrency
    Acceptance --> Durability
    Durability --> Store["IWorkPersistenceStore"]
    Durability --> Persistence
    Dispatcher --> Strategy["IWorkerExecutionStrategy"]
    Strategy --> Selector["ConfiguredWorkerExecutionStrategy"]
    Selector --> RunOnce["RunOnceWorkerExecutionStrategy"]
    Selector --> RetryBase["RetryCapableWorkerExecutionStrategy"]
    RetryBase --> Retry["TransientRetryWorkerExecutionStrategy"]
    RetryBase --> Recurring["RecurringWorkerExecutionStrategy"]
    RunOnce --> Attempt["WorkerExecutionAttemptRunner"]
    RetryBase --> Attempt
    Attempt --> Invoker["WorkerExecutionInvoker"]
    Attempt --> ExceptionHandler["WorkerExecutionExceptionHandler"]
    ExceptionHandler --> Classifier["WorkExceptionClassifierChain"]
    RunOnce --> Completion["WorkerExecutionCompletionRecorder"]
    RetryBase --> Completion
    RetryBase --> IterationTransitions["WorkerIterationTransitionCoordinator"]
    IterationTransitions --> Publisher
    Recurring --> Publisher
    Invoker --> Initialization["WorkInitializationExecutor"]
    Initialization --> InitScope["Initialization DI Scope"]
    Invoker --> ExecScope["Execution DI Scope"]
    Invoker --> Persistence
    InitScope --> Initializer["IWorkInitializer"]
    ExecScope --> Executor["IWorkExecutor"]
    Strategy --> Publisher
    Completion --> Record
    Completion --> Publisher
    Publisher --> Events["WorkEventStream"]
    Events --> Subscriptions["Active event subscriptions"]
    Retention --> Ops
    Concurrency --> Dispatcher
```

`WorkerOperations` is the in-memory owner of worker records. It coordinates worker creation, dispatch, actions, execution completion, concurrency draining, retention scheduling, persistence synchronization, and event publication.

`WorkerPersistenceCoordinator` is the boundary between in-memory workers and coordination features that may use persistence. It centralizes queue acceptance, local and persistent idempotency, durable queue materialization, durable completion, and final-state cleanup.

`WorkQueueAcceptanceCoordinator` prepares a queue request after configuration has been resolved. It validates idempotency inputs, checks local concurrency when needed, decides whether the request can be accepted in memory, and creates durable queue or persistent idempotency requests when persistent coordination is selected.

`WorkIdempotencyCoordinator` handles local duplicate-subject checks against active worker records. Persistent duplicate checks are performed by the durable persistence path so the reservation can be committed atomically with the persisted Workable row.

`WorkQueueDurabilityCoordinator` owns the persistence store integration for durable queueing and persistence-backed idempotency. It initializes and drains persisted rows, writes durable queue entries, signals local materialization, renews leases for active durable workers, detects lost leases, and runs durable cleanup.

`WorkerPersistenceCoordinator` handles fresh claims on a host that still tracks an interruption from a lost lease. It rejects replacement while the old completion or execution task is still pending. It loads the claimed state, confirms the same interrupted record is still tracked, then replaces it and advances the local worker version. Both ready and retained failed claims use this check.

The coordinator skips incompatible lifecycle records individually before registering workers or tracking leases. If the SQL claim reserved persistent capacity, the coordinator asks the built-in store to return that unused slot. A failed release is logged and the batch continues. The skipped worker remains leased until expiry. For workflow children the built-in SQL Server store groups parent reads during claim processing. A second read checks the parent, dispatch membership, graph, successful receipt and lease before execution. Only invocations already waiting for the same read can share it. Later initializers, retries and restarts need a fresh check. Results that spent the remaining lease time in transit are unusable. Remote children reporting to the same parent from one host serialize receipt updates for that run. Competing hosts still rely on SQL revision and lease checks. See [changing application versions](../guides/configuration/worker-lifecycle.md#changing-application-versions).

`WorkerDispatcher` is the queue-to-execution boundary. It starts accepted workers outside the caller's queue request and caller execution context.

During shutdown, `WorkerOperations` flips the system into a non-accepting state before it interrupts active workers. New queue requests return `WorkQueueStatus.Invalid` with a `workable.system.stopping` message. During normal operation, `WorkerOperations` also checks the system's approximate non-final worker capacity before accepting a new worker. Completed and canceled workers are final, so retained history does not block new queue requests. Shutdown then requests interruption for queued, running, waiting, and retrying workers, stops dispatching, waits for the configured grace period, and force-completes any remaining workers as interrupted in Workable state.

`WorkConcurrencyCoordinator` only participates for workers with concurrency enabled. It owns per-definition managers, so capacity checks and deferred start drains are limited to workers known to that work definition's concurrency manager. Within a definition, capacity can be grouped by definition, subject, or concurrency key.

`WorkerRetentionScheduler` owns automatic purge timing and count-target cleanup for final workers. Final workers are `Completed` and `Canceled`. Scheduled purges and count-retention cleanup both run in batches. Count targets exist at the work definition level and at the system level.

`WorkerEventPublisher` owns canonical worker event names and publication. Queueing, worker actions, execution strategies, and retention all publish worker events through this component.

`WorkEventStream` broadcasts events to matching active subscriptions. Selective subscriptions, including event-type filters, use bounded per-subscription buffers; unfiltered broad `DropOldest` subscriptions can share a bounded source-event cursor log to avoid per-subscriber write fanout. Subscriptions are removed when they are disposed or their reader is canceled.

`ConfiguredWorkerExecutionStrategy` chooses the execution path for each worker. Recurring workers use `RecurringWorkerExecutionStrategy`. Non-recurring workers with transient retry `Count` greater than zero use `TransientRetryWorkerExecutionStrategy`; workers with transient retry disabled use `RunOnceWorkerExecutionStrategy`.

`WorkerExecutionAttemptRunner` owns a single execution attempt. Transient retry is orchestrated by the execution strategy so each retry is a separate worker iteration. `WorkerExecutionInvoker` runs configured initializers through `WorkInitializationExecutor`, then resolves and invokes the executor in a separate execution scope. Initializers and the executor do not share scoped service instances. Each initializer run gets its own scope, and each iteration gets a fresh execution scope.

When durable completion is enabled, executor code calls `IWorkExecutionContext.CompleteDurably(...)` with a developer-owned persistence transaction. `WorkerExecutionInvoker` routes that call through `WorkerPersistenceCoordinator` so Workable final cleanup and the caller's business writes can commit or roll back together.

For a transactional workflow child, the runtime validates each downstream fan-out selector and stages the receipt in that transaction. After execution leaves the transaction scope, `WorkerExecutionAttemptRunner` resolves the persisted outcome before classifying a failure or scheduling a retry. A matching receipt supplies the result. If there is no receipt, the original lease must renew before local processing continues. See [transactional workflow results](../guides/configuration/queue-durability.md#transactional-workflow-results).

`OnceLazy` initialization uses a per-definition gate. The first worker to reach the initializer runs it while competing workers wait; after it succeeds, later workers skip it. Typed initializers cannot use `OnceLazy` because they depend on worker input.

`RetryCapableWorkerExecutionStrategy` owns the shared attempt loop, transient retry decision logic, retry-delay handling, and execution-resource cleanup used by the retry-capable strategies.

`TransientRetryWorkerExecutionStrategy` now specializes only the terminal behavior for non-recurring work after the shared retry-capable attempt loop finishes. Classification runs work-level classifiers first, then system-level classifiers, then app-wide classifiers. Declarative `WorkExecutionResult.Failure` results are not retried.

`RecurringWorkerExecutionStrategy` keeps one worker alive across repeated iterations. It uses the same shared retry-capable attempt loop, then decides whether that iteration should continue recurrence. After a continued iteration, it records the iteration result, moves the worker to `Waiting`, and waits for the recurrence interval or a `Push` action. Failed iterations can continue, stop immediately, or open the recurrence circuit based on recurrence configuration.

A separate five-second timer checks active workflow children in batches of up to 256, independent of lease renewal. This reaches suspended workers, retry waits and retained failures that might otherwise never enter an executor again. An observation can fail or a lifecycle lock can delay cancellation, so the timer does not guarantee a completion deadline. The owner uses the normal cancellation path. Recovery settles compatible unfinished children of a canceled workflow before scheduling starts or timers. Ordinary children check authorization to finish again after successful executor return. This adds a persistence read that concurrent siblings can share with the built-in SQL Server provider.

When a transactional workflow child attempts to publish after a matching parent cancellation, the receipt writer rejects staging. The exception retains its public conflict type so the executor can roll back. If it propagates, the attempt runner recognizes that specific child cancellation before classifying retries. A different dispatch, missing parent, mismatched graph or existing receipt cannot establish cancellation.

`WorkerExecutionCompletionRecorder` owns the shared tail of execution completion. Declarative failures, successful results, cancellation, shutdown interruption, and final exception failures all flow through it to update the worker record, create the completion, and publish the worker event. For run-once and non-recurring retry workers, it publishes the final iteration event before the terminal completion event.

`WorkerIterationTransitionCoordinator` owns the shared worker and iteration start-event publication for the initial execution start, retry iteration restarts, and next recurring iteration starts.

Recurring workers that opt into concurrency hold their concurrency reservation while waiting between iterations. This keeps one recurring worker from releasing and reacquiring capacity on every interval.

## Recurrence

```mermaid
sequenceDiagram
    participant Strategy as RecurringWorkerExecutionStrategy
    participant Attempt as WorkerExecutionAttemptRunner
    participant Invoker as WorkerExecutionInvoker
    participant InitScope as Initialization DI Scope
    participant Init as IWorkInitializer
    participant ExecScope as Execution DI Scope
    participant Exec as IWorkExecutor
    participant Record as WorkerRecord
    participant Events as WorkerEventPublisher

    loop While recurrence continues
        Strategy->>Attempt: Execute iteration
        Attempt->>Invoker: Execute(worker)
        opt Work has initialization
            Invoker->>InitScope: CreateAsyncScope()
            InitScope->>Init: Resolve initializer
            Invoker->>Init: Initialize(context, input, token)
            Init-->>Invoker: WorkExecutionResult
            Invoker->>InitScope: DisposeAsync()
        end
        Invoker->>ExecScope: CreateAsyncScope()
        ExecScope->>Exec: Resolve executor
        Invoker->>Exec: Execute(context, input, token)
        alt Executor returns WorkExecutionResult
            Exec-->>Invoker: WorkExecutionResult
            Invoker->>ExecScope: DisposeAsync()
            Invoker-->>Attempt: Result
            Attempt-->>Strategy: Iteration result
        else Executor throws
            Exec-->>Invoker: Exception
            Invoker->>ExecScope: DisposeAsync()
            Invoker-->>Attempt: Exception failure + classification
            alt Exception is transient and retry budget remains
                Strategy->>Record: CompleteRetryIteration(result, retryDelay)
                Strategy->>Events: worker.iteration.failed
                Strategy->>Events: worker.retrying
                Strategy->>Record: WaitForRecurrenceInterval(retryDelay)
                Strategy->>Record: TryBeginRetryIteration()
                Strategy->>Events: worker.iteration.started
            else Retry loop is exhausted or non-transient
                Attempt-->>Strategy: Failure result
            end
        end

        Strategy->>Record: CompleteRecurringIteration(result, continue)
        alt Continue recurrence
            Strategy->>Events: worker.iteration.completed or worker.iteration.failed
            Strategy->>Events: worker.waiting
            Strategy->>Record: WaitForRecurrenceInterval(recurrence interval)
            Strategy->>Record: TryBeginNextRecurringIteration()
            Strategy->>Events: worker.iteration.started
        else Stop recurrence
            opt Circuit breaker opens
                Strategy->>Events: worker.recurrence.circuit_opened
            end
            Strategy->>Events: worker.completed or worker.failed
        end
    end
```

`Push` signals either the recurrence wait or the retry-delay wait and lets the execution strategy begin the next iteration immediately. `Pause` and `Cancel` also signal those waits so control actions do not wait for the timer to expire.

The first dispatch into active execution still raises `worker.started` as part of `WorkerOperations.Start(...)`. The recurrence strategy raises `worker.iteration.started` for each retry restart and for each later recurring iteration start so iteration timelines stay precise without overloading `worker.started`.

## Concurrency Drain

```mermaid
sequenceDiagram
    participant Acceptance as WorkQueueAcceptanceCoordinator
    participant Ops as WorkerOperations
    participant Coordinator as WorkConcurrencyCoordinator
    participant Manager as WorkDefinitionConcurrencyManager
    participant Dispatcher as WorkerDispatcher
    participant Record as WorkerRecord

    Acceptance->>Coordinator: QueueWorker(definition, input, configuration)
    Coordinator->>Manager: Reserve capacity for configured group or defer
    Manager-->>Coordinator: Reserved, Deferred, or Rejected
    Coordinator-->>Acceptance: Queue reservation

    alt Reserved
        Ops->>Dispatcher: Schedule(worker)
    else Deferred
        Manager->>Record: Mark deferred start
        Manager->>Manager: Enqueue worker id in deferred starts
    else Rejected
        Acceptance-->>Ops: Reject queue request
    end

    Note over Ops,Manager: Later, capacity may open after completion, cancel, purge, or reconfiguration
    Ops->>Coordinator: ReserveDeferredStarts(definition)
    Coordinator->>Manager: Drain deferred queue
    Manager-->>Coordinator: Workers reserved for start
    Coordinator-->>Ops: Workers to schedule
    Ops->>Dispatcher: Schedule(each worker)
```

The concurrency manager does not scan all system workers. Each `WorkDefinitionConcurrencyManager` tracks only the workers that belong to its work definition and participate in concurrency. Deferred draining checks the manager's deferred queue and reserves workers whose configured group has capacity, so a blocked subject or concurrency key does not prevent an unrelated group from starting. The same per-definition manager is also used when persisted workers are materialized back into memory.

## Retention

```mermaid
sequenceDiagram
    participant Ops as WorkerOperations
    participant Record as WorkerRecord
    participant Retention as WorkerRetentionScheduler
    participant Publisher as WorkerEventPublisher

    Ops->>Record: Action or execution completion
    Ops->>Ops: Detect final worker
    Ops->>Retention: Schedule(worker)
    par Time-based purge
        Retention->>Retention: Wait until due purge batch is ready
        Retention->>Ops: PurgeFinalWorkersForRetention(worker ids, definition?)
    and Count-based retention
        Retention->>Retention: Detect definition or system count overflow
        Retention->>Ops: PurgeFinalWorkersForRetention(oldest worker ids, definition?)
    end
    Ops->>Ops: Re-check each worker is still tracked and final
    Ops->>Publisher: worker.purge
```

Retention re-checks each worker before purging. If a scheduled worker was already purged or is no longer final, that entry is ignored. Count-based retention runs in the background and purges the oldest final workers when a definition or the system is above its `MaximumFinalWorkers` target. Purge events are published in batches grouped by work definition when possible.

System-stop cancellation flows through the same accepted worker change path. If a queued or paused worker becomes `Canceled` during stop, retention scheduling is still applied.
