using Microsoft.Extensions.DependencyInjection;

namespace Workable.Tests;

[Trait("Category", "Execution")]
public sealed class WorkerExecutionInvokerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PausedLoopCannotConsumeTheRestartedWorkersDelay(bool retry)
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var publisher = new WorkerEventPublisher(WorkSystemId.New(), null, new WorkEventStream(), _ => { });
        var attempts = new WorkerExecutionAttemptRunner(CreateInvoker(services),
            new WorkerExecutionExceptionHandler(new WorkExceptionClassifierChain([], [], null), null));
        var recorder = new WorkerExecutionCompletionRecorder(publisher);
        var iterations = new WorkerIterationTransitionCoordinator(publisher);
        IWorkerExecutionStrategy strategy = retry
            ? new TransientRetryWorkerExecutionStrategy(attempts, recorder, publisher, iterations)
            : new RecurringWorkerExecutionStrategy(attempts, recorder, publisher, iterations);
        var delay = TimeSpan.FromSeconds(10);
        var configuration = WorkConfiguration.Default with
        {
            TransientRetry = new() { Count = 1, InitialDelay = delay, Jitter = TimeSpan.Zero },
            Recurrence = retry ? WorkRecurrenceConfiguration.Disabled :
                WorkRecurrenceConfiguration.Every(delay) with { ContinueAfterFailure = false },
        };
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var executor = new DelayTwice(retry);
        var work = new RegisteredWork(WorkDefinition.Create("restarted"), _ => executor, []);
        var worker = new WorkerRecord(WorkerId.New(), work, WorkInput.Empty, WorkerOptions.Default, configuration,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess), WorkerState.Queued, false, [],
            clock.GetUtcNow(), clock.GetUtcNow()) { DeadlineClock = clock };
        var timeout = TimeSpan.FromSeconds(5);
        var gate = new HoldFirstContinuation();
        Assert.True(worker.Start(worker.Revision, true, out var original, default).IsAccepted);
        var oldLoop = gate.Capture(() => strategy.Execute(worker, original));
        var delayed = retry ? WorkerState.Retrying : WorkerState.Waiting;
        Assert.Equal(delayed, worker.State);
        Assert.True(worker.RequestPause(worker.Revision).IsAccepted);
        worker.SignalCurrentCompletion();
        var resumeOldLoop = await gate.Posted.Task.WaitAsync(timeout);
        Assert.True(worker.Start(worker.Revision, true, out var restarted, default).IsAccepted);
        var newLoop = strategy.Execute(worker, restarted);
        Assert.Equal(delayed, worker.State);
        var pending = worker.ToSnapshot();
        resumeOldLoop();
        await oldLoop.WaitAsync(timeout);
        Assert.Equal(2, executor.Calls);
        Assert.Equal(delayed, worker.State);
        Assert.Equal(pending.StateSequence, worker.StateSequence);
        Assert.Equal(clock.GetUtcNow() + delay, worker.ToSnapshot().NextRunAt);
        clock.Advance(delay);
        Assert.Equal(WorkCompletionStatus.Failed, (await newLoop.WaitAsync(timeout)).Status);
        Assert.Equal(3, executor.Calls);
    }

    [Theory]
    [InlineData("throw", true)]
    [InlineData("throw", false)]
    [InlineData("return", true)]
    [InlineData("return", false)]
    [InlineData("retry", true)]
    [InlineData("retry", false)]
    public async Task ResolveBusinessTransactionBeforeClassifyingExecution(string outcome, bool committed)
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var runner = new WorkerExecutionAttemptRunner(CreateInvoker(services),
            new WorkerExecutionExceptionHandler(new WorkExceptionClassifierChain([], [], null), null));
        var worker = CreateWorker([], _ => new OutcomeExecutor(outcome));
        var settled = WorkExecutionResult.Success(WorkOutput.FromValue("paid"));
        worker.BeginWorkflowCompletion();
        Assert.Throws<InvalidOperationException>(worker.BeginWorkflowCompletion);
        Assert.Equal(WorkActionStatus.Conflict, worker.RequestPause(worker.Revision).Status);
        worker.ResolveWorkflowCompletion = () => Task.FromResult(committed ? settled : null);

        var result = await runner.Execute(worker, 0, CancellationToken.None);
        Assert.Null(worker.ResolveWorkflowCompletion);
        Assert.Equal(committed, worker.HasCommittedWorkflowReceipt);
        if (committed)
        {
            Assert.Same(settled, result.RequiredResult);
            Assert.False(result.IsTransientDeclarativeFailure);
            Assert.Equal(WorkCompletionStatus.Completed, worker.Complete(result.RequiredResult));
            Assert.Equal(settled.Output, worker.Output);
        }
        else
        {
            Assert.Equal(outcome == "throw", result.IsExceptionFailure);
            Assert.Equal(outcome == "retry", result.IsTransientDeclarativeFailure);
            if (outcome == "return")
                Assert.Equal("workable.workflow.transaction_rolled_back", Assert.Single(result.RequiredResult.Messages).Code);
            Assert.True(worker.RequestPause(worker.Revision).IsAccepted);
            Assert.Throws<OperationCanceledException>(worker.BeginWorkflowCompletion);
        }
    }

    private sealed class OutcomeExecutor(string outcome) : IWorkExecutor
    {
        public Task<WorkExecutionResult> Execute(IWorkExecutionContext context, WorkInput? input, CancellationToken token)
        {
            if (outcome == "throw") throw new TimeoutException();
            if (outcome == "retry") context.Fail("transient", "Retry requested.", transient: true);
            return Task.FromResult(WorkExecutionResult.Success(WorkOutput.FromValue("late")));
        }
    }

    private sealed class DelayTwice(bool retry) : IWorkExecutor
    {
        public int Calls { get; private set; }

        public Task<WorkExecutionResult> Execute(IWorkExecutionContext context, WorkInput? input, CancellationToken token)
        {
            if (++this.Calls > 2)
            {
                return Task.FromResult(WorkExecutionResult.Failure([WorkMessage.Error("stop", "Done.")]));
            }
            if (retry)
            {
                context.Fail("delay", "Transient failure.", transient: true);
            }
            return Task.FromResult(WorkExecutionResult.Success());
        }
    }

    [Fact]
    public async Task ExecuteHonorsCanceledTokenBeforeCreatingExecutionScope()
    {
        var provider = new ServiceCollection().BuildServiceProvider();
        await provider.DisposeAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var invoker = CreateInvoker(provider);
        var worker = CreateWorker(initializers: []);

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await invoker.Execute(worker, cancellation.Token));
    }

    [Fact]
    public async Task ExecuteHonorsCanceledTokenBeforeCreatingInitializationScope()
    {
        var provider = new ServiceCollection()
            .AddTransient<ShouldNotResolveInitializer>()
            .BuildServiceProvider();
        await provider.DisposeAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var invoker = CreateInvoker(provider);
        var worker = CreateWorker(
            [
                WorkInitializationRegistration.Create<ShouldNotResolveInitializer>(
                    WorkInitializationTiming.OncePerWorker,
                    executionOrder: null),
            ]);

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await invoker.Execute(worker, cancellation.Token));
    }

    [Fact]
    public async Task ExecuteReturnsFailureWhenExecutionContextIsMarkedFailed()
    {
        var provider = new ServiceCollection().BuildServiceProvider();
        var invoker = CreateInvoker(provider);
        var worker = CreateWorker(initializers: [], executorFactory: _ => new ContextFailingWork());

        var invocation = await invoker.Execute(worker, CancellationToken.None);
        var result = invocation.Result;

        Assert.True(result.HasErrors);
        var message = Assert.Single(result.Messages);
        Assert.Equal("test.context.failed", message.Code);
        Assert.Equal(WorkMessageSeverity.Error, message.Severity);
        Assert.Equal("The execution context marked this work as failed.", message.Text);
        Assert.Equal("execution", message.Target);
        Assert.Equal("executionContext", message.Metadata?["failureSource"]);
        Assert.False(invocation.RequestedFailureIsTransient);
    }

    [Fact]
    public async Task ExecutePreservesExistingExecutorMessagesAlongsideRequestedContextFailure()
    {
        var provider = new ServiceCollection().BuildServiceProvider();
        var invoker = CreateInvoker(provider);
        var worker = CreateWorker(initializers: [], executorFactory: _ => new ContextFailingWorkWithAdditionalMessage());

        var invocation = await invoker.Execute(worker, CancellationToken.None);
        var result = invocation.Result;

        Assert.True(result.HasErrors);
        Assert.Equal(2, result.Messages.Count);
        Assert.Equal("test.context.failed", result.Messages[0].Code);
        Assert.Equal("test.context.additional", result.Messages[1].Code);
    }

    private static WorkerExecutionInvoker CreateInvoker(IServiceProvider services)
    {
        var systemId = WorkSystemId.New();
        var events = new WorkEventStream();
        var publisher = new WorkerEventPublisher(systemId, null, events, synchronize: _ => { });
        return new WorkerExecutionInvoker(
            systemId,
            workSystemName: null,
            services,
            new NoOpWorkerPersistenceCoordinator(),
            publisher,
            identifierDiscovered: (_, _) => { },
            new WorkInitializationExecutor(services));
    }

    private static WorkerRecord CreateWorker(
        IReadOnlyList<WorkInitializationRegistration> initializers,
        Func<IServiceProvider, IWorkExecutor>? executorFactory = null)
    {
        var work = new RegisteredWork(
            WorkDefinition.Create("execution.canceled-before-scope"),
            executorFactory ?? (_ => new ShouldNotExecuteWork()),
            ExceptionClassifiers: [],
            AutomaticStarts: [],
            Initializers: initializers,
            OperateAuthorization: WorkOperateAuthorizationConfiguration.None);

        return new WorkerRecord(
            WorkerId.New(),
            work,
            WorkInput.Empty,
            WorkerOptions.Default,
            WorkConfiguration.Default,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkerState.Running,
            isStartDeferred: false,
            messages: [],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
    }

    private sealed class NoOpWorkerPersistenceCoordinator : IWorkerPersistenceCoordinator
    {
        public Task InitializeAndDrain(IReadOnlyList<WorkDefinition> definitions, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public void StartBackgroundTasks()
        {
        }

        public Task StopBackgroundTasks(CancellationToken cancellationToken)
            => Task.CompletedTask;

        public void NotifyDurableWorkAvailable()
        {
        }

        public Task<WorkerPersistenceQueueAcceptance> AcceptQueuedWorker(
            WorkerId workerId,
            RegisteredWork registeredWork,
            WorkInput? input,
            RegisteredWorkRuntimePlan runtimePlan,
            WorkRequestContext requestContext,
            DateTimeOffset now,
            CancellationToken cancellationToken,
            WorkflowProvenance? workflowProvenance = null)
            => throw new NotSupportedException();

        public void SignalAccepted(WorkerRecord worker)
        {
        }

        public void SynchronizeWorkerState(WorkerRecord worker)
        {
        }

        public Task CompleteDurably(
            WorkerRecord worker,
            IWorkQueueDurabilityTransaction transaction,
            CancellationToken cancellationToken)
            => Task.CompletedTask;

        public IReadOnlyList<WorkerSnapshot> GetSubjectWorkers(WorkSubjectId subjectId)
            => [];

        public IReadOnlyList<WorkerSnapshot> GetSubjectWorkers(WorkDefinitionId definitionId, WorkSubjectId subjectId)
            => [];
    }

    private sealed class ShouldNotResolveInitializer : IWorkInitializer
    {
        public Task<WorkExecutionResult> Initialize(IWorkExecutionContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Initializer should not run when execution is already canceled.");
    }

    private sealed class ShouldNotExecuteWork : IWorkExecutor
    {
        public Task<WorkExecutionResult> Execute(
            IWorkExecutionContext context,
            WorkInput? input,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("Worker should not run when execution is already canceled.");
    }

    private sealed class ContextFailingWork : IWorkExecutor
    {
        public Task<WorkExecutionResult> Execute(
            IWorkExecutionContext context,
            WorkInput? input,
            CancellationToken cancellationToken)
        {
            context.Fail("test.context.failed", "The execution context marked this work as failed.", "execution");
            return Task.FromResult(WorkExecutionResult.Success());
        }
    }

    private sealed class ContextFailingWorkWithAdditionalMessage : IWorkExecutor
    {
        public Task<WorkExecutionResult> Execute(
            IWorkExecutionContext context,
            WorkInput? input,
            CancellationToken cancellationToken)
        {
            context.Fail("test.context.failed", "The execution context marked this work as failed.", "execution");
            return Task.FromResult(WorkExecutionResult.Success(
                messages:
                [
                    WorkMessage.Info("test.context.additional", "The executor also returned a non-error detail message.")
                ]));
        }
    }

    [Theory]
    [InlineData("before")]
    [InlineData("initializer")]
    [InlineData("factory")]
    public async Task RecheckPermissionWhenPreparationOutlivesTheWorkflowLease(string change)
    {
        var authorized = change != "before";
        var initialized = 0;
        await using var services = new ServiceCollection().AddSingleton(new ClaimInitializer(() =>
        {
            initialized++;
            if (change == "initializer") authorized = false;
        })).BuildServiceProvider();
        var worker = CreateWorker(
            [WorkInitializationRegistration.Create<ClaimInitializer>(WorkInitializationTiming.OncePerWorker, null)],
            _ =>
            {
                if (change == "factory") authorized = false;
                return new ShouldNotExecuteWork();
            });
        worker.CheckWorkflowExecution = _ => authorized ? Task.CompletedTask
            : throw new WorkQueueDurabilityLeaseLostException(new WorkQueueDurabilityLease(worker.Id, "owner", "lease"));
        await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() =>
            CreateInvoker(services).Execute(worker, default));
        Assert.Equal(change == "before" ? 0 : 1, initialized);
    }

    private sealed class ClaimInitializer(Action prepare) : IWorkInitializer
    {
        public Task<WorkExecutionResult> Initialize(IWorkExecutionContext context, CancellationToken token)
        {
            prepare();
            return Task.FromResult(WorkExecutionResult.Success());
        }
    }

    [Theory]
    [InlineData("terminal", WorkCompletionStatus.Canceled)]
    [InlineData("other-child", WorkCompletionStatus.Failed)]
    [InlineData("generic", WorkCompletionStatus.Failed)]
    public async Task OnlyTheCanceledDispatchCanConvertAReceiptConflictToCancellation(string scenario, WorkCompletionStatus expected)
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var events = new WorkerEventPublisher(WorkSystemId.New(), null, new WorkEventStream(), _ => { });
        var runner = new WorkerExecutionAttemptRunner(CreateInvoker(services),
            new WorkerExecutionExceptionHandler(new WorkExceptionClassifierChain([], [], null), null));
        var strategy = new TransientRetryWorkerExecutionStrategy(runner, new WorkerExecutionCompletionRecorder(events),
            events, new WorkerIterationTransitionCoordinator(events));
        var worker = CreateWorker([], _ => new ConflictingChild(scenario));
        var completion = await strategy.Execute(worker, default);
        Assert.Equal(expected, completion.Status);
        Assert.Equal(expected == WorkCompletionStatus.Canceled ? WorkerState.Canceled : WorkerState.Failed, worker.State);
        Assert.False(worker.HasCommittedWorkflowReceipt);
    }

    private sealed class ConflictingChild(string scenario) : IWorkExecutor
    {
        public Task<WorkExecutionResult> Execute(IWorkExecutionContext context, WorkInput? input, CancellationToken token)
            => throw new WorkflowPersistenceConflictException(WorkflowRunId.New())
            {
                CanceledChild = scenario switch
                {
                    "other-child" => WorkerId.New(),
                    "terminal" => context.WorkerId,
                    _ => null,
                },
            };
    }
}
