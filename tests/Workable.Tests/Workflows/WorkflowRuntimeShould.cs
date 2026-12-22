using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Workable;

namespace Workable.Tests;

[Trait("Category", "Workflows")]
public sealed class WorkflowRuntimeShould
{
    [Fact]
    public async Task RejectUnknownWorkflow()
    {
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder => builder.RequireAuthorization(false));

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.missing",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.False(handle.StartOutcome.IsAccepted);
        Assert.Equal(WorkflowRunStatus.NotFound, completion.Status);
        Assert.Contains(
            handle.StartOutcome.Messages,
            message => message.Code == "workable.workflow.definition.not_found");
    }

    [Fact]
    public async Task RejectUnauthorizedWorkflowStart()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWorkAuthorizationGroupProvider>(
            new TestWorkflowGroupProvider(new Dictionary<string, IReadOnlySet<string>>
            {
                ["workflow-user"] = Groups("workflow.read"),
            }));
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                WorkDefinition.Create("sample.dispatch"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.secured"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.dispatch")),
                authorize: auth => auth
                    .AllowReadToGroups("workflow.read")
                    .AllowOperateToGroups("workflow.ops"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.secured",
            WorkRequestContext.Create(
                WorkInvocationChannel.InProcess,
                new WorkActor("workflow-user")));
        var completion = await handle.WaitForCompletion();

        Assert.False(handle.StartOutcome.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Unauthorized, completion.Status);
        Assert.Contains(
            handle.StartOutcome.Messages,
            message => message.Code == "workable.workflow.definition.unauthorized");
    }

    [Fact]
    public async Task AllowWorkflowStartForSystemOperateAllAuthorizationFromRequestContext()
    {
        var services = new ServiceCollection();
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.ConfigureAuthorization(auth => auth.AllowOperateAllWorkToGroups("workflow.operate-all"));
            builder.AddWork(
                WorkDefinition.Create("sample.dispatch"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.secured.system-admin"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.dispatch")),
                authorize: auth => auth.AllowOperateToGroups("workflow.ops"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var requestContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-user", "Workflow User"),
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                new WorkActor("workflow-user", "Workflow User"),
                Groups("workflow.operate-all"),
                readableDefinitionIds: null),
        };

        var handle = await system.WorkflowRuntime.Start("workflow.secured.system-admin", requestContext);
        var completion = await handle.WaitForCompletion();

        Assert.True(handle.StartOutcome.IsAccepted);
        Assert.NotEqual(WorkflowRunStatus.Unauthorized, completion.Status);
    }

    [Fact]
    public async Task ExecuteDeclaredWorkflowChildWithoutDirectChildQueuePermission()
    {
        var childRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = WorkDefinition.Create("workflow.delegation.restricted-child");
        var actor = new WorkActor("workflow-parent-operator", "Workflow Parent Operator");
        var services = new ServiceCollection();
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                child,
                (_, _, _) =>
                {
                    childRan.TrySetResult();
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configure: null,
                authorize: authorization => authorization.AllowQueueToGroups("child.queue"));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.delegation.parent"),
                workflow => workflow.DispatchWork("child", child),
                authorize: authorization => authorization.AllowOperateToGroups("workflow.queue"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var requestContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            actor,
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                actor,
                Groups("workflow.queue"),
                readableDefinitionIds: null),
        };
        var session = await system.CreateSession(requestContext);
        var directChild = await session.Queue.Enqueue(child.Name);

        var workflowHandle = await system.WorkflowRuntime.Start(
            "workflow.delegation.parent",
            requestContext);
        var completion = await workflowHandle.WaitForCompletion();
        await childRan.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkQueueStatus.NotFound, directChild.QueueOutcome.Status);
        Assert.True(workflowHandle.StartOutcome.IsAccepted);
        Assert.True(completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ExposeOnlyWorkflowRunIdToChildReadersWithoutWorkflowReadPermission()
    {
        var child = WorkDefinition.Create("workflow.provenance.public-child");
        var workflowName = "workflow.provenance.private-definition";
        var stepName = "private-internal-step";
        var services = new ServiceCollection();
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                child,
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                configure: null,
                authorize: authorization => authorization.AllowReadToGroups("child.read"));
            builder.AddWorkflow(
                WorkflowDefinition.Create(workflowName),
                workflow => workflow.DispatchWork(stepName, child),
                authorize: authorization => authorization.AllowOperateToGroups("workflow.operate"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var operatorActor = new WorkActor("workflow-private-operator");
        var operatorContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            operatorActor,
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                operatorActor,
                Groups("workflow.operate"),
                readableDefinitionIds: null),
        };
        var readerActor = new WorkActor("child-only-reader");
        var readerContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            readerActor,
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                readerActor,
                Groups("child.read"),
                readableDefinitionIds: null),
        };

        var handle = await system.WorkflowRuntime.Start(workflowName, operatorContext);
        var completion = await handle.WaitForCompletion();
        var childWorkerId = Assert.Single(Assert.Single(completion.Run!.Steps).WorkerIds);
        var readerSession = await system.CreateSession(readerContext);
        var visibleChild = await readerSession.Query.Worker(childWorkerId);
        var visibleWorkflow = await system.WorkflowRuntime.GetVisible(handle.RunId!.Value, readerContext);
        var serializedChild = System.Text.Json.JsonSerializer.Serialize(visibleChild);

        Assert.NotNull(visibleChild);
        Assert.Equal(handle.RunId, visibleChild!.WorkflowRunId);
        Assert.Null(visibleWorkflow);
        Assert.Contains("\"WorkflowRunId\"", serializedChild, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkflowProvenance", serializedChild, StringComparison.Ordinal);
        Assert.DoesNotContain(workflowName, serializedChild, StringComparison.Ordinal);
        Assert.DoesNotContain(stepName, serializedChild, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ControlDeclaredWorkflowChildWithoutDirectChildWorkerPermission()
    {
        var childStarted = new TaskCompletionSource<WorkerId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = WorkDefinition.Create("workflow.delegation.control.restricted-child");
        var actor = new WorkActor("workflow-parent-controller", "Workflow Parent Controller");
        var services = new ServiceCollection();
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                child,
                async (context, _, cancellationToken) =>
                {
                    childStarted.TrySetResult(context.WorkerId);
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configure: null,
                authorize: authorization => authorization
                    .AllowQueueToGroups("child.queue")
                    .AllowWorkerActionsToGroups("child.control"));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.delegation.control.parent"),
                workflow => workflow.DispatchWork("child", child),
                authorize: authorization => authorization.AllowOperateToGroups("workflow.control"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var requestContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            actor,
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                actor,
                Groups("workflow.control"),
                readableDefinitionIds: null),
        };
        var session = await system.CreateSession(requestContext);
        var workflowHandle = await system.WorkflowRuntime.Start(
            "workflow.delegation.control.parent",
            requestContext);
        var childWorkerId = await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var childSnapshot = await system.WorkerOperations.Get(childWorkerId)
            ?? throw new InvalidOperationException("Expected the workflow child worker.");

        var directCancel = await session.Workers.Execute(childSnapshot.Version, WorkAction.Cancel);
        var workflowCancel = await system.WorkflowRuntime.Execute(
            workflowHandle.RunId!.Value,
            WorkflowAction.Cancel,
            requestContext);
        var completion = await workflowHandle.WaitForCompletion();

        await TestEventually.Until(
            async () => (await system.WorkerOperations.Get(childWorkerId))?.State == WorkerState.Canceled,
            "Expected workflow cancellation to propagate to its restricted child.");
        Assert.Equal(WorkActionStatus.NotFound, directCancel.Status);
        Assert.True(workflowCancel.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
    }

    [Fact]
    public async Task DoNotDelegateControlToWorkerWithoutMatchingAuthoritativeWorkflowProvenance()
    {
        var child = WorkDefinition.Create("workflow.delegation.control.unrelated-child");
        var services = new ServiceCollection();
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                child,
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                configure: configuration => configuration.DoNotStart(),
                authorize: authorization => authorization
                    .AllowQueueToGroups("child.queue")
                    .AllowWorkerActionsToGroups("child.control"));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.delegation.control.provenance"),
                workflow => workflow.DispatchWork("child", child),
                authorize: authorization => authorization.AllowOperateToGroups("workflow.control"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var creator = new WorkActor("child-creator", "Child Creator");
        var creatorContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            creator,
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                creator,
                Groups("child.queue"),
                readableDefinitionIds: null),
        };
        var controller = new WorkActor("workflow-controller", "Workflow Controller");
        var controllerContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            controller,
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                controller,
                Groups("workflow.control"),
                readableDefinitionIds: null),
        };
        var creatorSession = await system.CreateSession(creatorContext);
        var controllerSession = await system.CreateSession(controllerContext);
        var workflow = system.Workflows.TryGet("workflow.delegation.control.provenance", out var registeredWorkflow)
            ? registeredWorkflow
            : throw new InvalidOperationException("Expected the workflow registration.");
        var run = WorkflowRunState.Create(workflow, controllerContext);
        var unrelatedHandle = await creatorSession.Queue.Enqueue(child.Name);
        var unrelatedWorkerId = unrelatedHandle.WorkerId ?? throw new InvalidOperationException(
            "Expected the unrelated worker to be queued.");
        run.MarkStepCompleted("child", [unrelatedWorkerId]);

        var cancellation = await WorkflowExecutionSupport.CancelOutstandingChildren(
            run,
            controllerSession,
            system.WorkerOperations.GetAuthoritative,
            CancellationToken.None,
            system.WorkerOperations);
        var unrelatedWorker = await system.WorkerOperations.Get(unrelatedWorkerId);

        Assert.False(cancellation.IsSuccessful);
        var message = Assert.Single(cancellation.Messages);
        Assert.Equal("workable.workflow.child_cancel_rejected", message.Code);
        Assert.DoesNotContain(unrelatedWorkerId.ToString(), message.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(WorkerState.Queued, unrelatedWorker?.State);
    }

    [Fact]
    public async Task ExecuteDispatchWorkAndCompleteWorkflow()
    {
        var ran = 0;
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.dispatch"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref ran);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.dispatch"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.dispatch")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.dispatch",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(1, Volatile.Read(ref ran));
        Assert.NotNull(completion.Run);
        var run = completion.Run!;
        var step = Assert.Single(run.Steps);
        Assert.Equal(WorkflowStepRunStatus.Completed, step.Status);
        Assert.Single(step.WorkerIds);
    }

    [Fact]
    public async Task WorkflowControlRejectsInvalidTransitionsAndAllowsPausedCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("workflow.control.slow"),
                async (_, _, cancellationToken) =>
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.control.transitions"),
                workflow => workflow
                    .DispatchWork("slow", Work("workflow.control.slow"))
                    .Join("join"));
        });
        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var handle = await system.WorkflowRuntime.Start("workflow.control.transitions", requestContext);
        var runId = handle.RunId ?? throw new InvalidOperationException("Expected workflow run id.");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var startWhileRunning = await system.WorkflowRuntime.Execute(runId, WorkflowAction.Start, requestContext);
        var pause = await system.WorkflowRuntime.Execute(runId, WorkflowAction.Pause, requestContext);
        await TestEventually.Until(
            () => system.WorkflowRuntime.Get(runId)?.Status == WorkflowRunStatus.Paused,
            "Expected workflow to settle as paused.");
        var pauseWhilePaused = await system.WorkflowRuntime.Execute(runId, WorkflowAction.Pause, requestContext);
        var cancel = await system.WorkflowRuntime.Execute(runId, WorkflowAction.Cancel, requestContext);
        var startAfterFinal = await system.WorkflowRuntime.Execute(runId, WorkflowAction.Start, requestContext);
        var missing = await system.WorkflowRuntime.Execute(WorkflowRunId.New(), WorkflowAction.Cancel, requestContext);

        Assert.Equal(WorkflowActionStatus.Invalid, startWhileRunning.Status);
        Assert.Contains(startWhileRunning.Messages, message => message.Code == "workable.workflow.run.not_resumable");
        Assert.True(pause.IsAccepted);
        Assert.Equal(WorkflowActionStatus.Invalid, pauseWhilePaused.Status);
        Assert.Contains(pauseWhilePaused.Messages, message => message.Code == "workable.workflow.run.not_executing");
        Assert.True(cancel.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Canceled, system.WorkflowRuntime.Get(runId)?.Status);
        Assert.Equal(WorkflowActionStatus.Invalid, startAfterFinal.Status);
        Assert.Contains(startAfterFinal.Messages, message => message.Code == "workable.workflow.run.final");
        Assert.Equal(WorkflowActionStatus.NotFound, missing.Status);
    }

    [Fact]
    public async Task WorkflowVisibilityAndControlUseIndependentReadAndOperateAuthorization()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<IWorkAuthorizationGroupProvider>(new TestWorkflowGroupProvider(
            new Dictionary<string, IReadOnlySet<string>>
            {
                ["workflow-operator"] = Groups("workflow.ops"),
                ["workflow-reader"] = Groups("workflow.read"),
                ["workflow-outsider"] = Groups("other"),
            }));
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                WorkDefinition.Create("workflow.authorization.slow"),
                async (_, _, cancellationToken) =>
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configure: null,
                authorize: authorization => authorization.AllowOperateToGroups("workflow.ops"));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.authorization.controls"),
                workflow => workflow.DispatchWork("slow", Work("workflow.authorization.slow")),
                authorize: authorization => authorization
                    .AllowReadToGroups("workflow.read", "workflow.ops")
                    .AllowOperateToGroups("workflow.ops"));
        });
        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var operatorContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-operator"));
        var readerContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-reader"));
        var outsiderContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-outsider"));
        var handle = await system.WorkflowRuntime.Start("workflow.authorization.controls", operatorContext);
        var runId = handle.RunId ?? throw new InvalidOperationException("Expected workflow run id.");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var unauthorizedPause = await system.WorkflowRuntime.Execute(runId, WorkflowAction.Pause, readerContext);

        Assert.Equal(WorkflowActionStatus.Unauthorized, unauthorizedPause.Status);
        Assert.NotNull(await system.WorkflowRuntime.GetVisible(runId, readerContext));
        Assert.Single(await system.WorkflowRuntime.ListVisible(readerContext));
        Assert.Null(await system.WorkflowRuntime.GetVisible(runId, outsiderContext));
        Assert.Empty(await system.WorkflowRuntime.ListVisible(outsiderContext));

        var cancel = await system.WorkflowRuntime.Execute(runId, WorkflowAction.Cancel, operatorContext);
        Assert.True(cancel.IsAccepted);
        Assert.NotNull(cancel.Run);
        await TestEventually.Until(
            () => system.WorkflowRuntime.Get(runId)?.Status == WorkflowRunStatus.Canceled,
            "Expected the authorized cancellation to settle the workflow into a final state.");

        var unauthorizedFinalAction = await system.WorkflowRuntime.Execute(
            runId,
            WorkflowAction.Start,
            readerContext);

        Assert.Equal(WorkflowActionStatus.Unauthorized, unauthorizedFinalAction.Status);
        Assert.Null(unauthorizedFinalAction.Run);
        Assert.DoesNotContain(
            unauthorizedFinalAction.Messages,
            message => message.Code == "workable.workflow.run.final");
    }

    [Fact]
    public async Task EnforceWorkflowOperationMasksAndInputRequirements()
    {
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<IWorkAuthorizationGroupProvider>(new TestWorkflowGroupProvider(
            new Dictionary<string, IReadOnlySet<string>>
            {
                ["workflow-starter"] = Groups("workflow.queue"),
                ["workflow-canceller"] = Groups("workflow.cancel"),
                ["workflow-seed"] = Groups("workflow.seed"),
            }));
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                WorkDefinition.Create("workflow.authorization.mask.child"),
                async (_, _, cancellationToken) =>
                {
                    childStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.authorization.mask",
                    inputSchema: WorkSchema.FromType<WorkflowAuthorizationInput>()),
                workflow => workflow.DispatchWork("child", Work("workflow.authorization.mask.child")),
                authorize: authorization => authorization
                    .AllowQueueToGroups(
                        ["workflow.queue"],
                        grant => grant.WhenQueueingRequire<WorkflowAuthorizationInput>(
                            context => context.Input?.Allowed == true))
                    .AllowOperationsToGroups(
                        ["workflow.cancel"],
                        WorkOperationPermissions.Cancel,
                        grant => grant.WhenWorkerActionsRequire<WorkflowAuthorizationInput>(
                            context => context.Input?.Allowed == true))
                    .AllowOperationsToGroups(
                        ["workflow.seed"],
                        WorkOperationPermissions.Operate));
        });
        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var starter = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-starter"));
        var canceller = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-canceller"));
        var seed = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-seed"));

        var rejected = await system.WorkflowRuntime.Start(
            "workflow.authorization.mask",
            starter,
            WorkInput.FromValue(new WorkflowAuthorizationInput(Allowed: false)));
        var invalidStart = await system.WorkflowRuntime.Start(
            "workflow.authorization.mask",
            starter,
            WorkInput.FromJson("\"malformed\""));
        var cancelOnlyStart = await system.WorkflowRuntime.Start(
            "workflow.authorization.mask",
            canceller,
            WorkInput.FromValue(new WorkflowAuthorizationInput(Allowed: true)));
        var malformedRun = await system.WorkflowRuntime.Start(
            "workflow.authorization.mask",
            seed,
            WorkInput.FromJson("\"malformed\""));
        var malformedRunId = malformedRun.RunId ?? throw new InvalidOperationException("Expected malformed workflow run id.");
        var invalidCancel = await system.WorkflowRuntime.Execute(
            malformedRunId,
            WorkflowAction.Cancel,
            canceller);
        var accepted = await system.WorkflowRuntime.Start(
            "workflow.authorization.mask",
            starter,
            WorkInput.FromValue(new WorkflowAuthorizationInput(Allowed: true)));
        var runId = accepted.RunId ?? throw new InvalidOperationException("Expected workflow run id.");
        await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var starterCancel = await system.WorkflowRuntime.Execute(runId, WorkflowAction.Cancel, starter);
        var cancellerCancel = await system.WorkflowRuntime.Execute(runId, WorkflowAction.Cancel, canceller);

        Assert.Equal(WorkflowStartStatus.Unauthorized, rejected.StartOutcome.Status);
        Assert.Equal(WorkflowStartStatus.Invalid, invalidStart.StartOutcome.Status);
        Assert.Contains(
            invalidStart.StartOutcome.Messages,
            message => message.Code == "workable.authorization.operate_requirement_input_invalid");
        Assert.Equal(WorkflowStartStatus.Unauthorized, cancelOnlyStart.StartOutcome.Status);
        Assert.Equal(WorkflowActionStatus.Invalid, invalidCancel.Status);
        Assert.Null(invalidCancel.Run);
        Assert.Contains(
            invalidCancel.Messages,
            message => message.Code == "workable.authorization.operate_requirement_input_invalid");
        Assert.Equal(WorkflowActionStatus.Unauthorized, starterCancel.Status);
        Assert.True(cancellerCancel.IsAccepted);
        Assert.Null(cancellerCancel.Run);
        Assert.True((await system.WorkflowRuntime.Execute(
            malformedRunId,
            WorkflowAction.Cancel,
            seed)).IsAccepted);
    }

    [Fact]
    public async Task HideUnauthorizedWorkflowNamesAndRunIdsLikeMissingTargets()
    {
        var hiddenChildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<IWorkAuthorizationGroupProvider>(new TestWorkflowGroupProvider(
            new Dictionary<string, IReadOnlySet<string>>
            {
                ["visible-operator"] = Groups("visible.ops"),
                ["hidden-operator"] = Groups("hidden.ops"),
            }));
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                WorkDefinition.Create("workflow.authorization.hidden.child"),
                async (_, _, cancellationToken) =>
                {
                    hiddenChildStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.authorization.visible"),
                workflow => workflow.DispatchWork("child", Work("workflow.authorization.hidden.child")),
                authorize: authorization => authorization.AllowOperateToGroups("visible.ops"));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.authorization.hidden"),
                workflow => workflow.DispatchWork("child", Work("workflow.authorization.hidden.child")),
                authorize: authorization => authorization.AllowOperateToGroups("hidden.ops"));
        });
        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var visibleOperator = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("visible-operator"));
        var hiddenOperator = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("hidden-operator"));
        var hiddenHandle = await system.WorkflowRuntime.Start(
            "workflow.authorization.hidden",
            hiddenOperator);
        var hiddenRunId = hiddenHandle.RunId ?? throw new InvalidOperationException("Expected hidden workflow run id.");
        await hiddenChildStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var hiddenStart = await system.WorkflowRuntime.Start(
            "workflow.authorization.hidden",
            visibleOperator);
        var missingStart = await system.WorkflowRuntime.Start(
            "workflow.authorization.missing",
            visibleOperator);
        var hiddenCancel = await system.WorkflowRuntime.Execute(
            hiddenRunId,
            WorkflowAction.Cancel,
            visibleOperator);
        var missingCancel = await system.WorkflowRuntime.Execute(
            WorkflowRunId.New(),
            WorkflowAction.Cancel,
            visibleOperator);

        Assert.Equal(WorkflowStartStatus.NotFound, hiddenStart.StartOutcome.Status);
        Assert.Equal(missingStart.StartOutcome.Status, hiddenStart.StartOutcome.Status);
        Assert.Equal(WorkflowActionStatus.NotFound, hiddenCancel.Status);
        Assert.Equal(missingCancel.Status, hiddenCancel.Status);

        var cleanup = await system.WorkflowRuntime.Execute(hiddenRunId, WorkflowAction.Cancel, hiddenOperator);
        Assert.True(cleanup.IsAccepted);
    }

    [Fact]
    public async Task WorkflowActionCancellationReachesAuthorizationGroupProvider()
    {
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var groups = new CancellableWorkflowGroupProvider("workflow-user", "workflow.ops");
        var services = new ServiceCollection();
        services.AddSingleton<IWorkAuthorizationGroupProvider>(groups);
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                WorkDefinition.Create("workflow.authorization.cancellation.child"),
                async (_, _, cancellationToken) =>
                {
                    childStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configure: null,
                authorize: authorization => authorization.AllowOperateToGroups("workflow.ops"));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.authorization.cancellation"),
                workflow => workflow.DispatchWork("child", Work("workflow.authorization.cancellation.child")),
                authorize: authorization => authorization.AllowOperateToGroups("workflow.ops"));
        });
        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var requestContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-user"));
        var handle = await system.WorkflowRuntime.Start("workflow.authorization.cancellation", requestContext);
        var runId = handle.RunId ?? throw new InvalidOperationException("Expected workflow run id.");
        await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        groups.Block();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => system.WorkflowRuntime.Execute(
            runId,
            WorkflowAction.Pause,
            requestContext,
            cancellation.Token));
        await groups.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        groups.Allow();
        var cancel = await system.WorkflowRuntime.Execute(
            runId,
            WorkflowAction.Cancel,
            requestContext);
        Assert.True(cancel.IsAccepted);
    }

    [Fact]
    public async Task WorkflowDispatchedChildWorkersInheritNonProductionProfilingDefault()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development));
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.profiled.workflow-child"),
                (context, _, _) =>
                {
                    context.Profile.AddInfo("workflow child profile");
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.profiled-child"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.profiled.workflow-child")));
        });

        await using var provider = services.BuildServiceProvider();
        await using var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.profiled-child",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        var childWorkerId = Assert.Single(Assert.Single(completion.Run!.Steps).WorkerIds);
        var child = await system.WorkerOperations.Get(childWorkerId)
            ?? throw new InvalidOperationException("Expected workflow child worker snapshot.");
        var profile = child.Profile ?? throw new InvalidOperationException("Expected workflow child profile.");

        Assert.True(child.Options.ProfilingEnabled);
        Assert.Contains(FlattenProfile(profile.Root), node => node.Label == "workflow child profile");
    }

    [Fact]
    public async Task ForwardWorkflowIdentifiersAndStripAuthorizationWhenDispatchingChildWork()
    {
        WorkRequestContext? childRequestContext = null;
        WorkInput? childInput = null;
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.dispatch"),
                (context, input, _) =>
                {
                    childRequestContext = context.RequestContext;
                    childInput = input;
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.dispatch.context"),
                workflow => workflow.DispatchWork(
                    "sensitive-internal-step",
                    Work("sample.dispatch"),
                    WorkInput.Empty.WithIdentifier(new WorkIdentifier("existing", "value"))));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var requestContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-user", "Workflow User"),
            description: "Start workflow with auth context.",
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                new WorkActor("workflow-user", "Workflow User"),
                Groups("workflow.ops"),
                readableDefinitionIds: null),
        };

        var handle = await system.WorkflowRuntime.Start(
            "workflow.dispatch.context",
            requestContext);
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.NotNull(childRequestContext);
        Assert.Equal("workflow-user", childRequestContext!.Actor.Id);
        Assert.True(childRequestContext.IsAuthenticated);
        Assert.Null(childRequestContext.Authorization);
        Assert.NotNull(childInput);
        Assert.Contains(new WorkIdentifier("existing", "value"), childInput!.Identifiers!);
        Assert.Contains(
            childInput.Identifiers!,
            identifier => identifier.Type == "workflow-run" && identifier.Value == handle.RunId!.Value.ToString());
        Assert.DoesNotContain(
            childInput.Identifiers!,
            identifier => identifier.Type is "workflow-definition" or "workflow-step");

        var childWorkerId = Assert.Single(Assert.Single(completion.Run!.Steps).WorkerIds);
        var child = await system.WorkerOperations.Get(childWorkerId)
            ?? throw new InvalidOperationException("Expected workflow child worker snapshot.");
        var provenance = child.WorkflowProvenance
            ?? throw new InvalidOperationException("Expected trusted workflow provenance.");
        Assert.Equal(handle.RunId!.Value, provenance.RunId);
        Assert.Equal("workflow.dispatch.context", provenance.DefinitionName);
        Assert.Equal("sensitive-internal-step", provenance.StepName);

        var session = await system.CreateSession(requestContext);
        var views = new WorkableViewQueryAdapter();
        var overview = await views.WorkerOverview(session, childWorkerId);
        var realtime = await views.WorkerOverviewRealtimeState(session, childWorkerId);
        Assert.Equal(provenance.RunId, overview?.Worker.WorkflowRunId);
        Assert.Equal(provenance.RunId, realtime?.Worker.WorkflowRunId);
        var serializedWorker = System.Text.Json.JsonSerializer.Serialize(child);
        var serializedOverview = System.Text.Json.JsonSerializer.Serialize(overview?.Worker);
        Assert.Contains("\"WorkflowRunId\"", serializedWorker, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkflowProvenance", serializedWorker, StringComparison.Ordinal);
        Assert.DoesNotContain(provenance.DefinitionName, serializedWorker, StringComparison.Ordinal);
        Assert.DoesNotContain(provenance.StepName, serializedWorker, StringComparison.Ordinal);
        Assert.Contains("\"WorkflowRunId\"", serializedOverview, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkflowProvenance", serializedOverview, StringComparison.Ordinal);
        Assert.DoesNotContain(provenance.DefinitionName, serializedOverview, StringComparison.Ordinal);
        Assert.DoesNotContain(provenance.StepName, serializedOverview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PassWorkflowInputToBoundDispatchSteps()
    {
        var received = new ConcurrentBag<string>();
        var capturedInputs = new ConcurrentBag<WorkInput>();
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.workflow-input"),
                (_, input, _) =>
                {
                    if (input is not null)
                    {
                        capturedInputs.Add(input);
                    }

                    var payload = input?.ToValue<WorkflowInputPayload>()
                        ?? throw new InvalidOperationException("Expected workflow input payload.");
                    received.Add(payload.ExternalKey);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.input.bound"),
                workflow => workflow
                    .DispatchWorkFromWorkflowInput("prepare", Work("sample.workflow-input"))
                    .DispatchWorkFromWorkflowInput("archive", Work("sample.workflow-input")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var input = WorkInput
            .FromValue(new WorkflowInputPayload("external-42"))
            .WithIdentifier(new WorkIdentifier("external-key", "external-42"));

        var handle = await system.WorkflowRuntime.Start(
            "workflow.input.bound",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            input);
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.NotNull(completion.Run);
        Assert.Equal(input.Json, completion.Run!.Input?.Json);
        Assert.Equal(["external-42", "external-42"], received.OrderBy(static item => item, StringComparer.Ordinal).ToArray());
        Assert.All(capturedInputs, captured => Assert.Contains(new WorkIdentifier("external-key", "external-42"), captured.Identifiers!));
        Assert.All(
            capturedInputs,
            captured => Assert.DoesNotContain(
                captured.Identifiers!,
                identifier => identifier.Type is "workflow-definition" or "workflow-step"));
    }

    [Fact]
    public async Task StaticDispatchInputIgnoresWorkflowInput()
    {
        WorkInput? captured = null;
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.static-input"),
                (_, input, _) =>
                {
                    captured = input;
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.input.static"),
                workflow => workflow.DispatchWork(
                    "dispatch",
                    Work("sample.static-input"),
                    WorkInput.FromValue(new WorkflowInputPayload("static"))));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.input.static",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkInput.FromValue(new WorkflowInputPayload("workflow")));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.NotNull(captured);
        var payload = captured!.ToValue<WorkflowInputPayload>()
            ?? throw new InvalidOperationException("Expected static input payload.");
        Assert.Equal("static", payload.ExternalKey);
    }

    [Fact]
    public async Task BoundDispatchWithoutWorkflowInputStillReceivesWorkflowIdentifiers()
    {
        WorkInput? captured = null;
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.empty-workflow-input"),
                (_, input, _) =>
                {
                    captured = input;
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.input.empty"),
                workflow => workflow.DispatchWorkFromWorkflowInput("dispatch", Work("sample.empty-workflow-input")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.input.empty",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.NotNull(captured);
        Assert.Null(captured!.Json);
        Assert.Contains(
            captured.Identifiers!,
            identifier => identifier.Type == "workflow-run" && identifier.Value == handle.RunId!.Value.ToString());
    }

    [Fact]
    public async Task ParallelBoundDispatchStepsReceiveWorkflowInput()
    {
        var received = new ConcurrentBag<string>();
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.parallel-workflow-input"),
                (_, input, _) =>
                {
                    var payload = input?.ToValue<WorkflowInputPayload>()
                        ?? throw new InvalidOperationException("Expected workflow input payload.");
                    received.Add(payload.ExternalKey);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.input.parallel"),
                workflow => workflow
                    .RunParallel("fan-out", parallel => parallel
                        .DispatchWorkFromWorkflowInput("alpha", Work("sample.parallel-workflow-input"))
                        .DispatchWorkFromWorkflowInput("beta", Work("sample.parallel-workflow-input")))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.input.parallel",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkInput.FromValue(new WorkflowInputPayload("parallel-42")));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(["parallel-42", "parallel-42"], received.OrderBy(static item => item, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task ExpandDispatchEachFromPriorOutputAndCompleteWorkflow()
    {
        var processed = new ConcurrentBag<string>();
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.load"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromJson("""{"items":[{"id":"alpha"},{"id":"beta"}]}"""))));
            builder.AddWork(
                WorkDefinition.Create("sample.process"),
                (_, input, _) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    processed.Add(item.Id);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.dispatch-each"),
                workflow =>
                {
                    var load = workflow.DispatchWork<DispatchEachSourceOutput>("load", Work("sample.load"));
                    workflow
                        .DispatchEach("fan-out", load, Work("sample.process"), output => output.Items)
                        .Join("join");
                });
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.dispatch-each",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(["alpha", "beta"], processed.OrderBy(static item => item, StringComparer.Ordinal).ToArray());
        Assert.NotNull(completion.Run);
        var fanOut = completion.Run!.Steps.Single(step => step.Name == "fan-out");
        Assert.Equal(WorkflowStepRunStatus.Completed, fanOut.Status);
        Assert.Equal(2, fanOut.WorkerIds.Count);
    }

    [Fact]
    public async Task ExpandTypedDispatchEachSelectorFromPriorOutputAndCompleteWorkflow()
    {
        var processed = new ConcurrentBag<string>();
        var services = new ServiceCollection();
        var loadDefinition = WorkDefinition.Create("sample.load.typed");
        var processDefinition = WorkDefinition.Create("sample.process.typed");

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                loadDefinition,
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromValue(new DispatchEachSourceOutput(
                        [new DispatchEachItem("alpha"), new DispatchEachItem("beta")])))));
            builder.AddWork(
                processDefinition,
                (_, input, _) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    processed.Add(item.Id);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.dispatch-each.typed"),
                workflow =>
                {
                    var load = workflow.DispatchWork<DispatchEachSourceOutput>("load", loadDefinition);
                    workflow
                        .DispatchEach("fan-out", load, processDefinition, output => output.Items)
                        .Join("join");
                });
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.dispatch-each.typed",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(["alpha", "beta"], processed.OrderBy(static item => item, StringComparer.Ordinal).ToArray());
        Assert.NotNull(completion.Run);
        var fanOut = completion.Run!.Steps.Single(step => step.Name == "fan-out");
        Assert.Equal(WorkflowStepRunStatus.Completed, fanOut.Status);
        Assert.Equal(2, fanOut.WorkerIds.Count);
    }

    [Fact]
    public async Task ExpandDispatchEachFromPriorDispatchEachChildOutputs()
    {
        var gathered = new ConcurrentBag<string>();
        var services = new ServiceCollection();
        var loadDefinition = WorkDefinition.Create("sample.load.chained-fan-out");
        var processDefinition = WorkDefinition.Create("sample.process.chained-fan-out");
        var gatherDefinition = WorkDefinition.Create("sample.gather.chained-fan-out");

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                loadDefinition,
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromValue(new DispatchEachSourceOutput(
                        [new DispatchEachItem("alpha"), new DispatchEachItem("beta")])))));
            builder.AddWork(
                processDefinition,
                (_, input, _) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    return Task.FromResult(WorkExecutionResult.Success(
                        WorkOutput.FromValue(new DispatchEachSourceOutput(
                            [new DispatchEachItem($"{item.Id}-artifact")]))));
                });
            builder.AddWork(
                gatherDefinition,
                (_, input, _) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected chained dispatch-each item input.");
                    gathered.Add(item.Id);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.dispatch-each.chained"),
                workflow =>
                {
                    var load = workflow.DispatchWork<DispatchEachSourceOutput>("load", loadDefinition);
                    var processed = workflow
                        .DispatchEach("process", load, processDefinition, output => output.Items)
                        .Outputs<DispatchEachSourceOutput>();

                    workflow
                        .DispatchEach("gather", processed, gatherDefinition, output => output.Items)
                        .Join("join");
                });
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.dispatch-each.chained",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(
            ["alpha-artifact", "beta-artifact"],
            gathered.OrderBy(static item => item, StringComparer.Ordinal).ToArray());
        Assert.NotNull(completion.Run);
        Assert.Equal(2, completion.Run!.Steps.Single(step => step.Name == "process").WorkerIds.Count);
        Assert.Equal(2, completion.Run.Steps.Single(step => step.Name == "gather").WorkerIds.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteChainedDispatchEachWhenTheFirstFanOutIsEmpty(bool durable)
    {
        var processExecutions = 0;
        var gatherExecutions = 0;
        var services = new ServiceCollection();
        if (durable)
        {
            services.AddSingleton<IWorkPersistenceStore>(new TestWorkflowPersistenceStore());
        }

        Action<IWorkConfigurationBuilder> configureWork = configuration =>
        {
            if (durable)
            {
                configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1));
            }
        };
        services.AddWorkableSystem(durable ? "workflow-tests" : null, builder =>
        {
            builder.RequireAuthorization(false);
            var loadDefinition = WorkDefinition.Create($"sample.load.empty-chain.{durable}");
            var processDefinition = WorkDefinition.Create($"sample.process.empty-chain.{durable}");
            var gatherDefinition = WorkDefinition.Create($"sample.gather.empty-chain.{durable}");
            builder.AddWork(
                loadDefinition,
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromValue(new DispatchEachSourceOutput([])))),
                configureWork);
            builder.AddWork(
                processDefinition,
                (_, _, _) =>
                {
                    Interlocked.Increment(ref processExecutions);
                    return Task.FromResult(WorkExecutionResult.Success(
                        WorkOutput.FromValue(new DispatchEachSourceOutput([]))));
                },
                configureWork);
            builder.AddWork(
                gatherDefinition,
                (_, _, _) =>
                {
                    Interlocked.Increment(ref gatherExecutions);
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configureWork);
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    $"workflow.dispatch-each.empty-chain.{durable}",
                    coordination: durable
                        ? WorkflowCoordinationConfiguration.Durable
                        : WorkflowCoordinationConfiguration.Default),
                workflow =>
                {
                    var load = workflow.DispatchWork<DispatchEachSourceOutput>("load", loadDefinition);
                    var processed = workflow
                        .DispatchEach("process", load, processDefinition, output => output.Items)
                        .Outputs<DispatchEachSourceOutput>();
                    workflow
                        .DispatchEach("gather", processed, gatherDefinition, output => output.Items)
                        .Join("join");
                });
        });

        using var provider = services.BuildServiceProvider();
        var system = Assert.IsType<InMemoryWorkSystem>(provider.GetRequiredService<IWorkSystemRegistry>().Default);
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            $"workflow.dispatch-each.empty-chain.{durable}",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(0, Volatile.Read(ref processExecutions));
        Assert.Equal(0, Volatile.Read(ref gatherExecutions));
        Assert.Empty(completion.Run!.Steps.Single(step => step.Name == "process").WorkerIds);
        Assert.Empty(completion.Run.Steps.Single(step => step.Name == "gather").WorkerIds);
    }

    [Fact]
    public async Task ExpandTypedDispatchEachSelectorFromRootArrayOutputAndCompleteWorkflow()
    {
        var processed = new ConcurrentBag<string>();
        var services = new ServiceCollection();
        var loadDefinition = WorkDefinition.Create("sample.load.root-array");
        var processDefinition = WorkDefinition.Create("sample.process.root-array");

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                loadDefinition,
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromValue<IReadOnlyList<DispatchEachItem>>(
                        [new DispatchEachItem("alpha"), new DispatchEachItem("beta")]))));
            builder.AddWork(
                processDefinition,
                (_, input, _) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    processed.Add(item.Id);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.dispatch-each.root-array"),
                workflow =>
                {
                    var load = workflow.DispatchWork<IReadOnlyList<DispatchEachItem>>("load", loadDefinition);
                    workflow
                        .DispatchEach("fan-out", load, processDefinition, output => output)
                        .Join("join");
                });
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.dispatch-each.root-array",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(["alpha", "beta"], processed.OrderBy(static item => item, StringComparer.Ordinal).ToArray());
        Assert.NotNull(completion.Run);
        var fanOut = completion.Run!.Steps.Single(step => step.Name == "fan-out");
        Assert.Equal(WorkflowStepRunStatus.Completed, fanOut.Status);
        Assert.Equal(2, fanOut.WorkerIds.Count);
    }

    [Theory]
    [InlineData(WorkflowCanceledChildBehavior.Continue, WorkflowRunStatus.Completed)]
    [InlineData(WorkflowCanceledChildBehavior.Block, WorkflowRunStatus.Blocked)]
    [InlineData(WorkflowCanceledChildBehavior.CancelWorkflow, WorkflowRunStatus.Canceled)]
    public async Task ApplyDispatchEachCanceledChildBehavior(
        WorkflowCanceledChildBehavior canceledChildBehavior,
        WorkflowRunStatus expectedStatus)
    {
        var started = new ConcurrentDictionary<string, WorkerId>(StringComparer.Ordinal);
        var downstreamRuns = new ConcurrentBag<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workflowName = $"workflow.dispatch-each.canceled.{canceledChildBehavior}".ToLowerInvariant();
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.load.canceled-policy"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromValue(new DispatchEachSourceOutput(
                        [new DispatchEachItem("alpha"), new DispatchEachItem("beta")])))));
            builder.AddWork(
                WorkDefinition.Create("sample.process.canceled-policy"),
                async (context, input, cancellationToken) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    started[item.Id] = context.WorkerId;
                    await release.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                });
            foreach (var downstreamName in new[]
                     {
                         "sample.downstream.canceled-policy.alpha",
                         "sample.downstream.canceled-policy.beta",
                         "sample.downstream.canceled-policy.gamma",
                     })
            {
                builder.AddWork(
                    WorkDefinition.Create(downstreamName),
                    (_, _, _) =>
                    {
                        downstreamRuns.Add(downstreamName);
                        return Task.FromResult(WorkExecutionResult.Success());
                    });
            }

            builder.AddWorkflow(
                WorkflowDefinition.Create(workflowName),
                workflow =>
                {
                    var load = workflow.DispatchWork<DispatchEachSourceOutput>(
                        "load",
                        Work("sample.load.canceled-policy"));
                    var continuation = workflow
                        .DispatchEach(
                            "fan-out",
                            load,
                            Work("sample.process.canceled-policy"),
                            output => output.Items,
                            canceledChildBehavior)
                        .Join("join");
                    switch (canceledChildBehavior)
                    {
                        case WorkflowCanceledChildBehavior.Continue:
                            continuation
                                .DispatchWork(
                                    "post-continue-finalize",
                                    Work("sample.downstream.canceled-policy.alpha"))
                                .Join("post-continue-finalize-join");
                            break;
                        case WorkflowCanceledChildBehavior.Block:
                            continuation
                                .RunParallel("post-block-parallel", parallel => parallel
                                    .DispatchWork(
                                        "post-block-alpha",
                                        Work("sample.downstream.canceled-policy.alpha"))
                                    .DispatchWork(
                                        "post-block-beta",
                                        Work("sample.downstream.canceled-policy.beta")))
                                .Join("post-block-parallel-join")
                                .DispatchWork(
                                    "post-block-tail",
                                    Work("sample.downstream.canceled-policy.gamma"))
                                .Join("post-block-tail-join");
                            break;
                        case WorkflowCanceledChildBehavior.CancelWorkflow:
                            continuation
                                .DispatchWork(
                                    "post-cancel-prepare",
                                    Work("sample.downstream.canceled-policy.alpha"))
                                .Join("post-cancel-prepare-join")
                                .RunParallel("post-cancel-parallel", parallel => parallel
                                    .DispatchWork(
                                        "post-cancel-beta",
                                        Work("sample.downstream.canceled-policy.beta"))
                                    .DispatchWork(
                                        "post-cancel-gamma",
                                        Work("sample.downstream.canceled-policy.gamma")))
                                .Join("post-cancel-parallel-join")
                                .DispatchWork(
                                    "post-cancel-tail",
                                    Work("sample.downstream.canceled-policy.alpha"))
                                .Join("post-cancel-tail-join");
                            break;
                    }
                });
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var handle = await system.WorkflowRuntime.Start(workflowName, requestContext);
        await TestEventually.Until(
            () => started.Count == 2,
            "Expected both dispatch-each children to start.",
            timeout: TimeSpan.FromSeconds(10));

        var canceledWorkerId = started["alpha"];
        var canceledWorker = await system.Query.Worker(canceledWorkerId);
        var cancel = await system.Workers.Execute(canceledWorker!.Version, WorkAction.Cancel);
        Assert.True(cancel.IsAccepted);
        await TestEventually.Until(
            async () => (await system.Query.Worker(canceledWorkerId))?.State == WorkerState.Canceled,
            "Expected the selected dispatch-each child to be canceled.",
            timeout: TimeSpan.FromSeconds(10));

        var expectedFanOutStatus = canceledChildBehavior switch
        {
            WorkflowCanceledChildBehavior.Continue => WorkflowOperatorNodeStatus.WaitingOnChildren,
            WorkflowCanceledChildBehavior.Block => WorkflowOperatorNodeStatus.Blocked,
            WorkflowCanceledChildBehavior.CancelWorkflow => WorkflowOperatorNodeStatus.Canceled,
            _ => throw new ArgumentOutOfRangeException(nameof(canceledChildBehavior)),
        };
        WorkflowRunDetailView? canceledDetail = null;
        var viewAdapter = new WorkflowRunViewAdapter();
        await TestEventually.Until(
            async () =>
            {
                canceledDetail = await viewAdapter.Run(system, requestContext, handle.RunId!.Value);
                return canceledDetail?.Steps.Single(step => step.Name == "fan-out").Status == expectedFanOutStatus;
            },
            $"Expected the dispatch-each node to report {expectedFanOutStatus} for {canceledChildBehavior}.",
            timeout: TimeSpan.FromSeconds(10));

        var canceledFanOut = Assert.Single(canceledDetail!.Steps, step => step.Name == "fan-out");
        Assert.True(
            canceledFanOut.Children.ByState.TryGetValue(WorkerState.Canceled, out var canceledCount) && canceledCount >= 1);

        if (canceledChildBehavior == WorkflowCanceledChildBehavior.Continue)
        {
            release.TrySetResult();
            var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(expectedStatus, completion.Status);
            Assert.Equal(WorkerState.Completed, (await system.Query.Worker(started["beta"]))!.State);
            Assert.Equal(["sample.downstream.canceled-policy.alpha"], downstreamRuns);
            Assert.Equal(
                2,
                completion.Run!.Steps.Count(step => step.Name.StartsWith("post-", StringComparison.Ordinal)));
            Assert.All(
                completion.Run.Steps.Where(step => step.Name.StartsWith("post-", StringComparison.Ordinal)),
                step => Assert.Equal(WorkflowStepRunStatus.Completed, step.Status));

            var completedDetail = await viewAdapter.Run(system, requestContext, handle.RunId!.Value);
            var completedFanOut = Assert.Single(completedDetail!.Steps, step => step.Name == "fan-out");
            Assert.Equal(WorkflowOperatorNodeStatus.Completed, completedFanOut.Status);
            Assert.Equal(2, completedFanOut.Children.Final);
            Assert.Equal(1, completedFanOut.Children.ByState[WorkerState.Completed]);
            Assert.Equal(1, completedFanOut.Children.ByState[WorkerState.Canceled]);
            return;
        }

        await TestEventually.Until(
            () => system.WorkflowRuntime.Get(handle.RunId!.Value)?.Status == expectedStatus,
            $"Expected the workflow to reach {expectedStatus} after its dispatch-each child was canceled.",
            timeout: TimeSpan.FromSeconds(10));

        var settledRun = system.WorkflowRuntime.Get(handle.RunId!.Value)!;
        var expectedDownstreamStepCount = canceledChildBehavior == WorkflowCanceledChildBehavior.Block
            ? 6
            : 8;
        Assert.Equal(
            expectedDownstreamStepCount,
            settledRun.Steps.Count(step => step.Name.StartsWith("post-", StringComparison.Ordinal)));
        Assert.All(
            settledRun.Steps.Where(step => step.Name.StartsWith("post-", StringComparison.Ordinal)),
            step => Assert.Equal(WorkflowStepRunStatus.Pending, step.Status));
        Assert.Empty(downstreamRuns);

        if (canceledChildBehavior == WorkflowCanceledChildBehavior.Block)
        {
            Assert.Equal(WorkerState.Running, (await system.Query.Worker(started["beta"]))!.State);
            var workflowCancel = await system.WorkflowRuntime.Execute(
                handle.RunId!.Value,
                WorkflowAction.Cancel,
                requestContext);
            Assert.True(workflowCancel.IsAccepted);
            Assert.Equal(
                WorkflowRunStatus.Canceled,
                (await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10))).Status);
            return;
        }

        Assert.Equal(
            WorkflowRunStatus.Canceled,
            (await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10))).Status);
        await TestEventually.Until(
            async () => (await system.Query.Worker(started["beta"]))?.State == WorkerState.Canceled,
            "Expected CancelWorkflow to cancel the remaining dispatch-each child.",
            timeout: TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CancelBlockedWorkflowWhenCancelWorkflowDispatchEachChildIsCanceledLater()
    {
        var started = new ConcurrentDictionary<string, WorkerId>(StringComparer.Ordinal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downstreamRuns = 0;
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.canceled-policy.fail-first"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Failure(
                    [WorkMessage.Error("sample.failed", "Block before the selected fan-out child is canceled.")])));
            builder.AddWork(
                WorkDefinition.Create("sample.canceled-policy.load-late-cancel"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromValue(new DispatchEachSourceOutput(
                        [new DispatchEachItem("alpha"), new DispatchEachItem("beta")])))));
            builder.AddWork(
                WorkDefinition.Create("sample.canceled-policy.process-late-cancel"),
                async (context, input, cancellationToken) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    started[item.Id] = context.WorkerId;
                    await release.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWork(
                WorkDefinition.Create("sample.canceled-policy.after-late-cancel"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref downstreamRuns);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.dispatch-each.cancel-after-block"),
                workflow =>
                {
                    workflow.DispatchWork("fail-first", Work("sample.canceled-policy.fail-first"));
                    var load = workflow.DispatchWork<DispatchEachSourceOutput>(
                        "load",
                        Work("sample.canceled-policy.load-late-cancel"));
                    workflow
                        .DispatchEach(
                            "fan-out",
                            load,
                            Work("sample.canceled-policy.process-late-cancel"),
                            output => output.Items,
                            WorkflowCanceledChildBehavior.CancelWorkflow)
                        .Join("join")
                        .DispatchWork(
                            "after-cancel",
                            Work("sample.canceled-policy.after-late-cancel"))
                        .Join("after-cancel-join");
                });
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var handle = await system.WorkflowRuntime.Start(
            "workflow.dispatch-each.cancel-after-block",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        await TestEventually.Until(
            () => started.Count == 2 &&
                system.WorkflowRuntime.Get(handle.RunId!.Value)?.Status == WorkflowRunStatus.Blocked,
            "Expected the workflow to block on the failed child while both fan-out children remained active.",
            timeout: TimeSpan.FromSeconds(10));

        var canceledWorker = await system.Query.Worker(started["alpha"]);
        var cancel = await system.Workers.Execute(canceledWorker!.Version, WorkAction.Cancel);
        Assert.True(cancel.IsAccepted);

        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
        await TestEventually.Until(
            async () => (await system.Query.Worker(started["beta"]))?.State == WorkerState.Canceled,
            "Expected the late CancelWorkflow policy to cancel the remaining fan-out child.",
            timeout: TimeSpan.FromSeconds(10));
        Assert.Equal(0, Volatile.Read(ref downstreamRuns));
        Assert.All(
            completion.Run!.Steps.Where(step => step.Name.StartsWith("after-cancel", StringComparison.Ordinal)),
            step => Assert.Equal(WorkflowStepRunStatus.Pending, step.Status));
    }

    [Fact]
    public async Task CancelLargeQueuedFanOutWithoutRecursiveWorkflowCancellation()
    {
        const int childCount = 128;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedWorker = new TaskCompletionSource<WorkerId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var items = Enumerable.Range(0, childCount)
            .Select(index => new DispatchEachItem($"item-{index}"))
            .ToArray();
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.cancel-recursion.fail"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Failure(
                    [WorkMessage.Error("sample.failed", "Block the workflow before cancellation.")])));
            builder.AddWork(
                WorkDefinition.Create("sample.cancel-recursion.load"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromValue(new DispatchEachSourceOutput(items)))));
            builder.AddWork(
                WorkDefinition.Create(
                    "sample.cancel-recursion.child",
                    configuration: WorkConfiguration.Default with
                    {
                        Coordination = WorkCoordinationConfiguration.Default with
                        {
                            IsEnabled = true,
                            Concurrency = WorkConcurrencyConfiguration.Default with
                            {
                                IsEnabled = true,
                                MaximumCapacity = 1,
                                LimitReachedBehavior = WorkConcurrencyLimitReachedBehavior.DeferStart,
                            },
                        },
                    }),
                async (context, _, cancellationToken) =>
                {
                    startedWorker.TrySetResult(context.WorkerId);
                    await release.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.cancel-recursion"),
                workflow =>
                {
                    workflow.DispatchWork("fail", Work("sample.cancel-recursion.fail"));
                    var load = workflow.DispatchWork<DispatchEachSourceOutput>(
                        "load",
                        Work("sample.cancel-recursion.load"));
                    workflow
                        .DispatchEach(
                            "fan-out",
                            load,
                            Work("sample.cancel-recursion.child"),
                            output => output.Items,
                            WorkflowCanceledChildBehavior.CancelWorkflow)
                        .Join("join");
                });
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var handle = await system.WorkflowRuntime.Start(
            "workflow.cancel-recursion",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var runningWorkerId = await startedWorker.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TestEventually.Until(
            () => system.WorkflowRuntime.Get(handle.RunId!.Value)?.Steps
                .Single(step => step.Name == "fan-out").WorkerIds.Count == childCount,
            "Expected every fan-out child to be queued before cancellation.",
            timeout: TimeSpan.FromSeconds(10));

        var runningWorker = await system.Query.Worker(runningWorkerId);
        var cancellation = await system.Workers.Execute(runningWorker!.Version, WorkAction.Cancel);

        Assert.True(cancellation.IsAccepted);
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
        await TestEventually.Until(
            async () =>
            {
                var workers = await Task.WhenAll(
                    completion.Run!.Steps.Single(step => step.Name == "fan-out").WorkerIds
                        .Select(workerId => system.Query.Worker(workerId)));
                return workers.All(worker => worker?.State == WorkerState.Canceled);
            },
            "Expected all queued fan-out children to be canceled without recursive cancellation.",
            timeout: TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ExecuteParallelBranchesWithSequentialWorkflowStructure()
    {
        var completed = new ConcurrentBag<string>();
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.branch.collect"),
                (_, _, _) =>
                {
                    completed.Add("collect");
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWork(
                WorkDefinition.Create("sample.branch.normalize"),
                (_, _, _) =>
                {
                    completed.Add("normalize");
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWork(
                WorkDefinition.Create("sample.branch.render"),
                (_, _, _) =>
                {
                    completed.Add("render");
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWork(
                WorkDefinition.Create("sample.branch.publish"),
                (_, _, _) =>
                {
                    completed.Add("publish");
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.parallel.branches"),
                workflow => workflow
                    .RunParallel("fan-out", parallel => parallel
                        .Branch("documents", branch => branch
                            .DispatchWork("collect", Work("sample.branch.collect"))
                            .DispatchWork("normalize", Work("sample.branch.normalize")))
                        .Branch("publishing", branch => branch
                            .RunParallel("replicate", replicate => replicate
                                .DispatchWork("render", Work("sample.branch.render"))
                                .DispatchWork("publish", Work("sample.branch.publish")))))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.parallel.branches",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(
            ["collect", "normalize", "publish", "render"],
            completed.OrderBy(static item => item, StringComparer.Ordinal).ToArray());
        Assert.NotNull(completion.Run);
        var run = completion.Run!;
        Assert.Equal(WorkflowRunStatus.Completed, run.Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "fan-out").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "documents").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "publishing").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "replicate").Status);
        Assert.Equal(4, run.Steps.Single(step => step.Name == "fan-out").WorkerIds.Count);
        Assert.Equal(2, run.Steps.Single(step => step.Name == "documents").WorkerIds.Count);
        Assert.Equal(2, run.Steps.Single(step => step.Name == "publishing").WorkerIds.Count);
        Assert.Equal(2, run.Steps.Single(step => step.Name == "replicate").WorkerIds.Count);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "join").Status);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task PreserveSiblingAcrossBranchJoin(bool durable, bool joinedBranchFirst, bool cancel)
    {
        var services = new ServiceCollection();
        if (durable)
        {
            services.AddSingleton<IWorkPersistenceStore>(new TestWorkflowPersistenceStore());
        }

        void Configure(IWorkConfigurationBuilder configuration)
        {
            if (durable)
            {
                configuration.QueueDurably();
            }
        }

        const string name = "branch-scope";
        var attempts = new ConcurrentQueue<WorkerId>();
        var localCalls = 0;
        var downstream = 0;
        services.AddWorkableSystem(durable ? "workflow-tests" : null, builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(WorkDefinition.Create("flaky"), (context, _, _) =>
            {
                attempts.Enqueue(context.WorkerId);
                return Task.FromResult(attempts.Count == 1
                    ? WorkExecutionResult.Failure([WorkMessage.Error("retry", "Retry me.")])
                    : WorkExecutionResult.Success());
            }, Configure);
            builder.AddWork(WorkDefinition.Create("local"), (_, _, _) =>
            {
                Interlocked.Increment(ref localCalls);
                return Task.FromResult(WorkExecutionResult.Success());
            }, Configure);
            builder.AddWork(WorkDefinition.Create("publish"), (_, _, _) =>
            {
                Interlocked.Increment(ref downstream);
                return Task.FromResult(WorkExecutionResult.Success());
            }, Configure);
            builder.AddWorkflow(WorkflowDefinition.Create(name, coordination: durable
                ? WorkflowCoordinationConfiguration.Durable
                : WorkflowCoordinationConfiguration.Default),
                workflow => workflow.RunParallel("parallel", parallel =>
                {
                    void Joined() => parallel.Branch("joined", branch => branch
                        .DispatchWork("ready", WorkDefinition.Create("local")).Join("local-join"));
                    if (joinedBranchFirst)
                    {
                        Joined();
                    }

                    parallel.DispatchWork("sibling", WorkDefinition.Create("flaky"));
                    if (!joinedBranchFirst)
                    {
                        Joined();
                    }
                }).Join("outer-join").DispatchWork("publish", WorkDefinition.Create("publish")));
        });

        await using var provider = services.BuildServiceProvider();
        var system = Assert.IsType<InMemoryWorkSystem>(provider.GetRequiredService<IWorkSystemRegistry>().Default);
        await system.Start();
        var context = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var handle = await system.WorkflowRuntime.Start(name, context);
        var run = handle.RunId!.Value;
        await TestEventually.Until(() => system.WorkflowRuntime.Get(run)?.Status != WorkflowRunStatus.Running,
            "Expected the failed sibling to block the outer join.");
        Assert.Equal(WorkflowRunStatus.Blocked, system.WorkflowRuntime.Get(run)!.Status);
        Assert.Equal(0, downstream);
        var id = Assert.Single(attempts);
        var adapter = new WorkflowRunViewAdapter();
        var detail = await adapter.Run(system, context, run);
        Assert.Equal(1, detail!.OutstandingChildren.ByState[WorkerState.Failed]);
        Assert.Equal(1, Assert.Single((await adapter.Runs(system, context)).Runs).OutstandingChildren.Total);
        Assert.Equal(id.Value, Assert.Single(detail.Steps.Single(step => step.Name == "outer-join").ChildWorkerIds));
        var local = detail.Steps.Single(step => step.Name == "parallel").Steps.Single(step => step.Name == "joined");
        Assert.Empty(local.Steps.Single(step => step.Name == "local-join").ChildWorkerIds);

        if (cancel)
        {
            Assert.True((await system.WorkflowRuntime.Execute(run, WorkflowAction.Cancel, context)).IsAccepted);
            Assert.Equal(WorkerState.Canceled, (await system.Query.Worker(id))!.State);
            Assert.Equal(WorkflowRunStatus.Canceled, system.WorkflowRuntime.Get(run)!.Status);
        }
        else
        {
            Assert.True((await system.Workers.Execute((await system.Query.Worker(id))!.Version, WorkAction.Start)).IsAccepted);
            await TestEventually.Until(() => system.WorkflowRuntime.Get(run)?.Status == WorkflowRunStatus.Completed,
                "Expected a successful retry to unblock the outer join.");
        }

        Assert.Equal(cancel ? new[] { id } : new[] { id, id }, attempts.ToArray());
        Assert.Equal(1, localCalls);
        Assert.Equal(cancel ? 0 : 1, downstream);
        await system.Stop();
    }

    [Fact]
    public async Task ExecuteParallelBranchBodiesConcurrently()
    {
        var alphaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaAfterProcessed = new ConcurrentBag<string>();
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.branch.alpha.load"),
                async (_, _, cancellationToken) =>
                {
                    alphaStarted.TrySetResult();
                    await alphaRelease.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success(
                        WorkOutput.FromValue(new DispatchEachSourceOutput([new DispatchEachItem("alpha")])));
                });
            builder.AddWork(
                WorkDefinition.Create("sample.branch.alpha.after"),
                (_, input, _) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    alphaAfterProcessed.Add(item.Id);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWork(
                WorkDefinition.Create("sample.branch.beta"),
                (_, _, _) =>
                {
                    betaStarted.TrySetResult();
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.parallel.branch-bodies"),
                workflow => workflow
                    .RunParallel("fan-out", parallel => parallel
                        .Branch("alpha", branch =>
                        {
                            var load = branch.DispatchWork<DispatchEachSourceOutput>(
                                "alpha-load",
                                Work("sample.branch.alpha.load"));
                            branch.DispatchEach(
                                "alpha-after",
                                load,
                                Work("sample.branch.alpha.after"),
                                output => output.Items);
                        })
                        .Branch("beta", branch => branch
                            .DispatchWork("beta-work", Work("sample.branch.beta"))))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.parallel.branch-bodies",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await alphaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await betaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var runningRun = system.WorkflowRuntime.Get(handle.RunId!.Value);
        Assert.NotNull(runningRun);
        Assert.Equal(WorkflowStepRunStatus.Running, runningRun!.Steps.Single(step => step.Name == "alpha").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, runningRun.Steps.Single(step => step.Name == "beta").Status);

        alphaRelease.TrySetResult();
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(["alpha"], alphaAfterProcessed.ToArray());
        Assert.NotNull(completion.Run);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Run!.Status);
    }

    [Fact]
    public async Task ScopeJoinInsideParallelBranchToBranchChildren()
    {
        var betaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaAfterStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.branch.alpha.before-join"),
                async (_, _, cancellationToken) =>
                {
                    await betaStarted.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWork(
                WorkDefinition.Create("sample.branch.alpha.after-join"),
                (_, _, _) =>
                {
                    alphaAfterStarted.TrySetResult();
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWork(
                WorkDefinition.Create("sample.branch.beta.slow"),
                async (_, _, cancellationToken) =>
                {
                    betaStarted.TrySetResult();
                    await betaRelease.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.parallel.branch-local-join"),
                workflow => workflow
                    .RunParallel("fan-out", parallel => parallel
                        .Branch("alpha", branch => branch
                            .DispatchWork("alpha-before", Work("sample.branch.alpha.before-join"))
                            .Join("alpha-join")
                            .DispatchWork("alpha-after", Work("sample.branch.alpha.after-join")))
                        .Branch("beta", branch => branch
                            .DispatchWork("beta-slow", Work("sample.branch.beta.slow"))))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.parallel.branch-local-join",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await betaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await alphaAfterStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(handle.WaitForCompletion().IsCompleted);

        betaRelease.TrySetResult();
        var completion = await handle.WaitForCompletion();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.NotNull(completion.Run);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Run!.Status);
    }

    [Fact]
    public async Task WaitAtJoinUntilParallelChildrenComplete()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quickCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.quick"),
                async (_, _, _) =>
                {
                    quickCompleted.TrySetResult();
                    await Task.Yield();
                    return WorkExecutionResult.Success();
                });
            builder.AddWork(
                WorkDefinition.Create("sample.slow"),
                async (_, _, cancellationToken) =>
                {
                    slowStarted.TrySetResult();
                    await slowRelease.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.parallel.join"),
                workflow => workflow
                    .RunParallel("dispatch", parallel => parallel
                        .DispatchWork("quick", Work("sample.quick"))
                        .DispatchWork("slow", Work("sample.slow")))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.parallel.join",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await slowStarted.Task.WaitAsync(CancellationToken.None);
        await quickCompleted.Task.WaitAsync(CancellationToken.None);

        await TestEventually.Until(() =>
        {
            var run = system.WorkflowRuntime.Get(handle.RunId!.Value);
            return run is not null &&
                run.Status == WorkflowRunStatus.Running &&
                run.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Running;
        }, "Expected the join step to begin and wait while the slow child was still running.");

        var waitTask = handle.WaitForCompletion();
        Assert.False(waitTask.IsCompleted);

        slowRelease.TrySetResult();
        var completion = await waitTask;

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.NotNull(completion.Run);
        var run = completion.Run!;
        Assert.Equal(WorkflowRunStatus.Completed, run.Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "dispatch").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "join").Status);
    }

    [Fact]
    public async Task BlockWorkflowWhenJoinObservesFailedChild()
    {
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.good"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
            builder.AddWork(
                WorkDefinition.Create("sample.bad"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Failure([WorkMessage.Error("sample.child.failed", "Child failed.")])));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.parallel.failure"),
                workflow => workflow
                    .RunParallel("dispatch", parallel => parallel
                        .DispatchWork("good", Work("sample.good"))
                        .DispatchWork("bad", Work("sample.bad")))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.parallel.failure",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        WorkflowRunSnapshot? run = null;
        await TestEventually.Until(
            () =>
            {
                run = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return run?.Status == WorkflowRunStatus.Blocked;
            },
            "Expected the workflow to block when a joined child failed.");

        Assert.NotNull(run);
        Assert.Equal(WorkflowRunStatus.Blocked, run!.Status);
        Assert.Equal(WorkflowStepRunStatus.Running, run.Steps.Single(step => step.Name == "join").Status);
        Assert.Contains(run.Messages, message => message.Code == "workable.workflow.child_completion_unsuccessful");
        Assert.DoesNotContain(run.Messages, message => message.Code == "sample.child.failed");
    }

    [Fact]
    public async Task FailWorkflowWhenChildDispatchIsRejected()
    {
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.dispatch.missing-child"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.missing")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.dispatch.missing-child",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.False(completion.IsCompletedSuccessfully);
        Assert.NotNull(completion.Run);
        var run = completion.Run!;
        Assert.Equal(WorkflowRunStatus.Failed, run.Status);
        Assert.Equal(WorkflowStepRunStatus.Failed, run.Steps.Single(step => step.Name == "dispatch").Status);
        Assert.Contains(
            completion.Messages,
            message => message.Code == "workable.workflow.child_dispatch_rejected");
    }

    [Fact]
    public async Task BlockWorkflowWhenTrailingChildCompletesUnsuccessfullyWithoutJoin()
    {
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.fail"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Failure([WorkMessage.Error("sample.fail", "Child failed.")])));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.trailing.failure"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.fail")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.trailing.failure",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        WorkflowRunSnapshot? run = null;
        await TestEventually.Until(
            () =>
            {
                run = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return run?.Status == WorkflowRunStatus.Blocked;
            },
            "Expected the workflow to block when a trailing child failed.");

        Assert.NotNull(run);
        Assert.Equal(WorkflowRunStatus.Blocked, run!.Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "dispatch").Status);
        Assert.Contains(
            run.Messages,
            message => message.Code == "workable.workflow.child_completion_unsuccessful");
        Assert.DoesNotContain(run.Messages, message => message.Code == "sample.fail");
    }

    [Fact]
    public async Task RejectNonDurableWorkflowThatDispatchesDurableWork()
    {
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.durable"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                configuration => configuration
                    .CoordinatePersistently()
                    .QueueDurably());
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.invalid.durable-child"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.durable")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.invalid.durable-child",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.False(handle.StartOutcome.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Invalid, completion.Status);
        Assert.Contains(
            handle.StartOutcome.Messages,
            message => message.Code == "workable.workflow.child_durability_requires_durable_workflow");
    }

    [Fact]
    public async Task RejectNonDurableWorkflowBeforeItsFanOutCanQueueOrphanedDurableChildren()
    {
        var calls = 0;
        using var provider = new ServiceCollection().AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(WorkDefinition.Create("sample.load"), (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(WorkExecutionResult.Success(WorkOutput.FromJson("""{"items":[{"id":"one"}]}""")));
            });
            builder.AddWork(WorkDefinition.Create("sample.durable"), (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                c => c.CoordinatePersistently().QueueDurably());
            builder.AddWorkflow(WorkflowDefinition.Create("workflow.invalid.fan-out"), workflow =>
            {
                var source = workflow.DispatchWork<DispatchEachSourceOutput>("load", Work("sample.load"));
                workflow.DispatchEach("send", source, Work("sample.durable"), output => output.Items);
            });
        }).BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        try
        {
            var handle = await system.WorkflowRuntime.Start("workflow.invalid.fan-out",
                WorkRequestContext.Create(WorkInvocationChannel.InProcess));
            Assert.False(handle.StartOutcome.IsAccepted);
            Assert.Contains(handle.StartOutcome.Messages, m => m.Code == "workable.workflow.child_durability_requires_durable_workflow");
            Assert.Equal(0, calls);
        }
        finally { await system.Stop(); }
    }

    [Fact]
    public async Task RejectNonDurableWorkflowThatDispatchesDurableWorkInsideBranch()
    {
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.branch.durable"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                configuration => configuration
                    .CoordinatePersistently()
                    .QueueDurably());
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.invalid.branch-durable-child"),
                workflow => workflow.RunParallel("fan-out", parallel => parallel
                    .Branch("documents", branch => branch
                        .DispatchWork("dispatch", Work("sample.branch.durable")))));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.invalid.branch-durable-child",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.False(handle.StartOutcome.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Invalid, completion.Status);
        Assert.Contains(
            handle.StartOutcome.Messages,
            message => message.Code == "workable.workflow.child_durability_requires_durable_workflow");
    }

    [Fact]
    public async Task RejectDurableWorkflowWhenNoPersistenceStoreIsRegistered()
    {
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.dispatch"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow.DispatchWork("dispatch", Work("sample.dispatch")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.False(handle.StartOutcome.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Invalid, completion.Status);
        Assert.Contains(
            handle.StartOutcome.Messages,
            message => message.Code == "workable.workflow.coordination.persistence_store_required");
    }

    [Fact]
    public async Task ExecuteDurableWorkflowAndAutoUpgradeChildDispatchToDurableQueueing()
    {
        var ran = 0;
        var store = new TestWorkflowPersistenceStore();
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.dispatch"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref ran);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.dispatch",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow.DispatchWork("dispatch", Work("sample.dispatch")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable.dispatch",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(handle.StartOutcome.IsAccepted);
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(1, Volatile.Read(ref ran));
        Assert.Single(store.Enqueued);
        Assert.True(store.Enqueued[0].Configuration.Coordination.IsDurabilityEnabled);
        Assert.NotNull(store.GetWorkflowRun(handle.RunId!.Value));
        Assert.DoesNotContain(handle.RunId.Value, store.DeletedWorkflowRuns);

        // Restore the queue as it stood after the receipt committed but before cleanup.
        await system.Stop();
        var child = Assert.Single(store.Enqueued).WorkerId;
        Assert.Contains(child, store.DeletedFinalWorkers);
        store.DeletedFinalWorkers.Clear();
        store.Requeue(child);
        store.RequireWorkflowReadBeforeNextClaim();
        using var replacement = services.BuildServiceProvider();
        var recovered = GetNamedSystem(replacement, "workflow-tests");
        await recovered.Start();
        await TestEventually.Until(async () => !await store.DurableWorkerExists(child));
        Assert.Null(await recovered.Query.Worker(child));
        Assert.Equal(1, Volatile.Read(ref ran));
        await recovered.Stop();
    }

    [Fact]
    public async Task ExecuteDurableParallelBranchesWithSequentialWorkflowStructure()
    {
        var completed = new ConcurrentBag<string>();
        var store = new TestWorkflowPersistenceStore();
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.collect"),
                (_, _, _) =>
                {
                    completed.Add("collect");
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.normalize"),
                (_, _, _) =>
                {
                    completed.Add("normalize");
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.render"),
                (_, _, _) =>
                {
                    completed.Add("render");
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.publish"),
                (_, _, _) =>
                {
                    completed.Add("publish");
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.parallel.branches",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .RunParallel("fan-out", parallel => parallel
                        .Branch("documents", branch => branch
                            .DispatchWork("collect", Work("sample.durable.branch.collect"))
                            .DispatchWork("normalize", Work("sample.durable.branch.normalize")))
                        .Branch("publishing", branch => branch
                            .RunParallel("replicate", replicate => replicate
                                .DispatchWork("render", Work("sample.durable.branch.render"))
                                .DispatchWork("publish", Work("sample.durable.branch.publish")))))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable.parallel.branches",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.True(handle.StartOutcome.IsAccepted);
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(
            ["collect", "normalize", "publish", "render"],
            completed.OrderBy(static item => item, StringComparer.Ordinal).ToArray());
        Assert.Equal(4, store.Enqueued.Count);
        Assert.All(store.Enqueued, request => Assert.True(request.Configuration.Coordination.IsDurabilityEnabled));
        Assert.NotNull(completion.Run);
        var run = completion.Run!;
        Assert.Equal(WorkflowRunStatus.Completed, run.Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "fan-out").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "documents").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "publishing").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "replicate").Status);
        Assert.Equal(4, run.Steps.Single(step => step.Name == "fan-out").WorkerIds.Count);
        Assert.Equal(2, run.Steps.Single(step => step.Name == "documents").WorkerIds.Count);
        Assert.Equal(2, run.Steps.Single(step => step.Name == "publishing").WorkerIds.Count);
        Assert.Equal(2, run.Steps.Single(step => step.Name == "replicate").WorkerIds.Count);
        Assert.Equal(WorkflowStepRunStatus.Completed, run.Steps.Single(step => step.Name == "join").Status);
    }

    [Fact]
    public async Task ExecuteDurableParallelBranchBodiesConcurrently()
    {
        var alphaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaAfterProcessed = new ConcurrentBag<string>();
        var store = new TestWorkflowPersistenceStore();
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.alpha.load"),
                async (_, _, cancellationToken) =>
                {
                    alphaStarted.TrySetResult();
                    await alphaRelease.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success(
                        WorkOutput.FromValue(new DispatchEachSourceOutput([new DispatchEachItem("alpha")])));
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.alpha.after"),
                (_, input, _) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    alphaAfterProcessed.Add(item.Id);
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.beta"),
                (_, _, _) =>
                {
                    betaStarted.TrySetResult();
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.parallel.branch-bodies",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .RunParallel("fan-out", parallel => parallel
                        .Branch("alpha", branch =>
                        {
                            var load = branch.DispatchWork<DispatchEachSourceOutput>(
                                "alpha-load",
                                Work("sample.durable.branch.alpha.load"));
                            branch.DispatchEach(
                                "alpha-after",
                                load,
                                Work("sample.durable.branch.alpha.after"),
                                output => output.Items);
                        })
                        .Branch("beta", branch => branch
                            .DispatchWork("beta-work", Work("sample.durable.branch.beta"))))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable.parallel.branch-bodies",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await alphaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await betaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var runningRun = system.WorkflowRuntime.Get(handle.RunId!.Value);
        Assert.NotNull(runningRun);
        Assert.Equal(WorkflowStepRunStatus.Running, runningRun!.Steps.Single(step => step.Name == "alpha").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, runningRun.Steps.Single(step => step.Name == "beta").Status);

        alphaRelease.TrySetResult();
        var completion = await handle.WaitForCompletion();

        Assert.True(handle.StartOutcome.IsAccepted);
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(["alpha"], alphaAfterProcessed.ToArray());
        Assert.Equal(3, store.Enqueued.Count);
        Assert.NotNull(completion.Run);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Run!.Status);
    }

    [Fact]
    public async Task ScopeDurableJoinInsideParallelBranchToBranchChildren()
    {
        var betaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaAfterStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new TestWorkflowPersistenceStore();
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.alpha.before-join"),
                async (_, _, cancellationToken) =>
                {
                    await betaStarted.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.alpha.after-join"),
                (_, _, _) =>
                {
                    alphaAfterStarted.TrySetResult();
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.durable.branch.beta.slow"),
                async (_, _, cancellationToken) =>
                {
                    betaStarted.TrySetResult();
                    await betaRelease.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.parallel.branch-local-join",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .RunParallel("fan-out", parallel => parallel
                        .Branch("alpha", branch => branch
                            .DispatchWork("alpha-before", Work("sample.durable.branch.alpha.before-join"))
                            .Join("alpha-join")
                            .DispatchWork("alpha-after", Work("sample.durable.branch.alpha.after-join")))
                        .Branch("beta", branch => branch
                            .DispatchWork("beta-slow", Work("sample.durable.branch.beta.slow"))))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable.parallel.branch-local-join",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await betaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await alphaAfterStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(handle.WaitForCompletion().IsCompleted);

        betaRelease.TrySetResult();
        var completion = await handle.WaitForCompletion();

        Assert.True(handle.StartOutcome.IsAccepted);
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.NotNull(completion.Run);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Run!.Status);
    }

    [Fact]
    public async Task KeepDurableRunWhenTrailingChildCompletesUnsuccessfullyWithoutJoin()
    {
        var store = new TestWorkflowPersistenceStore();
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.fail"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Failure([WorkMessage.Error("sample.fail", "Child failed.")])),
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.trailing.failure",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow.DispatchWork("dispatch", Work("sample.fail")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable.trailing.failure",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        WorkflowRunSnapshot? run = null;
        await TestEventually.Until(
            () =>
            {
                run = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return run?.Status == WorkflowRunStatus.Blocked;
            },
            "Expected the durable workflow to block when a trailing child failed.",
            timeout: TimeSpan.FromSeconds(15));

        Assert.Equal(WorkflowRunStatus.Blocked, run!.Status);
        Assert.Contains(run.Messages, message => message.Code == "workable.workflow.child_completion_unsuccessful");
        Assert.DoesNotContain(run.Messages, message => message.Code == "sample.fail");
        Assert.DoesNotContain(handle.RunId!.Value, store.DeletedWorkflowRuns);
    }

    [Fact]
    public async Task DeleteDurableRunWhenWorkflowTargetsMissingChildWork()
    {
        var store = new TestWorkflowPersistenceStore();
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.missing-child",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow.DispatchWork("dispatch", Work("sample.missing")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable.missing-child",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.False(completion.IsCompletedSuccessfully);
        Assert.Equal(WorkflowRunStatus.Failed, completion.Status);
        Assert.Contains(
            completion.Messages,
            message => message.Code == "workable.workflow.execution_exception");
        await TestEventually.Until(
            () => store.DeletedWorkflowRuns.Contains(handle.RunId!.Value),
            "Expected the failed durable workflow run to be deleted after completion was observed.",
            timeout: TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RejectDurableWorkflowWhenSystemIsUnnamed()
    {
        var store = new TestWorkflowPersistenceStore();
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.dispatch"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.dispatch",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow.DispatchWork("dispatch", Work("sample.dispatch")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable.dispatch",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();

        Assert.False(handle.StartOutcome.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Invalid, completion.Status);
        Assert.Contains(
            handle.StartOutcome.Messages,
            message => message.Code == "workable.workflow.coordination.named_system_required");
    }

    [Fact]
    public async Task RecoverDurableWorkflowRunAndReconnectReplayedChildWorkers()
    {
        var store = new TestWorkflowPersistenceStore();
        var holdChildren = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstProvider = CreateDurableParallelWorkflowProvider(
            store,
            cancellationToken => holdChildren.Task.WaitAsync(cancellationToken),
            cancellationToken => holdChildren.Task.WaitAsync(cancellationToken));
        var firstSystem = GetNamedSystem(firstProvider, "workflow-tests");
        await firstSystem.Start();

        var handle = await firstSystem.WorkflowRuntime.Start(
            "workflow.durable.parallel",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        WorkflowRunSnapshot? interruptedRun = null;
        await TestEventually.Until(
            () =>
            {
                interruptedRun = firstSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return interruptedRun is not null &&
                    interruptedRun.Steps.Single(step => step.Name == "dispatch").WorkerIds.Count == 2 &&
                    interruptedRun.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Running;
            },
            "Expected the durable workflow to persist both child workers and begin waiting at the join step.");

        var workerIds = interruptedRun!.Steps.Single(step => step.Name == "dispatch").WorkerIds;
        await StopWithTimeout(firstSystem, TimeSpan.FromSeconds(2));
        var canceled = await handle.WaitForCompletion();
        Assert.Equal(WorkflowRunStatus.Canceled, canceled.Status);
        foreach (var workerId in workerIds)
        {
            store.Requeue(workerId);
        }

        var resumedChildren = 0;
        using var secondProvider = CreateDurableParallelWorkflowProvider(
            store,
            _ =>
            {
                Interlocked.Increment(ref resumedChildren);
                return Task.CompletedTask;
            },
            _ =>
            {
                Interlocked.Increment(ref resumedChildren);
                return Task.CompletedTask;
            });
        var secondSystem = GetNamedSystem(secondProvider, "workflow-tests");
        await secondSystem.Start();

        await TestEventually.Until(
            () =>
            {
                var recovered = secondSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return recovered is not null && recovered.Status == WorkflowRunStatus.Completed;
            },
            "Expected the recovered durable workflow to resume after replay and complete.",
            timeout: TimeSpan.FromSeconds(15));

        var completion = secondSystem.WorkflowRuntime.Get(handle.RunId!.Value)
            ?? throw new InvalidOperationException("Expected recovered workflow run.");

        Assert.Equal(WorkflowStepRunStatus.Completed, completion.Steps.Single(step => step.Name == "dispatch").Status);
        Assert.Equal(WorkflowStepRunStatus.Completed, completion.Steps.Single(step => step.Name == "join").Status);
        Assert.Equal(2, Volatile.Read(ref resumedChildren));
        Assert.All(store.Enqueued, request => Assert.True(request.Configuration.Coordination.IsDurabilityEnabled));
        Assert.NotNull(store.GetWorkflowRun(handle.RunId!.Value));
        Assert.DoesNotContain(handle.RunId.Value, store.DeletedWorkflowRuns);
        Assert.Equal(2, store.WorkflowInitializations.Count);
        Assert.Single(
            store.WorkflowInitializations
                .Select(initialization => initialization.WorkSystemName)
                .Distinct());
        Assert.All(
            store.WorkflowInitializations,
            initialization => Assert.Equal("workflow-tests", initialization.WorkSystemName));
    }

    [Fact]
    public async Task RecoverDurableWorkflowGroupsAsynchronouslyFromPersistedActor()
    {
        var store = new TestWorkflowPersistenceStore();
        var holdChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGroups = new AsyncTrackingWorkflowGroupProvider("durable-user", "workflow.operators");
        using var firstProvider = CreateAuthorizedDurableWorkflowProvider(
            store,
            firstGroups,
            cancellationToken => holdChild.Task.WaitAsync(cancellationToken));
        var firstSystem = GetNamedSystem(firstProvider, "workflow-tests");
        await firstSystem.Start();

        var requestContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("durable-user"),
            isAuthenticated: true);
        var handle = await firstSystem.WorkflowRuntime.Start(
            "workflow.durable.authorized",
            requestContext);

        WorkerId workerId = default;
        await TestEventually.Until(
            () =>
            {
                var run = firstSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                var childIds = run?.Steps.Single(step => step.Name == "dispatch").WorkerIds;
                if (childIds?.Count != 1)
                {
                    return false;
                }

                workerId = childIds.Single();
                return true;
            },
            "Expected the authorized durable workflow to persist its child worker.");

        var persisted = store.GetWorkflowRun(handle.RunId!.Value)
            ?? throw new InvalidOperationException("Expected persisted workflow run.");
        Assert.Null(persisted.RequestContext.Authorization);
        Assert.Equal("durable-user", persisted.RequestContext.Actor.Id);

        await StopWithTimeout(firstSystem, TimeSpan.FromSeconds(2));
        store.Requeue(workerId);

        var secondGroups = new AsyncTrackingWorkflowGroupProvider("durable-user", "workflow.operators");
        using var secondProvider = CreateAuthorizedDurableWorkflowProvider(
            store,
            secondGroups,
            _ => Task.CompletedTask);
        var secondSystem = GetNamedSystem(secondProvider, "workflow-tests");
        await secondSystem.Start();

        await TestEventually.Until(
            () => secondSystem.WorkflowRuntime.Get(handle.RunId!.Value)?.Status == WorkflowRunStatus.Completed,
            "Expected background recovery to resolve the persisted actor's groups and complete.",
            timeout: TimeSpan.FromSeconds(15));

        Assert.Contains(
            secondGroups.Calls,
            call => call.ActorId == "durable-user" && call.SystemName == "workflow-tests");
        Assert.Single(firstGroups.Calls, call => call.ActorId == "durable-user");
    }

    [Fact]
    public async Task RetryTransientAuthorizationFailureWhileRecoveringDurableWorkflow()
    {
        var store = new TestWorkflowPersistenceStore();
        var holdChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstProvider = CreateAuthorizedDurableWorkflowProvider(
            store,
            new AsyncTrackingWorkflowGroupProvider("durable-user", "workflow.operators"),
            cancellationToken => holdChild.Task.WaitAsync(cancellationToken));
        var firstSystem = GetNamedSystem(firstProvider, "workflow-tests");
        await firstSystem.Start();
        var requestContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("durable-user"),
            isAuthenticated: true);
        var handle = await firstSystem.WorkflowRuntime.Start("workflow.durable.authorized", requestContext);
        WorkerId workerId = default;
        await TestEventually.Until(
            () =>
            {
                var workerIds = firstSystem.WorkflowRuntime.Get(handle.RunId!.Value)?.Steps.Single().WorkerIds;
                if (workerIds?.Count != 1)
                {
                    return false;
                }

                workerId = workerIds.Single();
                return true;
            },
            "Expected the first durable workflow host to persist its child.");
        await StopWithTimeout(firstSystem, TimeSpan.FromSeconds(2));
        store.Requeue(workerId);

        var transientGroups = new TransientWorkflowGroupProvider(
            "durable-user",
            "workflow.operators",
            failuresBeforeSuccess: 2);
        using var secondProvider = CreateAuthorizedDurableWorkflowProvider(
            store,
            transientGroups,
            _ => Task.CompletedTask);
        var secondSystem = GetNamedSystem(secondProvider, "workflow-tests");
        await secondSystem.Start();

        await TestEventually.Until(
            () => secondSystem.WorkflowRuntime.Get(handle.RunId!.Value)?.Status == WorkflowRunStatus.Completed,
            "Expected durable recovery to retry the transient authorization lookup.",
            timeout: TimeSpan.FromSeconds(15));

        var recovered = secondSystem.WorkflowRuntime.Get(handle.RunId!.Value);
        Assert.NotNull(recovered);
        Assert.True(transientGroups.CallCount >= 3);
        Assert.DoesNotContain(
            recovered.Messages,
            message => message.Text.Contains(TransientWorkflowGroupProvider.SensitiveFailureText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartDoesNotInitializeWorkflowPersistenceWhenOnlyNonDurableWorkflowsExist()
    {
        var store = new TestWorkflowPersistenceStore();
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.dispatch"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.non-durable"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.dispatch")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");

        await system.Start();

        Assert.Empty(store.WorkflowInitializations);
    }

    [Fact]
    public async Task RecoverDurableWorkflowRunAndOnlyReplayOutstandingParallelChildren()
    {
        var store = new TestWorkflowPersistenceStore();
        using var firstProvider = CreateDurableParallelWorkflowProvider(
            store,
            _ => Task.CompletedTask,
            cancellationToken => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        var firstSystem = GetNamedSystem(firstProvider, "workflow-tests");
        await firstSystem.Start();

        var handle = await firstSystem.WorkflowRuntime.Start(
            "workflow.durable.parallel",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        WorkflowRunSnapshot? interruptedRun = null;
        await TestEventually.Until(
            () =>
            {
                interruptedRun = firstSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return interruptedRun is not null &&
                    interruptedRun.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Running &&
                    interruptedRun.Steps.Single(step => step.Name == "join").WorkerIds.Count == 1;
            },
            "Expected the durable workflow join step to retain only the unfinished child worker before shutdown.",
            timeout: TimeSpan.FromSeconds(15));

        var remainingWorkerId = interruptedRun!.Steps.Single(step => step.Name == "join").WorkerIds.Single();
        var remainingRequest = store.Enqueued.Single(request => request.WorkerId == remainingWorkerId);

        // Receipt persistence captures the run before shutdown and serializes it later.
        var run = Assert.IsType<WorkflowRunState>(await firstSystem.WorkflowRuntime.GetVisibleState(
            handle.RunId!.Value, WorkRequestContext.Create(WorkInvocationChannel.InProcess)));
        Func<WorkflowRunPersistenceRecord> pendingReceipt = () => run.ToPersistenceRecord("workflow-tests");
        await StopWithTimeout(firstSystem, TimeSpan.FromSeconds(2));
        var canceled = await handle.WaitForCompletion();
        Assert.Equal(WorkflowRunStatus.Canceled, canceled.Status);
        Assert.Equal(WorkflowRunStatus.Canceled, run.GetStatus());
        var persistence = new WorkflowPersistenceCoordinator(store, "workflow-tests");
        await persistence.UpsertRunCoalesced(handle.RunId.Value, pendingReceipt, CancellationToken.None);
        var recovery = Assert.IsType<WorkflowRunPersistenceRecord>(store.GetWorkflowRun(handle.RunId.Value));
        Assert.Equal(WorkflowRunStatus.Running, recovery.Status);
        Assert.Null(recovery.CompletedAt);
        Assert.Equal(remainingWorkerId, Assert.Single(recovery.Steps.Single(step => step.Name == "join").WorkerIds));
        Assert.Equal("sample.alpha", Assert.Single(recovery.ChildReceipts).DefinitionName);
        store.Requeue(remainingWorkerId);
        store.RequireWorkflowReadBeforeNextClaim();

        var resumedAlpha = 0;
        var resumedBeta = 0;
        using var secondProvider = CreateDurableParallelWorkflowProvider(
            store,
            _ =>
            {
                Interlocked.Increment(ref resumedAlpha);
                return Task.CompletedTask;
            },
            _ =>
            {
                Interlocked.Increment(ref resumedBeta);
                return Task.CompletedTask;
            });
        var secondSystem = GetNamedSystem(secondProvider, "workflow-tests");
        await secondSystem.Start();

        await TestEventually.Until(
            () =>
            {
                var recovered = secondSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return recovered is not null && recovered.Status == WorkflowRunStatus.Completed;
            },
            "Expected the recovered durable workflow to resume only the unfinished child and complete.",
            timeout: TimeSpan.FromSeconds(15));

        Assert.Equal("sample.beta", remainingRequest.Definition.Name);
        Assert.Equal(0, Volatile.Read(ref resumedAlpha));
        Assert.Equal(1, Volatile.Read(ref resumedBeta));
    }

    [Fact]
    public async Task RecoverDurableWorkflowRunAndDispatchLaterBoundStepWithWorkflowInput()
    {
        var store = new TestWorkflowPersistenceStore();
        using var firstProvider = CreateDurableWorkflowInputRecoveryProvider(
            store,
            cancellationToken => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken),
            _ => throw new InvalidOperationException("Archive should not run before restart."));
        var firstSystem = GetNamedSystem(firstProvider, "workflow-tests");
        await firstSystem.Start();
        var input = WorkInput.FromValue(new WorkflowInputPayload("durable-recovered"));

        var handle = await firstSystem.WorkflowRuntime.Start(
            "workflow.durable.workflow-input.recovery",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            input);

        WorkflowRunSnapshot? interruptedRun = null;
        await TestEventually.Until(
            () =>
            {
                interruptedRun = firstSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return interruptedRun is not null &&
                    interruptedRun.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Running;
            },
            "Expected the durable workflow to wait at the join before restart.",
            timeout: TimeSpan.FromSeconds(15));

        var blockerWorkerId = interruptedRun!.Steps.Single(step => step.Name == "join").WorkerIds.Single();
        await StopWithTimeout(firstSystem, TimeSpan.FromSeconds(2));
        var canceled = await handle.WaitForCompletion();
        Assert.Equal(WorkflowRunStatus.Canceled, canceled.Status);
        store.Requeue(blockerWorkerId);

        WorkInput? archiveInput = null;
        using var secondProvider = CreateDurableWorkflowInputRecoveryProvider(
            store,
            _ => Task.CompletedTask,
            input => archiveInput = input);
        var secondSystem = GetNamedSystem(secondProvider, "workflow-tests");
        await secondSystem.Start();

        await TestEventually.Until(
            () =>
            {
                var recovered = secondSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return recovered is not null && recovered.Status == WorkflowRunStatus.Completed;
            },
            "Expected the recovered durable workflow to dispatch the bound archive step and complete.",
            timeout: TimeSpan.FromSeconds(15));

        Assert.NotNull(archiveInput);
        var payload = archiveInput!.ToValue<WorkflowInputPayload>()
            ?? throw new InvalidOperationException("Expected archive input payload.");
        Assert.Equal("durable-recovered", payload.ExternalKey);
        Assert.Contains(
            archiveInput.Identifiers!,
            identifier => identifier.Type == "workflow-run" && identifier.Value == handle.RunId!.Value.ToString());
    }

    [Fact]
    public async Task RecoverDurableDispatchEachRunAndOnlyReplayOutstandingExpandedChildren()
    {
        var store = new TestWorkflowPersistenceStore();
        using var firstProvider = CreateDurableDispatchEachWorkflowProvider(
            store,
            _ => Task.CompletedTask,
            (itemId, cancellationToken) => string.Equals(itemId, "alpha", StringComparison.Ordinal)
                ? Task.CompletedTask
                : Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        var firstSystem = GetNamedSystem(firstProvider, "workflow-tests");
        await firstSystem.Start();

        var handle = await firstSystem.WorkflowRuntime.Start(
            "workflow.durable.dispatch-each",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        WorkflowRunSnapshot? interruptedRun = null;
        await TestEventually.Until(
            () =>
            {
                interruptedRun = firstSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return interruptedRun is not null &&
                    interruptedRun.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Running &&
                    interruptedRun.Steps.Single(step => step.Name == "join").WorkerIds.Count == 1;
            },
            "Expected the durable dispatch-each workflow join step to retain only the unfinished child worker before shutdown.",
            timeout: TimeSpan.FromSeconds(15));

        var remainingWorkerId = interruptedRun!.Steps.Single(step => step.Name == "join").WorkerIds.Single();
        await StopWithTimeout(firstSystem, TimeSpan.FromSeconds(2));
        var canceled = await handle.WaitForCompletion();
        Assert.Equal(WorkflowRunStatus.Canceled, canceled.Status);
        store.Requeue(remainingWorkerId);

        var resumedLoads = 0;
        var resumedAlpha = 0;
        var resumedBeta = 0;
        using var secondProvider = CreateDurableDispatchEachWorkflowProvider(
            store,
            _ =>
            {
                Interlocked.Increment(ref resumedLoads);
                return Task.CompletedTask;
            },
            (itemId, _) =>
            {
                if (string.Equals(itemId, "alpha", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref resumedAlpha);
                }
                else
                {
                    Interlocked.Increment(ref resumedBeta);
                }

                return Task.CompletedTask;
            });
        var secondSystem = GetNamedSystem(secondProvider, "workflow-tests");
        await secondSystem.Start();

        await TestEventually.Until(
            () =>
            {
                var recovered = secondSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return recovered is not null && recovered.Status == WorkflowRunStatus.Completed;
            },
            "Expected the recovered durable dispatch-each workflow to resume only the unfinished child and complete.",
            timeout: TimeSpan.FromSeconds(15));

        Assert.Equal(0, Volatile.Read(ref resumedLoads));
        Assert.Equal(0, Volatile.Read(ref resumedAlpha));
        Assert.Equal(1, Volatile.Read(ref resumedBeta));
    }

    [Fact]
    public async Task WorkflowRunViewShowsRecoveredDurableParallelStateAfterRestart()
    {
        var store = new TestWorkflowPersistenceStore();
        using var firstProvider = CreateDurableParallelWorkflowProvider(
            store,
            _ => Task.CompletedTask,
            cancellationToken => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        var firstSystem = GetNamedSystem(firstProvider, "workflow-tests");
        await firstSystem.Start();

        var handle = await firstSystem.WorkflowRuntime.Start(
            "workflow.durable.parallel",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        WorkflowRunSnapshot? interruptedRun = null;
        await TestEventually.Until(
            () =>
            {
                interruptedRun = firstSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return interruptedRun is not null &&
                    interruptedRun.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Running &&
                    interruptedRun.Steps.Single(step => step.Name == "join").WorkerIds.Count == 1;
            },
            "Expected the durable workflow join step to retain only the unfinished child worker before shutdown.",
            timeout: TimeSpan.FromSeconds(15));

        var remainingWorkerId = interruptedRun!.Steps.Single(step => step.Name == "join").WorkerIds.Single();
        await StopWithTimeout(firstSystem, TimeSpan.FromSeconds(2));
        await handle.WaitForCompletion();
        store.Requeue(remainingWorkerId);

        var resumedBetaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedBetaRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var secondProvider = CreateDurableParallelWorkflowProvider(
            store,
            _ => Task.CompletedTask,
            async cancellationToken =>
            {
                resumedBetaStarted.TrySetResult();
                await resumedBetaRelease.Task.WaitAsync(cancellationToken);
            });
        var secondSystem = GetNamedSystem(secondProvider, "workflow-tests");
        await secondSystem.Start();
        await resumedBetaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var detail = await new WorkflowRunViewAdapter().Run(
            secondSystem,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            handle.RunId!.Value);

        resumedBetaRelease.TrySetResult();
        await TestEventually.Until(
            () =>
            {
                var recovered = secondSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return recovered is not null && recovered.Status == WorkflowRunStatus.Completed;
            },
            "Expected the recovered durable workflow to complete after inspection.",
            timeout: TimeSpan.FromSeconds(15));

        Assert.NotNull(detail);
        Assert.Equal("workflow.durable.parallel", detail!.DefinitionName);
        Assert.Equal("dispatch", detail.CurrentStepName);
        Assert.Equal(1, detail.OutstandingChildren.Active);
        Assert.Equal(0, detail.OutstandingChildren.Unavailable);

        var dispatch = Assert.Single(detail.Steps, step => step.Name == "dispatch");
        Assert.Equal(WorkflowOperatorNodeStatus.WaitingOnChildren, dispatch.Status);
        Assert.Equal(2, dispatch.Children.Total);
        Assert.Equal(0, dispatch.Children.Unavailable);

        var join = Assert.Single(detail.Steps, step => step.Name == "join");
        Assert.Equal(WorkflowOperatorNodeStatus.WaitingOnChildren, join.Status);
        Assert.Equal(1, join.Children.Total);
    }

    [Fact]
    public async Task RecoverDurableWorkflowRunAndFailWhenAReplayedChildFailsAfterRestart()
    {
        var store = new TestWorkflowPersistenceStore();
        using var firstProvider = CreateDurableParallelWorkflowProvider(
            store,
            _ => Task.CompletedTask,
            cancellationToken => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        var firstSystem = GetNamedSystem(firstProvider, "workflow-tests");
        await firstSystem.Start();

        var handle = await firstSystem.WorkflowRuntime.Start(
            "workflow.durable.parallel",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        WorkflowRunSnapshot? interruptedRun = null;
        await TestEventually.Until(
            () =>
            {
                interruptedRun = firstSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return interruptedRun is not null &&
                    interruptedRun.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Running &&
                    interruptedRun.Steps.Single(step => step.Name == "join").WorkerIds.Count == 1;
            },
            "Expected the durable workflow join step to retain only the unfinished child worker before restart.",
            timeout: TimeSpan.FromSeconds(15));

        var remainingWorkerId = interruptedRun!.Steps.Single(step => step.Name == "join").WorkerIds.Single();
        var remainingRequest = store.Enqueued.Single(request => request.WorkerId == remainingWorkerId);

        await StopWithTimeout(firstSystem, TimeSpan.FromSeconds(2));
        var canceled = await handle.WaitForCompletion();
        Assert.Equal(WorkflowRunStatus.Canceled, canceled.Status);
        store.Requeue(remainingWorkerId);

        using var secondProvider = CreateDurableParallelWorkflowProvider(
            store,
            _ => Task.CompletedTask,
            _ => Task.FromException(new InvalidOperationException("replayed child failed")));
        var secondSystem = GetNamedSystem(secondProvider, "workflow-tests");
        await secondSystem.Start();

        await TestEventually.Until(
            () =>
            {
                var recovered = secondSystem.WorkflowRuntime.Get(handle.RunId!.Value);
                return recovered is not null && recovered.Status == WorkflowRunStatus.Blocked;
            },
            "Expected the recovered durable workflow to block when the remaining replayed child fails.",
            timeout: TimeSpan.FromSeconds(15));

        var completion = secondSystem.WorkflowRuntime.Get(handle.RunId!.Value)
            ?? throw new InvalidOperationException("Expected recovered workflow run.");
        Assert.Equal("sample.beta", remainingRequest.Definition.Name);
        Assert.Contains(
            completion.Messages,
            message => message.Code == "workable.workflow.child_completion_unsuccessful");
        Assert.DoesNotContain(
            completion.Messages,
            message => message.Text.Contains("replayed child failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancelExecutionLifetimeAndStartANewWorkflowAfterResettingIt()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastRuns = 0;
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.slow"),
                async (_, _, _) =>
                {
                    slowStarted.TrySetResult();
                    await slowRelease.Task;
                    return WorkExecutionResult.Success();
                });
            builder.AddWork(
                WorkDefinition.Create("sample.fast"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref fastRuns);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.slow"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.slow")));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.fast"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.fast")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        system.WorkflowRuntime.StartExecutionLifetime();
        var slowHandle = await system.WorkflowRuntime.Start(
            "workflow.slow",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await slowStarted.Task.WaitAsync(CancellationToken.None);

        system.WorkflowRuntime.CancelExecutionLifetime();
        var canceled = await slowHandle.WaitForCompletion();

        Assert.Equal(WorkflowRunStatus.Canceled, canceled.Status);

        system.WorkflowRuntime.StartExecutionLifetime();
        slowRelease.TrySetResult();
        var fastHandle = await system.WorkflowRuntime.Start(
            "workflow.fast",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completed = await fastHandle.WaitForCompletion();

        Assert.True(completed.IsCompletedSuccessfully);
        Assert.Equal(1, Volatile.Read(ref fastRuns));
    }

    [Fact]
    public async Task StopIgnoresLifecycleObserverFailuresAndStillCancelsWorkflowExecutions()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ThrowingLifecycleObserver();
        var services = new ServiceCollection();

        services.AddSingleton<IWorkSystemLifecycleObserver>(observer);
        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.slow"),
                async (_, _, cancellationToken) =>
                {
                    slowStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.slow"),
                workflow => workflow.DispatchWork("dispatch", Work("sample.slow")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.slow",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await slowStarted.Task.WaitAsync(CancellationToken.None);

        await system.Stop();
        var completion = await handle.WaitForCompletion();

        Assert.Equal(WorkSystemState.Stopped, system.State);
        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
        Assert.True(observer.StoppingCalled);
        Assert.True(observer.StoppedCalled);
    }

    [Fact]
    public async Task PauseDurableWorkflowPersistsControlIntentBeforeOutstandingChildrenSettle()
    {
        var store = new TestWorkflowPersistenceStore();
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastRuns = 0;
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.stop.slow"),
                async (_, _, cancellationToken) =>
                {
                    slowStarted.TrySetResult();
                    try
                    {
                        await slowRelease.Task.WaitAsync(cancellationToken);
                        return WorkExecutionResult.Success();
                    }
                    catch (OperationCanceledException)
                    {
                        slowCanceled.TrySetResult();
                        await slowRelease.Task.WaitAsync(CancellationToken.None);
                        throw;
                    }
                });
            builder.AddWork(
                WorkDefinition.Create("sample.stop.fast"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref fastRuns);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.stop",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .DispatchWork("slow", Work("sample.stop.slow"))
                    .Join("join")
                    .DispatchWork("fast", Work("sample.stop.fast")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable.stop",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await slowStarted.Task.WaitAsync(CancellationToken.None);

        var stop = await system.WorkflowRuntime.Execute(
            handle.RunId!.Value,
            WorkflowAction.Pause,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await TestEventually.Until(
            () => store.WorkflowUpserts.Any(run =>
                run.RunId == handle.RunId!.Value &&
                string.Equals(run.PendingControlAction, WorkflowAction.Pause.ToString(), StringComparison.Ordinal)),
            "Expected the durable workflow pause request to be persisted before the outstanding child completed.",
            timeout: TimeSpan.FromSeconds(10));
        await slowCanceled.Task.WaitAsync(CancellationToken.None);
        slowRelease.TrySetResult();
        WorkflowRunSnapshot? paused = null;
        await TestEventually.Until(
            () =>
            {
                paused = system.WorkflowRuntime.Get(handle.RunId.Value);
                return paused?.Status == WorkflowRunStatus.Paused;
            },
            "Expected the durable workflow to settle as paused after the pause request was observed.",
            timeout: TimeSpan.FromSeconds(10));

        Assert.True(stop.IsAccepted);
        Assert.Equal(0, Volatile.Read(ref fastRuns));
        Assert.Equal(WorkflowRunStatus.Paused, paused!.Status);
        Assert.DoesNotContain(handle.RunId.Value, store.DeletedWorkflowRuns);
    }

    [Fact]
    public async Task AutoResumeBlockedWorkflowWhenFailedChildCompletesAfterManualRestart()
    {
        var flakyRuns = 0;
        var finalRuns = 0;
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.auto.flaky"),
                (_, _, _) => Task.FromResult(
                    Interlocked.Increment(ref flakyRuns) == 1
                        ? WorkExecutionResult.Failure([WorkMessage.Error("sample.auto.failed", "Child failed on the first attempt.")])
                        : WorkExecutionResult.Success()));
            builder.AddWork(
                WorkDefinition.Create("sample.auto.final"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref finalRuns);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.auto.resume"),
                workflow => workflow
                    .DispatchWork("process", Work("sample.auto.flaky"))
                    .Join("process-join")
                    .DispatchWork("finalize", Work("sample.auto.final")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.auto.resume",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        WorkflowRunSnapshot? blocked = null;
        await TestEventually.Until(
            () =>
            {
                blocked = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return blocked?.Status == WorkflowRunStatus.Blocked;
            },
            "Expected the workflow to block when the child failed.",
            timeout: TimeSpan.FromSeconds(10));

        var failedWorkerId = blocked!.Steps.Single(step => step.Name == "process").WorkerIds.Single();
        WorkerSnapshot? failedWorker = null;
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Failed;
            },
            "Expected the blocked child worker to be visible in the failed state.",
            timeout: TimeSpan.FromSeconds(10));

        var restartedChild = await system.Workers.Execute(failedWorker!.Version, WorkAction.Start);
        Assert.True(restartedChild.IsAccepted);
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Completed;
            },
            "Expected the failed workflow child to complete successfully after being restarted.",
            timeout: TimeSpan.FromSeconds(10));

        WorkflowRunSnapshot? completed = null;
        await TestEventually.Until(
            () =>
            {
                completed = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return completed?.Status == WorkflowRunStatus.Completed;
            },
            "Expected the blocked workflow to resume automatically after the failed child completed successfully.",
            timeout: TimeSpan.FromSeconds(10));
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Status);
        Assert.Equal(2, Volatile.Read(ref flakyRuns));
        Assert.Equal(1, Volatile.Read(ref finalRuns));
        Assert.Equal([failedWorkerId], completed!.Steps.Single(step => step.Name == "process").WorkerIds);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AutoResumeBlockedWorkflowAfterFailedChildRestartsAndContinueSiblingCancels(
        bool durable,
        bool cancelBeforeRestart)
    {
        var suffix = $"{(durable ? "durable" : "in-memory")}.{(cancelBeforeRestart ? "cancel-first" : "restart-first")}";
        var store = new TestWorkflowPersistenceStore();
        var started = new ConcurrentDictionary<string, WorkerId>(StringComparer.Ordinal);
        var flakyRuns = 0;
        var finalRuns = 0;
        var services = new ServiceCollection();
        if (durable)
        {
            services.AddSingleton<IWorkPersistenceStore>(store);
        }

        Action<IWorkConfigurationBuilder> configureWork = configuration =>
        {
            if (durable)
            {
                configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1));
            }
        };
        var loadDefinition = WorkDefinition.Create($"sample.auto.dispatch-each.load.{suffix}");
        var processDefinition = WorkDefinition.Create($"sample.auto.dispatch-each.process.{suffix}");
        var finalDefinition = WorkDefinition.Create($"sample.auto.dispatch-each.final.{suffix}");
        var workflowName = $"workflow.auto.dispatch-each.{suffix}";
        services.AddWorkableSystem(durable ? "workflow-tests" : null, builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                loadDefinition,
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromValue(new DispatchEachSourceOutput(
                        [new DispatchEachItem("cancel"), new DispatchEachItem("flaky")])))),
                configureWork);
            builder.AddWork(
                processDefinition,
                async (context, input, cancellationToken) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    started[item.Id] = context.WorkerId;
                    if (item.Id == "cancel")
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return WorkExecutionResult.Success();
                    }

                    return Interlocked.Increment(ref flakyRuns) == 1
                        ? WorkExecutionResult.Failure(
                            [WorkMessage.Error("sample.auto.dispatch-each.failed", "Child failed on the first attempt.")])
                        : WorkExecutionResult.Success();
                },
                configureWork);
            builder.AddWork(
                finalDefinition,
                (_, _, _) =>
                {
                    Interlocked.Increment(ref finalRuns);
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configureWork);
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    workflowName,
                    coordination: durable
                        ? WorkflowCoordinationConfiguration.Durable
                        : WorkflowCoordinationConfiguration.Default),
                workflow =>
                {
                    var load = workflow.DispatchWork<DispatchEachSourceOutput>("load", loadDefinition);
                    workflow
                        .DispatchEach(
                            "fan-out",
                            load,
                            processDefinition,
                            output => output.Items,
                            WorkflowCanceledChildBehavior.Continue)
                        .Join("fan-out-join")
                        .DispatchWork("finalize", finalDefinition);
                });
        });

        using var provider = services.BuildServiceProvider();
        var system = durable
            ? GetNamedSystem(provider, "workflow-tests")
            : Assert.IsType<InMemoryWorkSystem>(provider.GetRequiredService<IWorkSystemRegistry>().Default);
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            workflowName,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await TestEventually.Until(
            () => started.Count == 2 &&
                system.WorkflowRuntime.Get(handle.RunId!.Value)?.Status == WorkflowRunStatus.Blocked,
            "Expected one dispatch-each child to remain active while its sibling blocked the workflow.",
            timeout: TimeSpan.FromSeconds(durable ? 15 : 10));

        var canceledWorkerId = started["cancel"];
        var failedWorkerId = started["flaky"];

        async Task CancelContinueChild()
        {
            var canceledWorker = await system.Query.Worker(canceledWorkerId);
            var canceled = await system.Workers.Execute(canceledWorker!.Version, WorkAction.Cancel);
            Assert.True(canceled.IsAccepted);
            await TestEventually.Until(
                async () =>
                {
                    var worker = await system.Query.Worker(canceledWorkerId);
                    var run = system.WorkflowRuntime.Get(handle.RunId!.Value);
                    return worker?.State == WorkerState.Canceled &&
                        run?.ChildReceipts.Any(receipt =>
                            receipt.WorkerId == canceledWorkerId &&
                            receipt.CompletionStatus == WorkCompletionStatus.Canceled) == true;
                },
                "Expected the canceled Continue child receipt to be retained.",
                timeout: TimeSpan.FromSeconds(durable ? 15 : 10));

            if (durable)
            {
                await TestEventually.Until(
                    () => store.GetWorkflowRun(handle.RunId!.Value)?.ChildReceipts.Any(receipt =>
                        receipt.WorkerId == canceledWorkerId &&
                        receipt.CompletionStatus == WorkCompletionStatus.Canceled) == true,
                    "Expected the canceled Continue child receipt to be persisted durably.",
                    timeout: TimeSpan.FromSeconds(15));
            }
        }

        async Task RestartFailedChild()
        {
            var failedWorker = await system.Query.Worker(failedWorkerId);
            Assert.Equal(WorkerState.Failed, failedWorker!.State);
            var restarted = await system.Workers.Execute(failedWorker.Version, WorkAction.Start);
            Assert.True(restarted.IsAccepted);
            await TestEventually.Until(
                async () => (await system.Query.Worker(failedWorkerId))?.State == WorkerState.Completed,
                "Expected the restarted dispatch-each child to complete.",
                timeout: TimeSpan.FromSeconds(durable ? 15 : 10));
        }

        if (cancelBeforeRestart)
        {
            await CancelContinueChild();
            await RestartFailedChild();
        }
        else
        {
            await RestartFailedChild();
            Assert.Equal(WorkflowRunStatus.Blocked, system.WorkflowRuntime.Get(handle.RunId!.Value)?.Status);
            Assert.Equal(0, Volatile.Read(ref finalRuns));
            await CancelContinueChild();
        }

        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(durable ? 15 : 10));

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Status);
        Assert.Equal(2, Volatile.Read(ref flakyRuns));
        Assert.Equal(1, Volatile.Read(ref finalRuns));
        Assert.Equal(WorkerState.Canceled, (await system.Query.Worker(canceledWorkerId))!.State);
        Assert.Equal(WorkerState.Completed, (await system.Query.Worker(failedWorkerId))!.State);
        Assert.Equal(2, completion.Run!.Steps.Single(step => step.Name == "fan-out").WorkerIds.Count);
    }

    [Fact]
    public async Task AutoResumeBlockedDurableWorkflowWhenRestartedChildSettlesBehindBlockedPersistence()
    {
        var blockedWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlockedWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedWrites = 0;
        var flakyRuns = 0;
        var finalRuns = 0;
        var store = new TestWorkflowPersistenceStore
        {
            BeforeWorkflowUpsert = async (run, cancellationToken) =>
            {
                if (run.Status == WorkflowRunStatus.Blocked &&
                    Interlocked.Increment(ref blockedWrites) == 1)
                {
                    blockedWriteEntered.TrySetResult();
                    await releaseBlockedWrite.Task.WaitAsync(cancellationToken);
                }
            },
        };
        var services = new ServiceCollection();
        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.auto.settlement.flaky"),
                (_, _, _) => Task.FromResult(
                    Interlocked.Increment(ref flakyRuns) == 1
                        ? WorkExecutionResult.Failure(
                            [WorkMessage.Error("sample.auto.settlement.failed", "Child failed on the first attempt.")])
                        : WorkExecutionResult.Success()),
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.auto.settlement.final"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref finalRuns);
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.auto.settlement",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .DispatchWork("process", Work("sample.auto.settlement.flaky"))
                    .Join("process-join")
                    .DispatchWork("finalize", Work("sample.auto.settlement.final")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();
        var handle = await system.WorkflowRuntime.Start(
            "workflow.auto.settlement",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        try
        {
            await blockedWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var blocked = system.WorkflowRuntime.Get(handle.RunId!.Value);
            Assert.Equal(WorkflowRunStatus.Blocked, blocked?.Status);
            var failedWorkerId = blocked!.Steps.Single(step => step.Name == "process").WorkerIds.Single();
            var failedWorker = await system.Query.Worker(failedWorkerId);
            Assert.Equal(WorkerState.Failed, failedWorker!.State);

            var restartTask = system.Workers.Execute(failedWorker.Version, WorkAction.Start);
            await TestEventually.Until(
                async () => (await system.Query.Worker(failedWorkerId))?.State == WorkerState.Completed,
                "Expected the restarted workflow child to complete while workflow persistence remained blocked.",
                timeout: TimeSpan.FromSeconds(15));

            var restarted = await restartTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(restarted.IsAccepted);
            Assert.False(handle.WaitForCompletion().IsCompleted);
        }
        finally
        {
            releaseBlockedWrite.TrySetResult();
        }

        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(2, Volatile.Read(ref flakyRuns));
        Assert.Equal(1, Volatile.Read(ref finalRuns));
    }

    [Fact]
    public async Task DoesNotAutoResumeBlockedWorkflowWhenAnUnrelatedWorkerCompletes()
    {
        var workflowFlakyRuns = 0;
        var unrelatedRuns = 0;
        var finalRuns = 0;
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.auto.related.flaky"),
                (_, _, _) => Task.FromResult(
                    Interlocked.Increment(ref workflowFlakyRuns) == 1
                        ? WorkExecutionResult.Failure([WorkMessage.Error("sample.auto.related.failed", "Workflow child failed on the first attempt.")])
                        : WorkExecutionResult.Success()));
            builder.AddWork(
                WorkDefinition.Create("sample.auto.unrelated.flaky"),
                (_, _, _) => Task.FromResult(
                    Interlocked.Increment(ref unrelatedRuns) == 1
                        ? WorkExecutionResult.Failure([WorkMessage.Error("sample.auto.unrelated.failed", "Unrelated work failed on the first attempt.")])
                        : WorkExecutionResult.Success()));
            builder.AddWork(
                WorkDefinition.Create("sample.auto.related.final"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref finalRuns);
                    return Task.FromResult(WorkExecutionResult.Success());
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.auto.resume.filtered"),
                workflow => workflow
                    .DispatchWork("process", Work("sample.auto.related.flaky"))
                    .Join("process-join")
                    .DispatchWork("finalize", Work("sample.auto.related.final")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.auto.resume.filtered",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        WorkflowRunSnapshot? blocked = null;
        await TestEventually.Until(
            () =>
            {
                blocked = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return blocked?.Status == WorkflowRunStatus.Blocked;
            },
            "Expected the workflow to block when the related child failed.",
            timeout: TimeSpan.FromSeconds(10));

        var unrelatedHandle = await system.Queue.Enqueue("sample.auto.unrelated.flaky");
        var unrelatedFailure = await unrelatedHandle.WaitForCompletion();
        Assert.Equal(WorkCompletionStatus.Failed, unrelatedFailure.Status);
        var unrelatedWorker = await system.Query.Worker(unrelatedHandle.WorkerId!.Value);
        var unrelatedRestart = await system.Workers.Execute(unrelatedWorker!.Version, WorkAction.Start);
        Assert.True(unrelatedRestart.IsAccepted);
        await TestEventually.Until(
            async () =>
            {
                unrelatedWorker = await system.Query.Worker(unrelatedHandle.WorkerId.Value);
                return unrelatedWorker?.State == WorkerState.Completed;
            },
            "Expected the unrelated worker to complete successfully after being restarted.",
            timeout: TimeSpan.FromSeconds(10));

        await Task.Delay(250);
        var stillBlocked = system.WorkflowRuntime.Get(handle.RunId!.Value);
        Assert.Equal(WorkflowRunStatus.Blocked, stillBlocked?.Status);
        Assert.Equal(0, Volatile.Read(ref finalRuns));

        var failedWorkerId = blocked!.Steps.Single(step => step.Name == "process").WorkerIds.Single();
        var failedWorker = await system.Query.Worker(failedWorkerId);
        var restartedChild = await system.Workers.Execute(failedWorker!.Version, WorkAction.Start);
        Assert.True(restartedChild.IsAccepted);
        await TestEventually.Until(
            () =>
            {
                var completed = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return completed?.Status == WorkflowRunStatus.Completed;
            },
            "Expected the workflow to auto-resume only after its own failed child completed successfully.",
            timeout: TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ResumePausedThenBlockedWorkflowAndCompleteAfterRestartingFailedChild()
    {
        var firstStepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStepRuns = 0;
        var flakyRuns = 0;
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.lifecycle.pauseable"),
                async (_, _, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref firstStepRuns) == 1)
                    {
                        firstStepStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }

                    return WorkExecutionResult.Success();
                });
            builder.AddWork(
                WorkDefinition.Create("sample.lifecycle.flaky"),
                (_, _, _) => Task.FromResult(
                    Interlocked.Increment(ref flakyRuns) == 1
                        ? WorkExecutionResult.Failure([WorkMessage.Error("sample.lifecycle.failed", "Child failed on the first attempt.")])
                        : WorkExecutionResult.Success()));
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.lifecycle.in-memory"),
                workflow => workflow
                    .DispatchWork("prepare", Work("sample.lifecycle.pauseable"))
                    .Join("prepare-join")
                    .DispatchWork("process", Work("sample.lifecycle.flaky")));
        });

        using var provider = services.BuildServiceProvider();
        var system = (InMemoryWorkSystem)provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.lifecycle.in-memory",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await firstStepStarted.Task.WaitAsync(CancellationToken.None);

        var pause = await system.WorkflowRuntime.Execute(
            handle.RunId!.Value,
            WorkflowAction.Pause,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        Assert.True(pause.IsAccepted);
        WorkflowRunSnapshot? paused = null;
        await TestEventually.Until(
            () =>
            {
                paused = system.WorkflowRuntime.Get(handle.RunId.Value);
                return paused?.Status == WorkflowRunStatus.Paused;
            },
            "Expected the workflow to pause while the first child was still running.",
            timeout: TimeSpan.FromSeconds(10));

        var resumeAfterPause = await system.WorkflowRuntime.Execute(
            handle.RunId.Value,
            WorkflowAction.Start,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        Assert.True(resumeAfterPause.IsAccepted);
        WorkflowRunSnapshot? blocked = null;
        await TestEventually.Until(
            () =>
            {
                blocked = system.WorkflowRuntime.Get(handle.RunId.Value);
                return blocked?.Status == WorkflowRunStatus.Blocked &&
                    blocked.Steps.Any(step => step.Name == "process" && step.WorkerIds.Count == 1);
            },
            "Expected the resumed workflow to block when the second child failed.",
            timeout: TimeSpan.FromSeconds(10));

        var processStep = blocked!.Steps.SingleOrDefault(step => step.Name == "process");
        if (processStep is null || processStep.WorkerIds.Count == 0)
        {
            var prepareWorkerId = blocked.Steps.Single(step => step.Name == "prepare").WorkerIds.Single();
            var prepareWorker = await system.Query.Worker(prepareWorkerId);
            throw new Xunit.Sdk.XunitException(
                $"Expected the workflow to block after dispatching the process step. RunStatus={blocked.Status}, PrepareWorkerState={prepareWorker?.State}, FirstStepRuns={Volatile.Read(ref firstStepRuns)}, FlakyRuns={Volatile.Read(ref flakyRuns)}, Steps={string.Join(", ", blocked.Steps.Select(step => $"{step.Name}:{step.Status}[{string.Join("|", step.WorkerIds)}]"))}");
        }

        var failedWorkerId = processStep.WorkerIds.Single();
        WorkerSnapshot? failedWorker = null;
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Failed;
            },
            "Expected the failed workflow child to be visible in the failed worker state.",
            timeout: TimeSpan.FromSeconds(10));

        var restartedChild = await system.Workers.Execute(failedWorker!.Version, WorkAction.Start);
        Assert.True(restartedChild.IsAccepted);
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Completed;
            },
            "Expected the failed child worker to complete successfully after being restarted.",
            timeout: TimeSpan.FromSeconds(10));

        WorkflowRunSnapshot? completed = null;
        try
        {
            await TestEventually.Until(
                () =>
                {
                    completed = system.WorkflowRuntime.Get(handle.RunId.Value);
                    return completed?.Status == WorkflowRunStatus.Completed;
                },
                "Expected the workflow to complete after the blocked child was restarted and completed successfully.",
                timeout: TimeSpan.FromSeconds(10));
        }
        catch
        {
            completed = system.WorkflowRuntime.Get(handle.RunId.Value);
            failedWorker = await system.Query.Worker(failedWorkerId);
            var stepState = completed is null
                ? "<missing>"
                : string.Join(
                    ", ",
                    completed.Steps.Select(step => $"{step.Name}:{step.Status}[{string.Join("|", step.WorkerIds)}]"));
            throw new Xunit.Sdk.XunitException(
                $"Workflow did not complete after the blocked child was restarted. RunStatus={completed?.Status}, FailedWorkerState={failedWorker?.State}, FirstStepRuns={Volatile.Read(ref firstStepRuns)}, FlakyRuns={Volatile.Read(ref flakyRuns)}, Steps={stepState}");
        }
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Status);
        Assert.Equal(2, Volatile.Read(ref firstStepRuns));
        Assert.Equal(2, Volatile.Read(ref flakyRuns));
    }

    [Fact]
    public async Task AutoResumeBlockedDurableWorkflowWhenFailedChildCompletesAfterManualRestart()
    {
        var store = new TestWorkflowPersistenceStore();
        var flakyRuns = 0;
        var finalRuns = 0;
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.auto.durable.flaky"),
                (_, _, _) => Task.FromResult(
                    Interlocked.Increment(ref flakyRuns) == 1
                        ? WorkExecutionResult.Failure([WorkMessage.Error("sample.auto.durable.failed", "Child failed on the first attempt.")])
                        : WorkExecutionResult.Success()),
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.auto.durable.final"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref finalRuns);
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.auto.resume.durable",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .DispatchWork("process", Work("sample.auto.durable.flaky"))
                    .Join("process-join")
                    .DispatchWork("finalize", Work("sample.auto.durable.final")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.auto.resume.durable",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        WorkflowRunSnapshot? blocked = null;
        await TestEventually.Until(
            () =>
            {
                blocked = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return blocked?.Status == WorkflowRunStatus.Blocked;
            },
            "Expected the durable workflow to block when the child failed.",
            timeout: TimeSpan.FromSeconds(15));

        var failedWorkerId = blocked!.Steps.Single(step => step.Name == "process").WorkerIds.Single();
        WorkerSnapshot? failedWorker = null;
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Failed;
            },
            "Expected the blocked durable child worker to be visible in the failed state.",
            timeout: TimeSpan.FromSeconds(15));

        var restartedChild = await system.Workers.Execute(failedWorker!.Version, WorkAction.Start);
        Assert.True(restartedChild.IsAccepted);
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Completed;
            },
            "Expected the failed durable workflow child to complete successfully after being restarted.",
            timeout: TimeSpan.FromSeconds(15));

        WorkflowRunSnapshot? completed = null;
        await TestEventually.Until(
            () =>
            {
                completed = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return completed?.Status == WorkflowRunStatus.Completed;
            },
            "Expected the blocked durable workflow to resume automatically after the failed child completed successfully.",
            timeout: TimeSpan.FromSeconds(15));
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Status);
        Assert.Equal(2, Volatile.Read(ref flakyRuns));
        Assert.Equal(1, Volatile.Read(ref finalRuns));
        Assert.Equal([failedWorkerId], completed!.Steps.Single(step => step.Name == "process").WorkerIds);
        Assert.NotNull(store.GetWorkflowRun(handle.RunId!.Value));
        Assert.DoesNotContain(handle.RunId.Value, store.DeletedWorkflowRuns);
    }

    [Fact]
    public async Task AutoResumeBlockedDurableWorkflowWhenCompletedSiblingWasReceiptedAndPurged()
    {
        var store = new TestWorkflowPersistenceStore();
        var flakyRuns = 0;
        var finalRuns = 0;
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.auto.durable.retained"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                configuration => configuration
                    .QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1))
                    .ConfigureRetention(purgeInterval: TimeSpan.FromMilliseconds(20), maximumFinalWorkers: 10));
            builder.AddWork(
                WorkDefinition.Create("sample.auto.durable.retained.flaky"),
                (_, _, _) => Task.FromResult(
                    Interlocked.Increment(ref flakyRuns) == 1
                        ? WorkExecutionResult.Failure([WorkMessage.Error("sample.auto.durable.failed", "Child failed on the first attempt.")])
                        : WorkExecutionResult.Success()),
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.auto.durable.retained.final"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref finalRuns);
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.auto.resume.durable.retained",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .RunParallel("dispatch", parallel => parallel
                        .DispatchWork("retained", Work("sample.auto.durable.retained"))
                        .DispatchWork("flaky", Work("sample.auto.durable.retained.flaky")))
                    .Join("join")
                    .DispatchWork("finalize", Work("sample.auto.durable.retained.final")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.auto.resume.durable.retained",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        WorkflowRunSnapshot? blocked = null;
        await TestEventually.Until(
            () =>
            {
                blocked = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return blocked?.Status == WorkflowRunStatus.Blocked;
            },
            "Expected the durable workflow to block when one joined child failed.",
            timeout: TimeSpan.FromSeconds(15));

        var parallelWorkerIds = blocked!.Steps.Single(step => step.Name == "dispatch").WorkerIds;
        Assert.Equal(2, parallelWorkerIds.Count);
        var retainedWorkerId = Assert.Single(blocked.Steps.Single(step => step.Name == "retained").WorkerIds);
        var failedWorkerId = Assert.Single(blocked.Steps.Single(step => step.Name == "flaky").WorkerIds);
        Assert.Contains(retainedWorkerId, parallelWorkerIds);
        Assert.Contains(failedWorkerId, parallelWorkerIds);
        await TestEventually.Until(
            () =>
            {
                var snapshot = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return snapshot?.ChildReceipts.Any(receipt =>
                    receipt.WorkerId == retainedWorkerId &&
                    receipt.CompletionStatus == WorkCompletionStatus.Completed) == true;
            },
            "Expected the durable workflow to retain a completion receipt for the completed sibling.",
            timeout: TimeSpan.FromSeconds(15));
        await TestEventually.Until(
            async () => await system.Query.Worker(retainedWorkerId) is null,
            "Expected retention to purge the completed sibling worker while the workflow was blocked.",
            timeout: TimeSpan.FromSeconds(15));

        WorkerSnapshot? failedWorker = null;
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Failed;
            },
            "Expected the failed durable child worker to still be queryable in the failed state.",
            timeout: TimeSpan.FromSeconds(15));

        var restartedChild = await system.Workers.Execute(failedWorker!.Version, WorkAction.Start);
        Assert.True(restartedChild.IsAccepted);
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Completed;
            },
            "Expected the failed durable child worker to complete successfully after restart.",
            timeout: TimeSpan.FromSeconds(15));

        WorkflowRunSnapshot? completed = null;
        await TestEventually.Until(
            () =>
            {
                completed = system.WorkflowRuntime.Get(handle.RunId!.Value);
                return completed?.Status == WorkflowRunStatus.Completed;
            },
            "Expected the blocked durable workflow to auto-resume even after a completed sibling had already been purged.",
            timeout: TimeSpan.FromSeconds(15));

        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Status);
        Assert.Equal(2, Volatile.Read(ref flakyRuns));
        Assert.Equal(1, Volatile.Read(ref finalRuns));
        Assert.NotNull(store.GetWorkflowRun(handle.RunId!.Value));
        Assert.DoesNotContain(handle.RunId.Value, store.DeletedWorkflowRuns);
    }

    [Fact]
    public async Task ResumePausedThenBlockedDurableWorkflowAndCompleteAfterRestartingFailedChild()
    {
        var store = new TestWorkflowPersistenceStore();
        var firstStepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStepRuns = 0;
        var flakyRuns = 0;
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.lifecycle.durable.pauseable"),
                async (_, _, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref firstStepRuns) == 1)
                    {
                        firstStepStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }

                    return WorkExecutionResult.Success();
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.lifecycle.durable.flaky"),
                (_, _, _) => Task.FromResult(
                    Interlocked.Increment(ref flakyRuns) == 1
                        ? WorkExecutionResult.Failure([WorkMessage.Error("sample.lifecycle.failed", "Child failed on the first attempt.")])
                        : WorkExecutionResult.Success()),
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.lifecycle.durable",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .DispatchWork("prepare", Work("sample.lifecycle.durable.pauseable"))
                    .Join("prepare-join")
                    .DispatchWork("process", Work("sample.lifecycle.durable.flaky")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.lifecycle.durable",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await firstStepStarted.Task.WaitAsync(CancellationToken.None);

        var pause = await system.WorkflowRuntime.Execute(
            handle.RunId!.Value,
            WorkflowAction.Pause,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        Assert.True(pause.IsAccepted);
        WorkflowRunSnapshot? paused = null;
        await TestEventually.Until(
            () =>
            {
                paused = system.WorkflowRuntime.Get(handle.RunId.Value);
                return paused?.Status == WorkflowRunStatus.Paused;
            },
            "Expected the durable workflow to pause while the first child was still running.",
            timeout: TimeSpan.FromSeconds(15));

        var resumeAfterPause = await system.WorkflowRuntime.Execute(
            handle.RunId.Value,
            WorkflowAction.Start,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        Assert.True(resumeAfterPause.IsAccepted);
        WorkflowRunSnapshot? blocked = null;
        await TestEventually.Until(
            () =>
            {
                blocked = system.WorkflowRuntime.Get(handle.RunId.Value);
                return blocked?.Status == WorkflowRunStatus.Blocked;
            },
            "Expected the durable workflow to block when the second child failed after resuming.",
            timeout: TimeSpan.FromSeconds(15));

        var processStep = blocked!.Steps.SingleOrDefault(step => step.Name == "process");
        if (processStep is null || processStep.WorkerIds.Count == 0)
        {
            var prepareWorkerId = blocked.Steps.Single(step => step.Name == "prepare").WorkerIds.Single();
            var prepareWorker = await system.Query.Worker(prepareWorkerId);
            throw new Xunit.Sdk.XunitException(
                $"Expected the durable workflow to block after dispatching the process step. RunStatus={blocked.Status}, PrepareWorkerState={prepareWorker?.State}, FirstStepRuns={Volatile.Read(ref firstStepRuns)}, FlakyRuns={Volatile.Read(ref flakyRuns)}, Steps={string.Join(", ", blocked.Steps.Select(step => $"{step.Name}:{step.Status}[{string.Join("|", step.WorkerIds)}]"))}");
        }

        var failedWorkerId = processStep.WorkerIds.Single();
        WorkerSnapshot? failedWorker = null;
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Failed;
            },
            "Expected the durable failed child worker to be visible in the failed state.",
            timeout: TimeSpan.FromSeconds(15));

        var restartedChild = await system.Workers.Execute(failedWorker!.Version, WorkAction.Start);
        Assert.True(restartedChild.IsAccepted);
        await TestEventually.Until(
            async () =>
            {
                failedWorker = await system.Query.Worker(failedWorkerId);
                return failedWorker?.State == WorkerState.Completed;
            },
            "Expected the durable failed child to complete successfully after being restarted.",
            timeout: TimeSpan.FromSeconds(15));

        WorkflowRunSnapshot? completed = null;
        try
        {
            await TestEventually.Until(
                () =>
                {
                    completed = system.WorkflowRuntime.Get(handle.RunId.Value);
                    return completed?.Status == WorkflowRunStatus.Completed;
                },
                "Expected the durable workflow to complete after the blocked child was restarted and completed successfully.",
                timeout: TimeSpan.FromSeconds(15));
        }
        catch
        {
            completed = system.WorkflowRuntime.Get(handle.RunId.Value);
            failedWorker = await system.Query.Worker(failedWorkerId);
            var stepState = completed is null
                ? "<missing>"
                : string.Join(
                    ", ",
                    completed.Steps.Select(step => $"{step.Name}:{step.Status}[{string.Join("|", step.WorkerIds)}]"));
            throw new Xunit.Sdk.XunitException(
                $"Durable workflow did not complete after the blocked child was restarted. RunStatus={completed?.Status}, FailedWorkerState={failedWorker?.State}, FirstStepRuns={Volatile.Read(ref firstStepRuns)}, FlakyRuns={Volatile.Read(ref flakyRuns)}, Steps={stepState}");
        }
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(WorkflowRunStatus.Completed, completion.Status);
        Assert.Equal(2, Volatile.Read(ref firstStepRuns));
        Assert.Equal(2, Volatile.Read(ref flakyRuns));
        Assert.NotNull(store.GetWorkflowRun(handle.RunId.Value));
        Assert.DoesNotContain(handle.RunId.Value, store.DeletedWorkflowRuns);
    }

    [Fact]
    public async Task CancelDurableWorkflowCancelsOutstandingChildrenAndDeletesPersistedRun()
    {
        var store = new TestWorkflowPersistenceStore();
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();

        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.cancel.child"),
                async (_, _, cancellationToken) =>
                {
                    childStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.cancel.requested",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow.DispatchWork("dispatch", Work("sample.cancel.child")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.durable.cancel.requested",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await childStarted.Task.WaitAsync(CancellationToken.None);

        var cancel = await system.WorkflowRuntime.Execute(
            handle.RunId!.Value,
            WorkflowAction.Cancel,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion();
        var childWorkerId = completion.Run!.Steps.Single(step => step.Name == "dispatch").WorkerIds.Single();
        WorkerSnapshot? child = null;
        await TestEventually.Until(
            async () =>
            {
                child = await system.Query.Worker(childWorkerId);
                return child?.State == WorkerState.Canceled;
            },
            "Expected the canceled durable child worker to settle into the final canceled state.",
            timeout: TimeSpan.FromSeconds(10));

        Assert.True(cancel.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
        Assert.Equal(WorkerState.Canceled, child!.State);
        Assert.NotNull(store.GetWorkflowRun(handle.RunId.Value));
        Assert.DoesNotContain(handle.RunId.Value, store.DeletedWorkflowRuns);
    }

    [Fact]
    public async Task CompleteWorkflowAfterPurgingCompletedChildWorkerUsingRetainedReceipt()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.quick"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
            builder.AddWork(
                WorkDefinition.Create("sample.slow"),
                async (_, _, cancellationToken) =>
                {
                    slowStarted.TrySetResult();
                    await slowRelease.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.parallel.purge-child"),
                workflow => workflow
                    .RunParallel("dispatch", parallel => parallel
                        .DispatchWork("quick", Work("sample.quick"))
                        .DispatchWork("slow", Work("sample.slow")))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = Assert.IsType<InMemoryWorkSystem>(provider.GetRequiredService<IWorkSystemRegistry>().Default);
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.parallel.purge-child",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        WorkerOverviewItem? quickWorker = null;
        await TestEventually.Until(
            async () =>
            {
                var workers = (await system.Query.Workers(new WorkerCriteria(
                    DefinitionNames: Groups("sample.quick"),
                    Take: 10))).Workers;
                if (workers.Count != 1)
                {
                    return false;
                }

                quickWorker = workers[0];
                return quickWorker.State == WorkerState.Completed;
            },
            "Expected the quick child worker to complete before purging it.",
            timeout: TimeSpan.FromSeconds(10));

        var purge = await system.Workers.Execute(new WorkerVersion(quickWorker!.Id, quickWorker.Revision), WorkAction.Purge);
        Assert.True(purge.IsAccepted);

        slowRelease.TrySetResult();
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(completion.IsCompletedSuccessfully);
        var detail = await new WorkflowRunViewAdapter().Run(
            system,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            handle.RunId!.Value);
        var dispatch = Assert.Single(detail!.Steps, step => step.Name == "dispatch");
        Assert.Equal(2, dispatch.Children.Total);
        Assert.Equal(0, dispatch.Children.Unavailable);
        Assert.Equal(2, dispatch.Children.Final);
    }

    [Fact]
    public async Task CompleteWorkflowAfterAutomaticRetentionPurgesCompletedChildWorkerUsingRetainedReceipt()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();

        services.AddWorkableSystem(builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create(
                    "sample.quick.retained",
                    configuration: WorkConfiguration.Default with
                    {
                        Retention = WorkRetentionConfiguration.Default with
                        {
                            PurgeInterval = TimeSpan.FromMilliseconds(250),
                            MaximumFinalWorkers = 10,
                        },
                    }),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
            builder.AddWork(
                WorkDefinition.Create("sample.slow.retained"),
                async (_, _, cancellationToken) =>
                {
                    slowStarted.TrySetResult();
                    await slowRelease.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create("workflow.parallel.retained-child"),
                workflow => workflow
                    .RunParallel("dispatch", parallel => parallel
                        .DispatchWork("quick", Work("sample.quick.retained"))
                        .DispatchWork("slow", Work("sample.slow.retained")))
                    .Join("join"));
        });

        using var provider = services.BuildServiceProvider();
        var system = Assert.IsType<InMemoryWorkSystem>(provider.GetRequiredService<IWorkSystemRegistry>().Default);
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.parallel.retained-child",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        WorkflowChildReceipt? quickReceipt = null;
        await TestEventually.Until(
            () =>
            {
                var snapshot = system.WorkflowRuntime.Get(handle.RunId!.Value);
                quickReceipt = snapshot?.ChildReceipts.FirstOrDefault(receipt =>
                    string.Equals(receipt.DefinitionName, "sample.quick.retained", StringComparison.Ordinal));
                return quickReceipt?.CompletionStatus == WorkCompletionStatus.Completed;
            },
            "Expected the workflow to retain a completion receipt for the quick child before retention purged it.",
            timeout: TimeSpan.FromSeconds(10));

        await TestEventually.Until(
            async () => await system.Query.Worker(quickReceipt!.WorkerId) is null,
            "Expected automatic worker retention to purge the completed child before the workflow completed.",
            timeout: TimeSpan.FromSeconds(10));

        var runningSnapshot = system.WorkflowRuntime.Get(handle.RunId!.Value);
        Assert.NotNull(runningSnapshot);
        Assert.Equal(WorkflowRunStatus.Running, runningSnapshot!.Status);

        slowRelease.TrySetResult();
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(completion.IsCompletedSuccessfully);
        var detail = await new WorkflowRunViewAdapter().Run(
            system,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            handle.RunId.Value);
        var dispatch = Assert.Single(detail!.Steps, step => step.Name == "dispatch");
        Assert.Equal(2, dispatch.Children.Total);
        Assert.Equal(0, dispatch.Children.Unavailable);
        Assert.Equal(2, dispatch.Children.Final);
    }

    [Fact]
    public async Task PurgeFinalWorkflowRunAfterLastRetainedChildIsPurged()
    {
        var store = new TestWorkflowPersistenceStore();
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.dispatch"),
                async (_, _, cancellationToken) =>
                {
                    childStarted.TrySetResult();
                    await childRelease.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.final.child-lifetime",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow.DispatchWork("dispatch", Work("sample.dispatch")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.final.child-lifetime",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        childRelease.TrySetResult();
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.NotNull(store.GetWorkflowRun(handle.RunId!.Value));
        Assert.NotNull(system.WorkflowRuntime.Get(handle.RunId.Value));

        var childWorkerId = completion.Run!.Steps.Single(step => step.Name == "dispatch").WorkerIds.Single();
        WorkerSnapshot? child = null;
        await TestEventually.Until(
            async () =>
            {
                child = await system.Query.Worker(childWorkerId);
                return child?.State == WorkerState.Completed;
            },
            "Expected the final child worker to remain queryable until it is purged.",
            timeout: TimeSpan.FromSeconds(10));

        var purge = await system.Workers.Execute(child!.Version, WorkAction.Purge);
        Assert.True(purge.IsAccepted);

        await TestEventually.Until(
            () => system.WorkflowRuntime.Get(handle.RunId.Value) is null,
            "Expected the final workflow run to disappear after its last child worker was purged.",
            timeout: TimeSpan.FromSeconds(10));
        await TestEventually.Until(
            () => store.GetWorkflowRun(handle.RunId.Value) is null,
            "Expected the persisted final workflow run to disappear after its last child worker was purged.",
            timeout: TimeSpan.FromSeconds(10));

        Assert.Contains(handle.RunId.Value, store.DeletedWorkflowRuns);
    }

    [Fact]
    public async Task PurgeFailedWorkflowRunAfterCanceledChildIsPurgedByRetention()
    {
        var store = new TestWorkflowPersistenceStore();
        var services = new ServiceCollection();
        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create(
                    "sample.retained.cancelable",
                    configuration: WorkConfiguration.Default with
                    {
                        Retention = WorkRetentionConfiguration.Default with
                        {
                            PurgeInterval = TimeSpan.FromMilliseconds(20),
                            MaximumFinalWorkers = 10,
                        },
                    }),
                async (_, _, cancellationToken) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.failed.child-lifetime",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .DispatchWork("dispatch", Work("sample.retained.cancelable"))
                    .DispatchWork("missing", Work("sample.missing")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.failed.child-lifetime",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(completion.IsCompletedSuccessfully);
        Assert.Equal(WorkflowRunStatus.Failed, completion.Status);
        Assert.NotNull(store.GetWorkflowRun(handle.RunId!.Value));

        var childWorkerId = completion.Run!.Steps.Single(step => step.Name == "dispatch").WorkerIds.Single();
        WorkerSnapshot? child = null;
        await TestEventually.Until(
            async () =>
            {
                child = await system.Query.Worker(childWorkerId);
                return child is not null && !child.IsFinal;
            },
            "Expected the failed workflow child worker to still be present so it can be canceled and purged.",
            timeout: TimeSpan.FromSeconds(10));

        var cancel = await system.Workers.Execute(child!.Version, WorkAction.Cancel);
        Assert.True(cancel.IsAccepted);

        await TestEventually.Until(
            async () =>
            {
                child = await system.Query.Worker(childWorkerId);
                return child?.State == WorkerState.Canceled;
            },
            "Expected the child worker to settle as canceled before retention purged it.",
            timeout: TimeSpan.FromSeconds(10));
        await TestEventually.Until(
            async () => await system.Query.Worker(childWorkerId) is null,
            "Expected retention to purge the canceled child worker for the failed workflow.",
            timeout: TimeSpan.FromSeconds(10));
        await TestEventually.Until(
            () => system.WorkflowRuntime.Get(handle.RunId.Value) is null,
            "Expected the failed workflow run to disappear after its last child worker was purged.",
            timeout: TimeSpan.FromSeconds(10));
        await TestEventually.Until(
            () => store.GetWorkflowRun(handle.RunId.Value) is null,
            "Expected the persisted failed workflow run to disappear after its last child worker was purged.",
            timeout: TimeSpan.FromSeconds(10));

        Assert.Contains(handle.RunId.Value, store.DeletedWorkflowRuns);
    }

    [Fact]
    public async Task PurgeFinalWorkflowRunAfterChildrenArePurgedByRetention()
    {
        var deleting = new TaskCompletionSource<WorkerId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new TestWorkflowPersistenceStore
        {
            BeforeDeleteFinal = workers =>
            {
                deleting.TrySetResult(Assert.Single(workers).WorkerId);
                return releaseDelete.Task;
            },
        };
        var slowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create(
                    "sample.retained.fast",
                    configuration: WorkConfiguration.Default with
                    {
                        Retention = WorkRetentionConfiguration.Default with
                        {
                            PurgeInterval = TimeSpan.FromMilliseconds(20),
                            MaximumFinalWorkers = 10,
                        },
                    }),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
            builder.AddWork(
                WorkDefinition.Create(
                    "sample.retained.slow",
                    configuration: WorkConfiguration.Default with
                    {
                        Retention = WorkRetentionConfiguration.Default with
                        {
                            PurgeInterval = TimeSpan.FromMilliseconds(20),
                            MaximumFinalWorkers = 10,
                        },
                    }),
                async (_, _, cancellationToken) =>
                {
                    await slowRelease.Task.WaitAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                });
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.completed.child-lifetime.retry",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .DispatchWork("fast", Work("sample.retained.fast"))
                    .DispatchWork("slow", Work("sample.retained.slow")));
        });

        using var provider = services.BuildServiceProvider();
        var system = GetNamedSystem(provider, "workflow-tests");
        await system.Start();

        var handle = await system.WorkflowRuntime.Start(
            "workflow.completed.child-lifetime.retry",
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        WorkerId fastWorkerId;
        try
        {
            // Keep the durable row present across a retention pass. The slow child is still blocked.
            fastWorkerId = await deleting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var started = DateTimeOffset.UtcNow;
            await TestEventually.Until(
                () => system.WorkerOperations.RetentionDiagnostics.LastRunAt >= started ||
                    system.WorkerOperations.RetentionDiagnostics.TotalPurgedCount > 0,
                "Expected retention to inspect the completed worker while deletion was pending.");
            var snapshot = Assert.IsType<WorkflowRunSnapshot>(system.WorkflowRuntime.Get(handle.RunId!.Value));
            Assert.Equal(WorkflowRunStatus.Running, snapshot.Status);
            Assert.Equal(fastWorkerId, Assert.Single(snapshot.Steps.Single(step => step.Name == "fast").WorkerIds));
            Assert.Equal(WorkCompletionStatus.Completed, Assert.Single(snapshot.ChildReceipts).CompletionStatus);
            Assert.Equal(WorkerState.Completed, (await system.Query.Worker(fastWorkerId))?.State);
            Assert.True(await store.DurableWorkerExists(fastWorkerId));
        }
        finally
        {
            releaseDelete.TrySetResult();
        }

        await TestEventually.Until(
            async () => await system.Query.Worker(fastWorkerId) is null,
            "Expected retention to purge the completed fast child while the workflow was still running.",
            timeout: TimeSpan.FromSeconds(20));

        Assert.False(await store.DurableWorkerExists(fastWorkerId));
        slowRelease.TrySetResult();

        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.NotNull(store.GetWorkflowRun(handle.RunId!.Value));

        var slowWorkerId = completion.Run!.Steps
            .Single(step => step.Name == "slow")
            .WorkerIds
            .Single();
        await TestEventually.Until(
            async () => await system.Query.Worker(slowWorkerId) is null,
            "Expected retention to purge the final slow child after the workflow completed.",
            timeout: TimeSpan.FromSeconds(20));
        await TestEventually.Until(
            () => system.WorkflowRuntime.Get(handle.RunId.Value) is null,
            "Expected the final workflow run to disappear after retention purged its last child workers.",
            timeout: TimeSpan.FromSeconds(10));
        await TestEventually.Until(
            () => store.GetWorkflowRun(handle.RunId.Value) is null,
            "Expected the persisted final workflow run to disappear after retention purged its last child workers.",
            timeout: TimeSpan.FromSeconds(10));

        Assert.Contains(handle.RunId.Value, store.DeletedWorkflowRuns);
    }

    private static async Task StopWithTimeout(IWorkSystem system, TimeSpan timeoutAfter)
    {
        using var timeout = new CancellationTokenSource(timeoutAfter);
        await system.Stop(timeout.Token);
    }

    private static InMemoryWorkSystem GetNamedSystem(ServiceProvider provider, string name)
    {
        var registry = provider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(registry.TryGet(name, out var system));
        return Assert.IsType<InMemoryWorkSystem>(system);
    }

    private static ServiceProvider CreateDurableParallelWorkflowProvider(
        TestWorkflowPersistenceStore store,
        Func<CancellationToken, Task> alpha,
        Func<CancellationToken, Task> beta)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.alpha"),
                async (_, _, cancellationToken) =>
                {
                    await alpha(cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.beta"),
                async (_, _, cancellationToken) =>
                {
                    await beta(cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.parallel",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .RunParallel("dispatch", parallel => parallel
                        .DispatchWork("alpha", Work("sample.alpha"))
                        .DispatchWork("beta", Work("sample.beta")))
                    .Join("join"));
        });

        return services.BuildServiceProvider();
    }

    private static ServiceProvider CreateAuthorizedDurableWorkflowProvider(
        TestWorkflowPersistenceStore store,
        IWorkAuthorizationGroupProvider groupProvider,
        Func<CancellationToken, Task> executeChild)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddSingleton(groupProvider);
        services.AddSingleton<IWorkAuthorizationGroupProvider>(groupProvider);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(true);
            builder.AddWork(
                WorkDefinition.Create("sample.authorized.durable"),
                async (_, _, cancellationToken) =>
                {
                    await executeChild(cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)),
                authorization => authorization.AllowOperateToGroups("workflow.operators"));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.authorized",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow.DispatchWork("dispatch", Work("sample.authorized.durable")),
                authorization => authorization.AllowOperateToGroups("workflow.operators"));
        });

        return services.BuildServiceProvider();
    }

    private static ServiceProvider CreateDurableWorkflowInputRecoveryProvider(
        TestWorkflowPersistenceStore store,
        Func<CancellationToken, Task> block,
        Action<WorkInput?> archive)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.workflow-input.block"),
                async (_, _, cancellationToken) =>
                {
                    await block(cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.workflow-input.archive"),
                (_, input, _) =>
                {
                    archive(input);
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.workflow-input.recovery",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow => workflow
                    .DispatchWork("block", Work("sample.workflow-input.block"))
                    .Join("join")
                    .DispatchWorkFromWorkflowInput("archive", Work("sample.workflow-input.archive")));
        });

        return services.BuildServiceProvider();
    }

    private static ServiceProvider CreateDurableDispatchEachWorkflowProvider(
        TestWorkflowPersistenceStore store,
        Func<CancellationToken, Task> load,
        Func<string, CancellationToken, Task> process)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("workflow-tests", builder =>
        {
            builder.RequireAuthorization(false);
            builder.AddWork(
                WorkDefinition.Create("sample.load"),
                async (_, _, cancellationToken) =>
                {
                    await load(cancellationToken);
                    return WorkExecutionResult.Success(
                        WorkOutput.FromJson("""{"items":[{"id":"alpha"},{"id":"beta"}]}"""));
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWork(
                WorkDefinition.Create("sample.process"),
                async (_, input, cancellationToken) =>
                {
                    var item = input?.ToValue<DispatchEachItem>()
                        ?? throw new InvalidOperationException("Expected dispatch-each item input.");
                    await process(item.Id, cancellationToken);
                    return WorkExecutionResult.Success();
                },
                configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
            builder.AddWorkflow(
                WorkflowDefinition.Create(
                    "workflow.durable.dispatch-each",
                    coordination: WorkflowCoordinationConfiguration.Durable),
                workflow =>
                {
                    var load = workflow.DispatchWork<DispatchEachSourceOutput>("load", Work("sample.load"));
                    workflow
                        .DispatchEach("fan-out", load, Work("sample.process"), output => output.Items)
                        .Join("join");
                });
        });

        return services.BuildServiceProvider();
    }

    private static IReadOnlySet<string> Groups(params string[] groups)
        => new HashSet<string>(groups, StringComparer.OrdinalIgnoreCase);

    private sealed class TestWorkflowGroupProvider(IReadOnlyDictionary<string, IReadOnlySet<string>> groupsByActor)
        : IWorkAuthorizationGroupProvider
    {
        public ValueTask<IReadOnlySet<string>> GetGroups(
            WorkActor actor,
            string? systemName,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlySet<string>>(actor.Id is not null && groupsByActor.TryGetValue(actor.Id, out var groups)
                ? groups
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    private sealed class AsyncTrackingWorkflowGroupProvider(string actorId, string group)
        : IWorkAuthorizationGroupProvider
    {
        private readonly ConcurrentQueue<(string? ActorId, string? SystemName)> calls = new();

        public IReadOnlyCollection<(string? ActorId, string? SystemName)> Calls => [.. this.calls];

        public async ValueTask<IReadOnlySet<string>> GetGroups(
            WorkActor actor,
            string? systemName,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            this.calls.Enqueue((actor.Id, systemName));
            return actor.Id == actorId
                ? Groups(group)
                : Groups();
        }
    }

    private sealed class TransientWorkflowGroupProvider(
        string actorId,
        string group,
        int failuresBeforeSuccess) : IWorkAuthorizationGroupProvider
    {
        internal const string SensitiveFailureText = "directory.internal.example:636 credential rejected";
        private int callCount;

        public int CallCount => Volatile.Read(ref this.callCount);

        public async ValueTask<IReadOnlySet<string>> GetGroups(
            WorkActor actor,
            string? systemName,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref this.callCount) <= failuresBeforeSuccess)
            {
                throw new InvalidOperationException(SensitiveFailureText);
            }

            return actor.Id == actorId ? Groups(group) : Groups();
        }
    }

    private sealed class CancellableWorkflowGroupProvider(string actorId, string group)
        : IWorkAuthorizationGroupProvider
    {
        private int shouldBlock;

        public TaskCompletionSource CancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Block() => Volatile.Write(ref this.shouldBlock, 1);

        public void Allow() => Volatile.Write(ref this.shouldBlock, 0);

        public async ValueTask<IReadOnlySet<string>> GetGroups(
            WorkActor actor,
            string? systemName,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref this.shouldBlock) != 0)
            {
                using var registration = cancellationToken.Register(() => this.CancellationObserved.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return actor.Id == actorId ? Groups(group) : Groups();
        }
    }

    private sealed class ThrowingLifecycleObserver : IWorkSystemLifecycleObserver
    {
        public bool StoppingCalled { get; private set; }

        public bool StoppedCalled { get; private set; }

        public Task SystemStopping(
            IWorkSystem system,
            WorkOrigin origin,
            CancellationToken cancellationToken = default)
        {
            this.StoppingCalled = true;
            throw new InvalidOperationException("observer stopping failed");
        }

        public Task SystemStopped(
            IWorkSystem system,
            CancellationToken cancellationToken = default)
        {
            this.StoppedCalled = true;
            throw new InvalidOperationException("observer stopped failed");
        }
    }

    internal sealed class TestWorkflowPersistenceStore : IWorkPersistenceStore
    {
        private readonly Lock sync = new();
        private readonly Queue<WorkQueueDurabilityEnqueueRequest> pending = [];
        private readonly Dictionary<WorkflowRunId, WorkflowRunPersistenceRecord> workflowRuns = [];
        private bool requireWorkflowReadBeforeNextClaim;

        public List<WorkflowPersistenceInitializationContext> WorkflowInitializations { get; } = [];

        public List<WorkflowPersistenceReadRequest> WorkflowReadRequests { get; } = [];

        public List<WorkflowPersistenceTransactionRequest> WorkflowTransactionRequests { get; } = [];

        public List<WorkflowRunPersistenceRecord> WorkflowUpserts { get; } = [];

        public List<WorkQueueDurabilityEnqueueRequest> Enqueued { get; } = [];

        public List<WorkerId> DeletedFinalWorkers { get; } = [];

        public List<WorkflowRunId> DeletedWorkflowRuns { get; } = [];

        public Func<IReadOnlyList<WorkQueueDurabilityCleanupRequest>, Task>? BeforeDeleteFinal { get; init; }

        public Func<WorkflowRunPersistenceRecord, CancellationToken, Task>? BeforeWorkflowUpsert { get; init; }

        public WorkflowRunPersistenceRecord? GetWorkflowRun(WorkflowRunId runId)
        {
            lock (this.sync)
            {
                return this.workflowRuns.TryGetValue(runId, out var run) ? run : null;
            }
        }

        public Task Initialize(WorkQueueDurabilityInitializationContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task InitializeWorkflows(
            WorkflowPersistenceInitializationContext context,
            CancellationToken cancellationToken = default)
        {
            lock (this.sync)
            {
                this.WorkflowInitializations.Add(context);
            }

            return Task.CompletedTask;
        }

        public Task Enqueue(WorkQueueDurabilityEnqueueRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Transaction is TestWorkflowPersistenceTransaction transaction)
            {
                transaction.Enqueued.Add(request);
                return Task.CompletedTask;
            }

            lock (this.sync)
            {
                this.EnqueueLocked(request);
            }

            return Task.CompletedTask;
        }

        public Task ReserveIdempotency(WorkIdempotencyPersistenceRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IWorkflowPersistenceTransaction> BeginWorkflowTransaction(
            WorkflowPersistenceTransactionRequest request,
            CancellationToken cancellationToken = default)
        {
            lock (this.sync)
            {
                this.WorkflowTransactionRequests.Add(request);
            }

            return Task.FromResult<IWorkflowPersistenceTransaction>(new TestWorkflowPersistenceTransaction(this));
        }

        public async IAsyncEnumerable<WorkQueueDurabilityEntry> ClaimReady(
            WorkQueueDurabilityClaimRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            List<WorkQueueDurabilityEnqueueRequest> claimed = [];
            lock (this.sync)
            {
                if (this.requireWorkflowReadBeforeNextClaim && this.WorkflowReadRequests.Count == 0)
                {
                    throw new InvalidOperationException(
                        "Expected durable workflow runs to be loaded before durable child work was claimed.");
                }

                this.requireWorkflowReadBeforeNextClaim = false;
                while (this.pending.TryDequeue(out var entry))
                {
                    claimed.Add(entry);
                }
            }

            foreach (var entry in claimed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new WorkQueueDurabilityEntry(
                    new WorkQueueDurabilityLease(entry.WorkerId, request.OwnerId, Guid.NewGuid().ToString("N")),
                    entry.Definition.Name,
                    entry.Input,
                    entry.Options,
                    entry.Configuration,
                    entry.RequestContext,
                    entry.CreatedAt)
                {
                    WorkflowProvenance = entry.WorkflowProvenance,
                };
            }

            await Task.CompletedTask;
        }

        public Task RenewLeases(
            IReadOnlyList<WorkQueueDurabilityLease> leases,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RetainFailed(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public async Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            CancellationToken cancellationToken = default)
        {
            if (this.BeforeDeleteFinal is not null)
            {
                await this.BeforeDeleteFinal(workers);
            }

            lock (this.sync)
            {
                this.DeletedFinalWorkers.AddRange(workers.Select(worker => worker.WorkerId));
            }
        }

        public Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            IWorkQueueDurabilityTransaction transaction,
            CancellationToken cancellationToken = default)
            => this.DeleteFinal(workers, cancellationToken);

        public Task<bool> DurableWorkerExists(
            WorkerId workerId,
            CancellationToken cancellationToken = default)
        {
            lock (this.sync)
            {
                return Task.FromResult(
                    this.Enqueued.Any(entry => entry.WorkerId == workerId) &&
                    !this.DeletedFinalWorkers.Contains(workerId));
            }
        }

        public async IAsyncEnumerable<WorkflowRunPersistenceRecord> ListWorkflowRuns(
            WorkflowPersistenceReadRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            List<WorkflowRunPersistenceRecord> runs;
            lock (this.sync)
            {
                this.WorkflowReadRequests.Add(request);
                runs = [.. this.workflowRuns.Values
                    .Where(run => string.Equals(run.PersistenceScope, request.PersistenceScope, StringComparison.Ordinal))
                    .OrderBy(run => run.CreatedAt)];
            }

            foreach (var run in runs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return run;
            }

            await Task.CompletedTask;
        }

        public async Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            CancellationToken cancellationToken = default)
        {
            if (this.BeforeWorkflowUpsert is not null)
            {
                await this.BeforeWorkflowUpsert(run, cancellationToken);
            }

            lock (this.sync)
            {
                this.WorkflowUpserts.Add(run);
                this.workflowRuns[run.RunId] = run;
            }
        }

        public Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
        {
            ((TestWorkflowPersistenceTransaction)transaction).WorkflowUpsertHistory.Add(run);
            ((TestWorkflowPersistenceTransaction)transaction).WorkflowUpserts[run.RunId] = run;
            return Task.CompletedTask;
        }

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            CancellationToken cancellationToken = default)
        {
            lock (this.sync)
            {
                this.workflowRuns.Remove(request.RunId);
                this.DeletedWorkflowRuns.Add(request.RunId);
            }

            return Task.CompletedTask;
        }

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
        {
            ((TestWorkflowPersistenceTransaction)transaction).WorkflowDeletes.Add(request.RunId);
            return Task.CompletedTask;
        }

        public void Requeue(WorkerId workerId)
        {
            lock (this.sync)
            {
                var request = this.Enqueued.LastOrDefault(entry => entry.WorkerId == workerId)
                    ?? throw new InvalidOperationException($"Expected durable worker '{workerId.Value:D}'.");
                this.pending.Enqueue(request);
            }
        }

        public void RequireWorkflowReadBeforeNextClaim()
        {
            lock (this.sync)
            {
                this.WorkflowReadRequests.Clear();
                this.requireWorkflowReadBeforeNextClaim = true;
            }
        }

        private void EnqueueLocked(WorkQueueDurabilityEnqueueRequest request)
        {
            this.Enqueued.Add(request);
            this.pending.Enqueue(request);
        }

        private sealed class TestWorkflowPersistenceTransaction(TestWorkflowPersistenceStore store)
            : IWorkflowPersistenceTransaction
        {
            public List<WorkQueueDurabilityEnqueueRequest> Enqueued { get; } = [];

            public Dictionary<WorkflowRunId, WorkflowRunPersistenceRecord> WorkflowUpserts { get; } = [];

            public List<WorkflowRunPersistenceRecord> WorkflowUpsertHistory { get; } = [];

            public List<WorkflowRunId> WorkflowDeletes { get; } = [];

            public ValueTask DisposeAsync()
                => ValueTask.CompletedTask;

            public Task Commit(CancellationToken cancellationToken = default)
            {
                lock (store.sync)
                {
                    foreach (var request in this.Enqueued)
                    {
                        store.EnqueueLocked(request);
                    }

                    store.WorkflowUpserts.AddRange(this.WorkflowUpsertHistory);
                    foreach (var upsert in this.WorkflowUpserts.Values)
                    {
                        store.workflowRuns[upsert.RunId] = upsert;
                    }

                    foreach (var runId in this.WorkflowDeletes)
                    {
                        store.workflowRuns.Remove(runId);
                        store.DeletedWorkflowRuns.Add(runId);
                    }
                }

                return Task.CompletedTask;
            }
        }
    }

    private static WorkDefinition Work(string name)
        => WorkDefinition.Create(name);

    private static IEnumerable<WorkProfileSnapshotNode> FlattenProfile(WorkProfileSnapshotNode node)
    {
        yield return node;
        foreach (var child in node.Children)
        {
            foreach (var descendant in FlattenProfile(child))
            {
                yield return descendant;
            }
        }
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "Workable.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed record DispatchEachItem(string Id);
    private sealed record DispatchEachSourceOutput(IReadOnlyList<DispatchEachItem> Items);
    private sealed record WorkflowInputPayload(string ExternalKey);

    private sealed record WorkflowAuthorizationInput(bool Allowed);
}
