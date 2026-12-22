using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Sdk;

namespace Workable.Tests.Modeling;

internal sealed class WorkflowFaultSequence
{
    private sealed record Batch(string Name, string[] Items, WorkflowCanceledChildBehavior Policy, bool Join);
    private sealed record Group(string Name, Batch[] Batches, Group? Nested);
    private const string SystemName = "graphs";
    private readonly ConcurrentDictionary<string, ConcurrentQueue<WorkerId>> calls = new();
    private readonly Dictionary<string, WorkerSnapshot> original = [];
    private readonly Dictionary<string, WorkAction> decisions = [];
    private readonly Dictionary<string, WorkerState> states = [];
    private readonly Dictionary<string, string> dispatchSteps = [];
    private readonly List<string> trace = [];
    private readonly Group root;
    private readonly Batch[] batches;
    private readonly string[] order;
    private enum Scenario { Skip, Block, CancelWorkflow, PauseResume, CancelBlocked, CancelPaused }
    private readonly Scenario scenario;
    private readonly int split;
    private readonly bool durable;
    private readonly bool reviews;
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> outputs = [];
    private WorkflowRunStatus status = WorkflowRunStatus.Blocked;
    private WorkflowRunId run;

    public WorkflowFaultSequence(int seed, bool durable, bool reviews = false)
    {
        this.durable = durable;
        this.reviews = reviews;
        var random = new Random(seed);
        this.scenario = (Scenario)(seed % 6);
        var leaves = new List<Batch>();
        Group Generate(int depth)
        {
            var nested = depth > 1 ? Generate(depth - 1) : null;
            var children = new List<Batch>();
            var count = nested is null ? 2 : random.Next(1, 3);
            for (var i = 0; i < count; i++)
            {
                var n = leaves.Count;
                var policy = (n == 0 ? this.scenario : (Scenario)random.Next(3)) switch
                {
                    Scenario.Block => WorkflowCanceledChildBehavior.Block,
                    Scenario.CancelWorkflow => WorkflowCanceledChildBehavior.CancelWorkflow,
                    _ => WorkflowCanceledChildBehavior.Continue,
                };
                string[] items = n == 0 || random.Next(2) == 0 ? [$"a{n}", $"b{n}"] : [$"a{n}"];
                var join = random.Next(2) == 0;
                if (n == 0 && this.scenario == Scenario.Skip) join = seed / 6 % 2 == 1;
                var batch = new Batch($"batch{n}", items, policy, join);
                children.Add(batch);
                leaves.Add(batch);
                foreach (var item in items)
                {
                    this.dispatchSteps[item] = $"items-{batch.Name}";
                    this.dispatchSteps[$"publish-{item}"] = $"send-{batch.Name}";
                    this.states[item] = reviews && item is "a0" or "a1" ? WorkerState.Suspended : WorkerState.Failed;
                }
            }

            return new Group($"group{depth}", [.. children], nested);
        }

        // Rotate the depth independently of the six control paths.
        this.root = Generate(1 + (seed % 3 + seed / 6) % 3);
        this.batches = [.. leaves];
        this.order = this.states.Keys.ToArray();
        random.Shuffle(this.order);
        if (this.scenario == Scenario.Skip && this.batches[0].Join)
        {
            // Keep a skipped child at a live join through a change of owner.
            var index = Array.IndexOf(this.order, "a0");
            (this.order[0], this.order[index]) = (this.order[index], this.order[0]);
        }
        if (this.scenario == Scenario.CancelWorkflow && this.order[0] == "a0")
        {
            (this.order[0], this.order[1]) = (this.order[1], this.order[0]);
        }
        this.split = this.scenario == Scenario.Skip && this.batches[0].Join ? 1 :
            random.Next(1, this.scenario == Scenario.CancelWorkflow ? Array.IndexOf(this.order, "a0") + 1 : this.order.Length);
        this.trace.Add($"seed={seed} durable={durable} reviews={reviews} scenario={this.scenario} split={this.split}");
        this.trace.Add(string.Join(" ", leaves.Select(b =>
            $"{b.Name}({string.Join(",", b.Items)},{b.Policy},{(b.Join ? "join" : "direct")})")));
        this.trace.Add($"order={string.Join(",", this.order)}");
    }

