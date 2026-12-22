using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    // The join has three independent prerequisites. Each can settle exactly once.
    private sealed class WorkflowModel(WorkflowCanceledChildBehavior policy)
    {
        public Dictionary<string, WorkerState> States { get; } = new()
        {
            ["review"] = WorkerState.Suspended,
            ["choice"] = WorkerState.Suspended,
            ["retry"] = WorkerState.Failed,
        };

        public string? Decision { get; private set; }
        public WorkflowRunStatus Status { get; private set; } = WorkflowRunStatus.Blocked;

        public void Apply(WorkAction action)
        {
            switch (action)
            {
                case WorkAction.Approve:
                case WorkAction.Reject:
                    this.Decision = action.ToString();
                    this.States["review"] = action == WorkAction.Approve ? WorkerState.Completed : WorkerState.Canceled;
                    break;
                case WorkAction.Resolve:
                    this.States["choice"] = WorkerState.Completed;
                    break;
                case WorkAction.Start:
                    this.States["retry"] = WorkerState.Completed;
                    break;
                case WorkAction.Cancel:
                    this.CancelRun();
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }

            if (this.States.ContainsValue(WorkerState.Canceled) && policy != WorkflowCanceledChildBehavior.Continue)
            {
                if (policy == WorkflowCanceledChildBehavior.CancelWorkflow)
                {
                    this.CancelRun();
                }

                return;
            }

            if (this.States.Values.All(state => state is WorkerState.Completed or WorkerState.Canceled))
            {
                this.Status = WorkflowRunStatus.Completed;
            }
        }

        private void CancelRun()
        {
            this.Decision ??= "Withdrawn";
            foreach (var item in this.States.Keys.ToArray())
            {
                if (this.States[item] != WorkerState.Completed)
                {
                    this.States[item] = WorkerState.Canceled;
                }
            }

            this.Status = WorkflowRunStatus.Canceled;
        }
    }

    public static TheoryData<WorkflowCanceledChildBehavior, WorkAction, WorkAction, WorkAction, bool> WorkflowOrders()
    {
        var cases = new TheoryData<WorkflowCanceledChildBehavior, WorkAction, WorkAction, WorkAction, bool>();
        foreach (var recover in new[] { false, true })
        {
            // Cover all six child orderings for Continue, with rejection in every position.
            WorkAction[] actions = [WorkAction.Reject, WorkAction.Resolve, WorkAction.Start];
            foreach (var first in actions)
            {
                foreach (var second in actions.Where(action => action != first))
                {
                    var third = actions.Single(action => action != first && action != second);
                    cases.Add(WorkflowCanceledChildBehavior.Continue, first, second, third, recover);
                }
            }

            cases.Add(WorkflowCanceledChildBehavior.Block, WorkAction.Reject, WorkAction.Start, WorkAction.Resolve, recover);
            cases.Add(WorkflowCanceledChildBehavior.Block, WorkAction.Resolve, WorkAction.Start, WorkAction.Approve, recover);
            cases.Add(WorkflowCanceledChildBehavior.CancelWorkflow, WorkAction.Start, WorkAction.Reject, WorkAction.Resolve, recover);
            cases.Add(WorkflowCanceledChildBehavior.CancelWorkflow, WorkAction.Resolve, WorkAction.Cancel, WorkAction.Approve, recover);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(WorkflowOrders))]
    public async Task GeneratedWorkflowOrdersPreserveDependenciesAndReceipts(
        WorkflowCanceledChildBehavior policy, WorkAction first, WorkAction second, WorkAction third, bool recover)
    {
        const string name = "orders";
        const string workflow = "process-orders";
        var model = new WorkflowModel(policy);
        var calls = new ConcurrentDictionary<string, ConcurrentQueue<WorkerId>>();
        void Record(string item, WorkerId id) => calls.GetOrAdd(item, _ => new()).Enqueue(id);

        ServiceProvider Host() => new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(name, builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(WorkDefinition.Create("load"), (context, _, _) =>
                {
                    Record("load", context.WorkerId);
                    return Task.FromResult(WorkExecutionResult.Success(
                        WorkOutput.FromValue(new[] { "review", "choice", "retry" })));
                }, c => c.QueueDurably());
                builder.AddWork(WorkDefinition.Create("process"), (context, input, _) =>
                {
                    var item = input!.ToValue<string>()!;
                    Record(item, context.WorkerId);
                    if (item == "retry")
                    {
                        if (calls[item].Count == 1)
                        {
                            return Task.FromResult(WorkExecutionResult.Failure([WorkMessage.Error("retry", "Retry me.")]));
                        }
                    }
                    else if (context.Resolution is null)
                    {
                        context.Suspend(item, requireApproval: item == "review");
                    }
                    else
                    {
                        Assert.Equal(item, context.Resolution.Response);
                        Assert.Equal("checker", context.Resolution.Actor.Id);
                    }

                    return Task.FromResult(WorkExecutionResult.Success(WorkOutput.FromValue(new[] { item })));
                }, c => c.QueueDurably().EnableSuspensions());
                builder.AddWork(WorkDefinition.Create("finish"), (context, input, _) =>
                {
                    Record($"publish-{input!.ToValue<string>()}", context.WorkerId);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, c => c.QueueDurably());
                builder.AddWorkflow(WorkflowDefinition.Create(workflow, coordination: WorkflowCoordinationConfiguration.Durable),
                    plan =>
                    {
                        var source = plan.DispatchWork<string[]>("load", WorkDefinition.Create("load"));
                        var outputs = plan.DispatchEach("items", source, WorkDefinition.Create("process"), items => items, policy)
                            .Outputs<string[]>();
                        plan.Join("join").DispatchEach("finish", outputs, WorkDefinition.Create("finish"), items => items);
                    });
            }).BuildServiceProvider();

        await using var original = Host();
        await using var replacement = recover ? Host() : null;
        await using var db = await this.OpenConnection();
        var host = original;
        var system = host.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var maker = Reviewer("maker");
        var started = await host.GetRequiredService<IWorkflowCommandDispatcher>().Start(
            name, workflow, maker, new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
        Assert.True(started.IsSuccess, started.ErrorMessage);
        var run = started.RunId!.Value;
        await TestEventually.Until(() => WorkflowStatus(system, run) == "Blocked" && calls.Count == 4,
            "Expected the three children to block the join.");
        var ids = calls.ToDictionary(pair => pair.Key, pair => Assert.Single(pair.Value));
        Assert.Equal(4, ids.Values.Distinct().Count());
        var pending = new Dictionary<string, WorkerSnapshot>();
        foreach (var (item, state) in model.States)
        {
            await WaitForWorkerState(system, ids[item], state);
            pending[item] = (await system.Query.Worker(ids[item]))!;
        }
        var gone = new HashSet<WorkerId>();

        async Task<WorkflowRunPersistenceRecord?> Saved()
        {
            var store = host.GetRequiredService<IWorkPersistenceStore>();
            await foreach (var record in store.ListWorkflowRuns(new(name)))
            {
                Assert.Equal(run, record.RunId);
                return record;
            }

            return null;
        }

        async Task Check()
        {
            await TestEventually.Until(() => WorkflowStatus(system, run) == model.Status.ToString(),
                $"Expected run {model.Status}, observed {WorkflowStatus(system, run)}.");
            var completed = model.Status == WorkflowRunStatus.Completed;
            if (completed)
            {
                foreach (var (item, state) in model.States)
                {
                    if (state == WorkerState.Completed)
                    {
                        var key = $"publish-{item}";
                        ids.TryAdd(key, Assert.Single(calls[key]));
                    }
                }
            }
            Assert.Equal(ids.Count, calls.Count);
            Assert.Equal(ids.Count, ids.Values.Distinct().Count());
            foreach (var (item, id) in ids)
            {
                var state = model.States.GetValueOrDefault(item, WorkerState.Completed);
                if (gone.Contains(id))
                {
                    Assert.Null(await system.Query.Worker(id));
                }
                else
                {
                    await WaitForWorkerState(system, id, state);
                    if (state == WorkerState.Suspended)
                    {
                        Assert.Equal(pending[item].Suspension, (await system.Query.Worker(id))!.Suspension);
                    }
                }

                var executions = model.States.ContainsKey(item) && state == WorkerState.Completed ? 2 : 1;
                Assert.Equal(Enumerable.Repeat(id, executions), calls[item].ToArray());
            }

            var detail = await new WorkflowRunViewAdapter().Run(system, maker, run);
            Assert.Equal(model.Status, detail!.Status);
            var items = Assert.Single(detail.Steps, step => step.Name == "items");
            Assert.Equal(3, items.Children.Total);
            Assert.Equal(0, items.Children.Unavailable);
            foreach (var group in model.States.Values.GroupBy(state => state))
            {
                Assert.Equal(group.Count(), items.Children.ByState[group.Key]);
            }
            var finish = detail.Steps.Single(step => step.Name == "finish");
            Assert.Equal(completed ? WorkflowOperatorNodeStatus.Completed : WorkflowOperatorNodeStatus.Pending, finish.Status);
            var published = ids.Where(pair => pair.Key.StartsWith("publish-", StringComparison.Ordinal))
                .Select(pair => pair.Value.Value).Order().ToArray();
            Assert.Equal(published, finish.ChildWorkerIds.Order());

            var expected = model.States.Keys.Select(item => ids[item]).OrderBy(id => id.Value).ToArray();
            Assert.Equal(expected, WorkflowStepWorkerIds(system, run, "items").OrderBy(id => id.Value));
            // The initial receipt can commit while the parent is still Running.
            // Compare one settled checkpoint with the model, including the join transition.
            var finals = ids.Count(pair => model.States.GetValueOrDefault(pair.Key, WorkerState.Completed)
                is WorkerState.Completed or WorkerState.Canceled);
            var saved = await TestEventually.UntilNotNull(async () =>
            {
                var row = await Saved();
                return row?.Status == model.Status && row.ChildReceipts.Count == finals ? row : null;
            }, $"Expected a persisted {model.Status} run with {finals} receipts.");
            Assert.Equal(expected, saved.Steps.Single(step => step.Name == "items").WorkerIds.OrderBy(id => id.Value));
            Assert.Equal(completed, saved.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Completed);
            Assert.Equal(published, saved.Steps.Single(step => step.Name == "finish").WorkerIds.Select(id => id.Value).Order());
            foreach (var (item, id) in ids)
            {
                var state = model.States.GetValueOrDefault(item, WorkerState.Completed);
                if (state is WorkerState.Completed or WorkerState.Canceled)
                {
                    Assert.Equal(state, Assert.Single(saved.ChildReceipts, r => r.WorkerId == id).State);
                }
            }

            var history = await system.Workers.ApprovalHistory(ids["review"]);
            if (model.Decision is null)
            {
                Assert.Empty(history);
            }
            else
            {
                var audit = Assert.Single(history);
                Assert.Equal(model.Decision, audit.Decision);
                Assert.Equal(pending["review"].Suspension!.Id, audit.Request.Id);
            }
        }

        async Task Purge(WorkerId id)
        {
            var worker = await system.Query.Worker(id);
            Assert.True((await system.Workers.Execute(worker!.Version, WorkAction.Purge)).IsAccepted);
            Assert.Null(await system.Query.Worker(id));
            gone.Add(id);
        }

        await Check();
        await Purge(ids["load"]);
        foreach (var action in new[] { first, second, third })
        {
            this.output.WriteLine($"{action} on {model.Status}");
            var accepted = model.Status == WorkflowRunStatus.Blocked;
            if (action == WorkAction.Cancel)
            {
                Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(system, run, "Cancel")));
            }
            else
            {
                var item = action switch
                {
                    WorkAction.Start => "retry",
                    WorkAction.Resolve => "choice",
                    _ => "review",
                };
                var checker = await system.CreateSession(Reviewer("checker"));
                var request = new WorkerActionRequest(action, action == WorkAction.Start ? null : item);
                var result = await checker.Workers.Execute(pending[item].Version, request);
                Assert.Equal(accepted, result.IsAccepted);
                Assert.False((await checker.Workers.Execute(pending[item].Version, request)).IsAccepted);
            }

            if (accepted)
            {
                model.Apply(action);
            }

            await Check();
            if (action == first)
            {
                var settled = model.States.Single(pair => pair.Value is WorkerState.Completed or WorkerState.Canceled);
                await Purge(ids[settled.Key]);
                await Check();
                if (recover)
                {
                    await system.Stop();
                    await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
                    host = replacement!;
                    system = host.GetRequiredService<IWorkSystemRegistry>().Default;
                    await system.Start();
                    await Check();
                }
            }
        }

        if (model.Status == WorkflowRunStatus.Blocked)
        {
            Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(system, run, "Start")));
            await Check();
            Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(system, run, "Cancel")));
            model.Apply(WorkAction.Cancel);
            await Check();
        }

        Assert.False(WorkflowActionAccepted(await ExecuteWorkflowAction(system, run, "Start")));
        await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0,
            "Expected all child reservations to be released.");
        foreach (var id in ids.Values.Where(id => !gone.Contains(id)))
        {
            await Purge(id);
            if (gone.Count < ids.Count)
            {
                Assert.Equal(model.Status.ToString(), WorkflowStatus(system, run));
                Assert.Equal(model.Status, (await Saved())!.Status);
            }
        }
        Assert.Null(WorkflowStatus(system, run));
        Assert.Null(await Saved());
        await system.Stop();
    }
}
