using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using System.Threading.Channels;

namespace Workable.Tests.Modeling;

internal sealed record ModelFailure(int Step, Command Command, WorkerModel Expected, string Check, Exception Error)
{
    public bool Matches(ModelFailure other) =>
        this.Check == other.Check && this.Command == other.Command && this.Expected.State == other.Expected.State &&
        this.Error.GetType() == other.Error.GetType();
}

internal sealed class WorkerModelRunner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private IWorkerHandle? handle;
    private Task<WorkCompletion> waiting = null!;
    private Attempt? attempt;
    private readonly ModelClock clock = new();
    private IWorkEventSubscriptionDiagnostics? circuits;
    private int calls;
    private string check = "initialization";

    public static async Task<ModelFailure?> Replay(Command[] commands)
    {
        var run = new WorkerModelRunner();
        await using var services = new ServiceCollection()
            .AddWorkableSystem(builder =>
            {
                builder.AddWork(WorkDefinition.Create("manual"), run.Execute, config => config.DoNotStart());
                builder.AddWork(WorkDefinition.Create("automatic"), run.Execute);
                builder.AddWork(WorkDefinition.Create("recurring"), run.Execute,
                    config => config.UseTransientRetry(RetryPolicy(3)).UseRecurrence(Recurrence(10)));
                builder.AddWork(WorkDefinition.Create("retry-only"), run.Execute,
                    config => config.UseTransientRetry(RetryPolicy(3)));
            }).BuildServiceProvider();
        await using var system = services.GetRequiredService<IWorkSystemRegistry>().Default;
        Assert.IsType<InMemoryWorkSystem>(system).WorkerOperations.DeadlineClock = run.clock;
        await system.Start();
        await using var events = system.Events.Subscribe(new WorkEventFilter(EventType: "worker.recurrence.circuit_opened"));
        run.circuits = Assert.IsAssignableFrom<IWorkEventSubscriptionDiagnostics>(events);
        await using var retries = system.Events.Subscribe(new WorkEventFilter(EventType: "worker.retrying"));
        await using var waits = system.Events.Subscribe(new WorkEventFilter(EventType: "worker.waiting"));
        var retryEvents = Assert.IsAssignableFrom<IWorkEventSubscriptionDiagnostics>(retries);
        var waitEvents = Assert.IsAssignableFrom<IWorkEventSubscriptionDiagnostics>(waits);
        var model = new WorkerModel();
        try
        {
            for (var i = 0; i < commands.Length; i++)
            {
                var (next, status) = model.Step(commands[i]);
                try
                {
                    var cleanup = model.CleaningUp && !next.Pending;
                    var retryCount = cleanup ? retryEvents.GetDiagnosticsSnapshot().AcceptedEventCount : 0;
                    var waitCount = cleanup ? waitEvents.GetDiagnosticsSnapshot().AcceptedEventCount : 0;
                    await run.Apply(system, commands[i], model, next, status);
                    if (cleanup)
                    {
                        run.check = "retry after operator control";
                        Assert.Equal(retryCount, retryEvents.GetDiagnosticsSnapshot().AcceptedEventCount);
                        run.check = "recurrence after operator control";
                        Assert.Equal(waitCount, waitEvents.GetDiagnosticsSnapshot().AcceptedEventCount);
                    }
                }
                catch (Exception error) when (WorkerLifecycleExceptions.IsNonCritical(error))
                {
                    return new ModelFailure(i, commands[i], next, run.check, error);
                }
                model = next;
            }
            return null;
        }
        finally
        {
            run.attempt?.Result.TrySetResult(WorkExecutionResult.Success());
        }
    }

    private async Task Apply(IWorkSystem system, Command command, WorkerModel before, WorkerModel expected,
        WorkActionStatus? expectedStatus)
    {
        if (expected.Calls > before.Calls)
        {
            this.attempt = new Attempt();
        }

        if (command is Command.QueueAutomatic or Command.QueueManual or Command.QueueRecurring or Command.QueueRetryOnly)
        {
            this.check = "enqueue";
            var previousId = this.handle?.WorkerId;
            var name = command switch
            {
                Command.QueueManual => "manual",
                Command.QueueRecurring => "recurring",
                Command.QueueRetryOnly => "retry-only",
                _ => "automatic",
            };
            this.handle = await system.Queue.Enqueue(name).WaitAsync(Timeout);
            Assert.True(this.handle.QueueOutcome.IsAccepted);
            Assert.NotNull(this.handle.WorkerId);
            Assert.NotEqual(previousId, this.handle.WorkerId);
            this.waiting = this.handle.WaitForCompletion();
        }
        else if (command is Command.AdvanceOne or Command.ReachDeadline or Command.PassDeadline)
        {
            this.check = "advance clock";
            this.clock.Advance(TimeSpan.FromSeconds(expected.Now - before.Now));
        }
        else if (command is Command.ChangeBudget or Command.ChangeInterval or Command.DisableRecurrence or Command.StaleReconfigure)
        {
            this.check = "reconfiguration";
            var version = new WorkerVersion(this.Id, before.Revision - (command == Command.StaleReconfigure ? 1 : 0));
            var changes = command switch
            {
                Command.ChangeInterval => new WorkerReconfiguration(Recurrence: Recurrence(before.Interval == 10 ? 6 : 10)),
                Command.ChangeBudget => new WorkerReconfiguration(TransientRetry: RetryPolicy(before.Budget == 3 ? 0 : 3)),
                _ => new WorkerReconfiguration(Recurrence: WorkRecurrenceConfiguration.Disabled),
            };
            var result = await system.Workers.Reconfigure(version, changes).WaitAsync(Timeout);
            Assert.Equal(expectedStatus, result.Status);
            Assert.Equal(this.Id, result.WorkerId);
            Assert.Equal(expected.Revision, result.Worker?.Revision);
        }
        else if (expectedStatus.HasValue)
        {
            this.check = "action status";
            var action = command switch
            {
                Command.Start or Command.StaleStart => WorkAction.Start,
                Command.Cancel or Command.StaleCancel => WorkAction.Cancel,
                Command.Pause => WorkAction.Pause,
                Command.Push => WorkAction.Push,
                Command.Purge => WorkAction.Purge,
                _ => throw new ArgumentOutOfRangeException(nameof(command)),
            };
            var stale = command is Command.StaleCancel or Command.StaleStart;
            var version = new WorkerVersion(this.Id, before.Revision - (stale ? 1 : 0));
            var result = await system.Workers.Execute(version, action).WaitAsync(Timeout);
            Assert.Equal(action, result.Action);
            Assert.Equal(this.Id, result.WorkerId);
            Assert.Equal(expectedStatus.Value, result.Status);
            this.check = "action snapshot";
            var immediate = command == Command.Push && result.IsAccepted
                ? expected with { State = WorkerState.Queued, Sequence = before.Sequence + 1 }
                : expected.Purged && !before.Purged ? expected with { State = before.State } : expected;
            this.Compare(result.Worker, immediate);
            if (command == Command.Start && result.IsAccepted && before.State != WorkerState.Queued)
            {
                // A manual worker's original queue waiter must survive its first Start.
                // Only a restart after a settled attempt needs a fresh wait.
                this.waiting = this.CurrentHandle.WaitForCompletion();
            }
        }
        else
        {
            this.check = "executor release";
            var active = this.attempt!;
            if (command == Command.ObserveCancellation)
            {
                Assert.True(active.Result.TrySetCanceled(active.Token));
            }
            else
            {
                if (command == Command.Transient)
                {
                    active.Context.Fail("model.transient", "Retry requested.", transient: true);
                }
                Assert.True(active.Result.TrySetResult(command == Command.Fail
                    ? WorkExecutionResult.Failure([WorkMessage.Error("model.failure", "Expected test failure.")])
                    : WorkExecutionResult.Success()));
            }
        }

        if (expected.Delayed && !before.Delayed)
        {
            this.check = "deadline registration";
            var armed = this.clock.Armed.Reader.ReadAsync().AsTask();
            await Task.WhenAny(armed, this.waiting).WaitAsync(Timeout);
            Assert.True(armed.IsCompletedSuccessfully, "Worker finished instead of arming a deadline.");
            Assert.Equal(TimeSpan.FromSeconds(expected.Due!.Value - expected.Now), await armed);
        }
        if (expected.Executing)
        {
            this.check = "executor identity and cancellation";
            Assert.Equal(this.Id, await this.attempt!.Entered.Task.WaitAsync(Timeout));
            Assert.Equal(expected.CleaningUp, this.attempt.Token.IsCancellationRequested);
        }
        if (expected.Pending)
        {
            this.check = "pending completion";
            Assert.False(this.waiting.IsCompleted);
        }
        else if (before.Pending)
        {
            this.check = "completion";
            var completion = await this.waiting.WaitAsync(Timeout);
            Assert.Equal(expected.State switch
            {
                WorkerState.Completed => WorkCompletionStatus.Completed,
                WorkerState.Failed => WorkCompletionStatus.Failed,
                WorkerState.Paused => WorkCompletionStatus.Paused,
                WorkerState.Canceled => WorkCompletionStatus.Canceled,
                _ => throw new InvalidOperationException(),
            }, completion.Status);
            this.Compare(completion.Worker, expected);
            this.attempt = null;
        }

        this.check = "queried worker";
        var snapshot = await system.Query.Worker(this.Id).WaitAsync(Timeout);
        this.Compare(snapshot, expected);
        if (expected.Timed)
        {
            this.CompareTiming(snapshot, expected);
        }
        this.check = "execution count";
        Assert.Equal(expected.Calls, Volatile.Read(ref this.calls));
    }

    private IWorkerHandle CurrentHandle => this.handle
        ?? throw new InvalidOperationException("The model must enqueue a worker before issuing a worker command.");

    private WorkerId Id => this.CurrentHandle.WorkerId
        ?? throw new InvalidOperationException("The accepted model worker has no ID.");

    private void Compare(WorkerSnapshot? actual, WorkerModel expected)
    {
        if (expected.State is null)
        {
            Assert.Null(actual);
            return;
        }
        Assert.NotNull(actual);
        Assert.Equal(this.Id, actual.Id);
        Assert.Equal(expected.State.Value, actual.State);
        Assert.Equal(expected.Revision, actual.Revision);
        Assert.Equal(expected.Sequence, actual.StateSequence);
        Assert.Equal(expected.Final, actual.IsFinal);
    }

    private void CompareTiming(WorkerSnapshot? snapshot, WorkerModel expected)
    {
        this.check = "circuit events";
        Assert.Equal(expected.CircuitEvents, this.circuits!.GetDiagnosticsSnapshot().AcceptedEventCount);
        if (snapshot is null)
        {
            return;
        }
        this.check = "next deadline";
        Assert.Equal(expected.Due is int due ? ModelClock.Epoch.AddSeconds(due) : (DateTimeOffset?)null, snapshot.NextRunAt);
        this.check = "effective configuration";
        Assert.Equal(expected.Budget, snapshot.Configuration.TransientRetry.Count);
        Assert.Equal(expected.Interval > 0, snapshot.Configuration.Recurrence.IsEnabled);
        Assert.Equal(TimeSpan.FromSeconds(expected.Interval), snapshot.Configuration.Recurrence.Interval);
        this.check = "retry ordinal";
        var retrying = expected.State == WorkerState.Retrying || expected.Executing && expected.Retry > 0;
        Assert.Equal(retrying ? expected.Retry : (int?)null, snapshot.RetryAttempt);
        this.check = "iteration sequence";
        Assert.Equal(expected.Iteration, expected.Executing ? snapshot.CurrentIterationSequence : snapshot.LastIterationSequence);
        if (expected.Executing)
        {
            this.check = "attempt count";
            Assert.Equal(expected.Retry + 1, snapshot.CurrentIteration?.AttemptCount);
        }
    }

    private static WorkTransientRetryConfiguration RetryPolicy(int count) => new()
    {
        Count = count, InitialDelay = TimeSpan.FromSeconds(2), MaximumDelay = TimeSpan.FromSeconds(5),
        Backoff = WorkRetryBackoff.Exponential, Jitter = TimeSpan.Zero,
    };

    private static WorkRecurrenceConfiguration Recurrence(int seconds) =>
        WorkRecurrenceConfiguration.Every(TimeSpan.FromSeconds(seconds)) with
        {
            ContinueAfterFailure = true, CircuitBreakerFailureThreshold = 2, RaiseCircuitBreakerOpenedEvent = true,
        };

    private sealed class ModelClock() : FakeTimeProvider(ModelClock.Epoch)
    {
        public static readonly DateTimeOffset Epoch = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public Channel<TimeSpan> Armed { get; } = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            this.Armed.Writer.TryWrite(dueTime);
            return timer;
        }
    }

    private Task<WorkExecutionResult> Execute(IWorkExecutionContext context, WorkInput? input, CancellationToken token)
    {
        Interlocked.Increment(ref this.calls);
        var active = this.attempt ?? throw new InvalidOperationException("Unexpected execution.");
        active.Token = token;
        active.Context = context;
        active.Entered.SetResult(context.WorkerId);
        return active.Result.Task;
    }

    private sealed class Attempt
    {
        public CancellationToken Token { get; set; }
        public IWorkExecutionContext Context { get; set; } = null!;
        public TaskCompletionSource<WorkerId> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<WorkExecutionResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