    public void Register(IWorkSystemBuilder builder)
    {
        builder.RequireAuthorization(false);
        var faults = this.batches.SelectMany(batch => batch.Items).ToHashSet();
        var work = WorkDefinition.Create("process");
        builder.AddWork(work, async (context, input, token) =>
        {
            var key = input!.ToValue<string>()!;
            var attempts = this.calls.GetOrAdd(key, _ => new());
            attempts.Enqueue(context.WorkerId);
            if (key == "gate" && attempts.Count == 1)
            {
                await this.release.Task.WaitAsync(token);
            }
            if (faults.Contains(key))
            {
                var suspended = this.reviews && key is "a0" or "a1";
                if (attempts.Count == 1)
                {
                    if (suspended)
                    {
                        context.Suspend(key, requireApproval: key == "a0");
                    }
                    return WorkExecutionResult.Failure([WorkMessage.Error("first", key)]);
                }
                if (suspended)
                {
                    Assert.NotNull(context.Resolution);
                    var answer = context.Resolution;
                    Assert.Equal(key, answer.Response);
                    Assert.Equal("checker", answer.Actor.Id);
                }
            }

            var batch = this.batches.SingleOrDefault(b => b.Name == key);
            return WorkExecutionResult.Success(WorkOutput.FromValue(batch?.Items ?? [$"publish-{key}"]));
        }, config =>
        {
            if (this.durable) config.QueueDurably();
            if (this.reviews) config.EnableSuspensions();
        });

        void Build(IWorkflowBuilder plan, Group group)
        {
            plan.RunParallel(group.Name, parallel =>
            {
                if (group.Nested is { } nested)
                {
                    parallel.Branch($"branch-{nested.Name}", branch => Build(branch, nested));
                }
                foreach (var batch in group.Batches)
                {
                    parallel.Branch($"branch-{batch.Name}", branch =>
                    {
                        var source = branch.DispatchWork<string[]>(batch.Name, work, WorkInput.FromValue(batch.Name));
                        var outputs = branch.DispatchEach($"items-{batch.Name}", source, work, x => x, batch.Policy)
                            .Outputs<string[]>();
                        if (batch.Join) branch.Join($"wait-{batch.Name}");
                        branch.DispatchEach($"send-{batch.Name}", outputs, work, x => x);
                    });
                }
            });
            plan.Join($"wait-{group.Name}");
            var marker = group == this.root ? "gate" : $"done-{group.Name}";
            plan.DispatchWork(marker, work, WorkInput.FromValue(marker));
        }

        builder.AddWorkflow(WorkflowDefinition.Create("faults", coordination: this.durable
            ? WorkflowCoordinationConfiguration.Durable : WorkflowCoordinationConfiguration.Default), plan =>
        {
            Build(plan, this.root);
            plan.Join("before-finish").DispatchWork("finish", work, WorkInput.FromValue("finish"));
        });
    }

    // Predict a whole branch from the outcomes of its own inputs. Keep the
    // already emitted outputs if the parent is subsequently canceled.
    private bool Pending(Batch batch, string key) => this.states[key] != WorkerState.Completed &&
        !(this.states[key] == WorkerState.Canceled && batch.Policy == WorkflowCanceledChildBehavior.Continue);

    private bool Advance(Group group)
    {
        var ready = group.Nested is null || this.Advance(group.Nested);
        foreach (var batch in group.Batches)
        {
            if (!batch.Items.Any(key => this.Pending(batch, key)))
            {
                foreach (var key in batch.Items.Where(key => this.states[key] == WorkerState.Completed))
                {
                    this.outputs.Add($"publish-{key}");
                }
            }
            else
            {
                ready = false;
            }
        }
        if (ready) this.outputs.Add(group == this.root ? "gate" : $"done-{group.Name}");
        return ready;
    }

    private void Cancel()
    {
        this.status = WorkflowRunStatus.Canceled;
        foreach (var item in this.states.Keys.Where(k => this.states[k] != WorkerState.Completed).ToArray())
        {
            this.states[item] = WorkerState.Canceled;
        }
    }

    public async Task Run(ServiceProvider host, Func<int, Task<ServiceProvider>>? replace = null)
    {
        IWorkSystem System() => host.GetRequiredService<IWorkSystemRegistry>().Default;
        IWorkflowCommandDispatcher Commands() => host.GetRequiredService<IWorkflowCommandDispatcher>();
        var maker = WorkflowBlockers.Maker;
        async Task Parent(WorkflowRunAction action, bool accepted = true)
        {
            this.trace.Add($"parent {action}");
            var result = await Commands().Execute(SystemName, this.run, action, maker);
            Assert.Equal(accepted, result.IsSuccess);
        }

        async Task Check() => await this.Check(System(), host.GetService<IWorkPersistenceStore>());

        try
        {
            await System().Start();
            var start = await Commands().Start(SystemName, "faults", maker,
                new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
            Assert.True(start.IsSuccess, start.ErrorMessage);
            this.run = start.RunId!.Value;
            await Check();
            await Parent(WorkflowRunAction.Pause, accepted: false);

            // Remove the source before the first replay. The branch must use
            // its retained receipt, even when the parent is explicitly started.
            var source = this.calls["batch0"].First();
            var version = (await System().Query.Worker(source))!.Version;
            Assert.True((await System().Workers.Execute(version, WorkAction.Purge)).IsAccepted);
            Assert.Null(await System().Query.Worker(source));
            await Parent(WorkflowRunAction.Start);
            await Check();

            foreach (var key in this.order)
            {
                var cancel = key == "a0" && this.scenario is Scenario.Skip or Scenario.Block or Scenario.CancelWorkflow;
                var worker = this.original[key];
                var action = worker.State == WorkerState.Failed
                    ? cancel ? WorkAction.Cancel : WorkAction.Start
                    : key == "a1" ? WorkAction.Resolve : cancel ? WorkAction.Reject : WorkAction.Approve;
                this.trace.Add($"{action} {key}");
                var reviewer = await System().CreateSession(WorkRequestContext.Create(
                    WorkInvocationChannel.InProcess, new WorkActor("checker"), isAuthenticated: true));
                var request = new WorkerActionRequest(action, worker.State == WorkerState.Suspended ? key : null);
                Assert.True((await reviewer.Workers.Execute(worker.Version, request)).IsAccepted);
                Assert.False((await reviewer.Workers.Execute(worker.Version, request)).IsAccepted);
                this.decisions.Add(key, action);
                this.states[key] = cancel ? WorkerState.Canceled : WorkerState.Completed;
                if (cancel && this.scenario == Scenario.CancelWorkflow)
                {
                    this.Cancel();
                }
                else if (this.Advance(this.root))
                {
                    this.status = WorkflowRunStatus.Running;
                }
                await Check();
                if (this.decisions.Count == this.split)
                {
                    // A completed input can be purged before its sibling is ready to publish.
                    var completed = this.decisions.Keys.FirstOrDefault(k => this.states[k] == WorkerState.Completed);
                    if (completed is not null)
                    {
                        var id = this.original[completed].Id;
                        var current = (await System().Query.Worker(id))!;
                        Assert.True((await System().Workers.Execute(current.Version, WorkAction.Purge)).IsAccepted);
                        Assert.Null(await System().Query.Worker(id));
                        await Check();
                    }
                    if (replace is not null)
                    {
                        this.trace.Add("handoff");
                        await System().Stop();
                        host = await replace(this.states.Count - this.decisions.Count);
                        await System().Start();
                        await Check();
                        foreach (var final in this.decisions.Keys)
                        {
                            Assert.Null(await System().Query.Worker(this.original[final].Id));
                        }
                    }
                    if (this.scenario == Scenario.CancelBlocked) break;
                }
                if (this.status == WorkflowRunStatus.Canceled) break;
            }

            if (this.status == WorkflowRunStatus.Running)
            {
                await Parent(WorkflowRunAction.Pause);
                this.status = WorkflowRunStatus.Paused;
                await Check();
                this.release.TrySetResult();
                if (this.scenario != Scenario.CancelPaused)
                {
                    await Parent(WorkflowRunAction.Start);
                    this.outputs.Add("finish");
                    this.status = WorkflowRunStatus.Completed;
                    await Check();
                }
            }
            if (this.scenario == Scenario.Block)
            {
                await Parent(WorkflowRunAction.Start);
                await Check();
            }
            if (this.status is WorkflowRunStatus.Blocked or WorkflowRunStatus.Paused)
            {
                await Parent(WorkflowRunAction.Cancel);
                this.Cancel();
                await Check();
            }
            await Parent(WorkflowRunAction.Start, accepted: false);
            foreach (var (key, worker) in this.original.Where(pair => pair.Value.State == WorkerState.Suspended))
            {
                var history = await System().Workers.ApprovalHistory(worker.Id);
                if (key == "a0")
                {
                    var audit = Assert.Single(history);
                    Assert.Equal(worker.Suspension!.Id, audit.Request.Id);
                    Assert.Equal(this.decisions.TryGetValue(key, out var action) ? action.ToString() : "Withdrawn", audit.Decision);
                }
                else
                {
                    Assert.Empty(history);
                }
            }
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            throw new XunitException($"{string.Join(" -> ", this.trace)}\nCalls: {string.Join(", ", this.calls.Keys.Order())}\n{error}");
        }
        finally
        {
            this.release.TrySetResult();
            await System().Stop();
        }
    }

    private async Task Check(IWorkSystem system, IWorkPersistenceStore? store)
    {
        var expected = this.states.Keys.Concat(this.batches.Select(batch => batch.Name)).Concat(this.outputs).ToHashSet();
        var adapter = new WorkflowRunViewAdapter();
        var maker = WorkflowBlockers.Maker;
        Dictionary<string, WorkflowStepOperatorView> nodes = [];
        static IEnumerable<WorkflowStepOperatorView> Flatten(IEnumerable<WorkflowStepOperatorView> steps)
            => steps.SelectMany(step => Flatten(step.Steps).Prepend(step));

        WorkerState State(string key) => key == "gate" ? this.status switch
        {
            WorkflowRunStatus.Paused => WorkerState.Paused,
            WorkflowRunStatus.Canceled => WorkerState.Canceled,
            WorkflowRunStatus.Running => WorkerState.Running,
            _ => WorkerState.Completed,
        } : this.states.GetValueOrDefault(key, WorkerState.Completed);
        var settled = expected.Where(k => State(k) is WorkerState.Completed or WorkerState.Canceled).ToArray();
        var pending = this.batches.SelectMany(b => b.Items.Where(key => this.Pending(b, key))).ToHashSet();
        var expectedSteps = expected.GroupBy(StepName).ToArray();
        await TestEventually.Until(async () =>
        {
            var view = await adapter.Run(system, maker, this.run);
            if (view?.Status != this.status || !expected.All(this.calls.ContainsKey)) return false;
            nodes = Flatten(view.Steps).ToDictionary(node => node.Name);
            foreach (var (key, state) in this.states)
            {
                var id = this.calls[key].First();
                var items = nodes[StepName(key)];
                if (!items.ChildWorkerIds.Contains(id.Value)) return false;
                if (state is WorkerState.Failed or WorkerState.Suspended)
                {
                    var current = await system.Query.Worker(id);
                    if (current?.State != state) return false;
                    this.original.TryAdd(key, current);
                    Assert.Equal(this.original[key].Suspension, current.Suspension);
                }
            }
            foreach (var group in expectedSteps)
            {
                var step = nodes[group.Key];
                if (step.Children.Total != group.Count()) return false;
                foreach (var state in group.GroupBy(State))
                {
                    if (step.Children.ByState.GetValueOrDefault(state.Key) != state.Count()) return false;
                }
            }
            return this.status != WorkflowRunStatus.Blocked ||
                view.OutstandingChildren.Total == pending.Count;
        }, $"Expected {this.status} with {pending.Count} blockers and {string.Join(", ", expected)}.");

        Assert.Equal(expected.Order(), this.calls.Keys.Order());
        Assert.Equal(expected.Count, expected.Select(k => this.calls[k].First()).Distinct().Count());
        foreach (var key in expected)
        {
            var id = this.calls[key].First();
            var count = (this.states.ContainsKey(key) && State(key) == WorkerState.Completed) ||
                (key == "gate" && this.status == WorkflowRunStatus.Completed) ? 2 : 1;
            Assert.Equal(Enumerable.Repeat(id, count), this.calls[key].ToArray());
            Assert.Contains(id.Value, nodes[StepName(key)].ChildWorkerIds);
        }
        if (this.status == WorkflowRunStatus.Blocked)
        {
            var summary = Assert.Single((await adapter.Runs(system, maker)).Runs);
            Assert.Equal(pending.Count, summary.OutstandingChildren.Total);
            foreach (var batch in this.batches.Where(b => b.Join))
            {
                var join = nodes[$"wait-{batch.Name}"];
                var ids = batch.Items.Where(pending.Contains).Select(key => this.original[key].Id.Value).Order().ToArray();
                Assert.Equal(ids, join.ChildWorkerIds.Order());
                var page = await adapter.StepChildren(system, maker, this.run, join.Name);
                Assert.Equal(ids.Length, page!.TotalCount);
                Assert.Equal(ids, page.Workers.Select(worker => worker.WorkerId).Order());
            }
        }
        if (store is not null)
        {
            WorkflowRunPersistenceRecord? saved = null;
            await TestEventually.Until(async () =>
            {
                await foreach (var row in store.ListWorkflowRuns(new(SystemName)))
                {
                    saved = row;
                    return row.Status == this.status && row.ChildReceipts.Count == settled.Length;
                }
                return false;
            }, $"Expected {this.status} with {settled.Length} saved receipts.");
            Assert.Equal(this.run, saved!.RunId);
            foreach (var key in settled)
            {
                var receipt = Assert.Single(saved.ChildReceipts, r => r.WorkerId == this.calls[key].First());
                Assert.Equal(State(key), receipt.State);
                Assert.Equal(StepName(key), receipt.StepName);
            }
            foreach (var step in saved.Steps.Where(step => step.Kind is WorkflowStepKind.DispatchWork or WorkflowStepKind.DispatchEach))
            {
                Assert.Equal(nodes[step.Name].ChildWorkerIds.Order(), step.WorkerIds.Select(id => id.Value).Order());
            }
        }

        string StepName(string key) => this.dispatchSteps.GetValueOrDefault(key, key);
    }
}
