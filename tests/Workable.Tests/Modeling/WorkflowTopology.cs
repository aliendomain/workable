using System.Collections.Concurrent;

namespace Workable.Tests.Modeling;

// Model a sequence of dispatches, parallel branch bodies and joins. One dispatch
// fails once. Every other worker can finish without waiting for the test driver.
internal sealed class WorkflowTopology
{
    private abstract record Step(string Name);
    private sealed record Leaf(string Name) : Step(Name);
    private sealed record Join(string Name) : Step(Name);
    private sealed record Fork(string Name, Branch[] Branches) : Step(Name);
    private sealed record Branch(string Name, Step[] Steps);

    private readonly Step[] root;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<WorkerId>> calls = new();
    private readonly Dictionary<string, WorkerId> identities = [];
    public const string Workflow = "topology";
    public const string Fault = "retry";

    public WorkflowTopology(int seed)
    {
        var random = new Random(seed);
        var index = 0;
        Leaf Work() => new($"work-{++index}");
        Join Barrier() => new($"join-{++index}");

        // Grow one path to a known depth. Other branches can introduce their own
        // nested groups, joins before the group, and work after the local join.
        Fork Group(int depth, bool injectFailure)
        {
            var branches = new Branch[random.Next(2, 4)];
            var path = random.Next(branches.Length);
            for (var i = 0; i < branches.Length; i++)
            {
                var onPath = i == path;
                var body = new List<Step>();
                if (random.Next(2) == 0)
                {
                    body.Add(Work());
                    if (random.Next(2) == 0)
                    {
                        body.Add(Barrier());
                    }
                }

                var fail = onPath && injectFailure;
                body.Add(depth > 1 && (onPath || random.Next(4) == 0)
                    ? Group(depth - 1, fail)
                    : fail ? new Leaf(Fault) : Work());
                if (random.Next(2) == 0)
                {
                    body.Add(Work());
                }
                if (random.Next(2) == 0)
                {
                    body.Add(Barrier());
                    if (random.Next(2) == 0)
                    {
                        body.Add(Work());
                    }
                }
                branches[i] = new Branch($"branch-{++index}", [.. body]);
            }

            return new Fork($"parallel-{++index}", branches);
        }

        var failBeforeGroup = seed % 5 == 0;
        var steps = new List<Step> { failBeforeGroup ? new Leaf(Fault) : Work() };
        steps.Add(Group(1 + seed % 3, !failBeforeGroup));
        if (seed % 4 != 0)
        {
            steps.Add(Barrier());
            steps.Add(Work());
        }

        this.root = [.. steps];
        this.Blocked = this.Evaluate(repaired: false);
        this.Completed = this.Evaluate(repaired: true);
    }

    public sealed class Prediction
    {
        public HashSet<string> Dispatched { get; } = [];
        public HashSet<string> Joined { get; } = [];
        public HashSet<string> BlockedGroups { get; } = [];
        public Dictionary<string, string[]> Members { get; } = [];
        public string? BlockedJoin { get; set; }
    }

    public Prediction Blocked { get; }
    public Prediction Completed { get; }
    public WorkerId FailedWorker => this.identities[Fault];

    // A branch can return with a failed child still outstanding. Only a join
    // in that branch prevents its remaining steps from being dispatched.
    private Prediction Evaluate(bool repaired)
    {
        var expected = new Prediction();
        (bool Outstanding, bool Stopped) Visit(Step[] steps)
        {
            var outstanding = false;
            foreach (var step in steps)
            {
                switch (step)
                {
                    case Leaf leaf:
                        expected.Dispatched.Add(leaf.Name);
                        outstanding |= !repaired && leaf.Name == Fault;
                        break;
                    case Join join when outstanding:
                        expected.BlockedJoin = join.Name;
                        return (true, true);
                    case Join join:
                        expected.Joined.Add(join.Name);
                        break;
                    case Fork fork:
                        var stopped = false;
                        var members = new List<string>();
                        foreach (var branch in fork.Branches)
                        {
                            var before = expected.Dispatched.ToHashSet();
                            var child = Visit(branch.Steps);
                            var dispatched = expected.Dispatched.Except(before).ToArray();
                            expected.Members.Add(branch.Name, dispatched);
                            members.AddRange(dispatched);
                            outstanding |= child.Outstanding;
                            if (child.Stopped)
                            {
                                expected.BlockedGroups.Add(branch.Name);
                                stopped = true;
                            }
                        }
                        expected.Members.Add(fork.Name, [.. members]);
                        if (stopped)
                        {
                            expected.BlockedGroups.Add(fork.Name);
                            return (true, true);
                        }
                        break;
                }
            }

            return (outstanding, false);
        }

        Visit(this.root);
        return expected;
    }

    public void Register(IWorkSystemBuilder builder, bool durable)
    {
        builder.RequireAuthorization(false);
        var work = WorkDefinition.Create("node");
        builder.AddWork(work, (context, input, _) =>
        {
            var name = input!.ToValue<string>()!;
            var attempts = this.calls.GetOrAdd(name, _ => new());
            attempts.Enqueue(context.WorkerId);
            return Task.FromResult(name == Fault && attempts.Count == 1
                ? WorkExecutionResult.Failure([WorkMessage.Error("retry", "First attempt failed.")])
                : WorkExecutionResult.Success());
        }, config =>
        {
            if (durable)
            {
                config.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1));
            }
        });

        void Build(IWorkflowBuilder plan, Step[] steps)
        {
            foreach (var step in steps)
            {
                switch (step)
                {
                    case Leaf leaf:
                        plan.DispatchWork(leaf.Name, work, WorkInput.FromValue(leaf.Name));
                        break;
                    case Join join:
                        plan.Join(join.Name);
                        break;
                    case Fork fork:
                        plan.RunParallel(fork.Name, parallel =>
                        {
                            foreach (var branch in fork.Branches)
                            {
                                parallel.Branch(branch.Name, child => Build(child, branch.Steps));
                            }
                        });
                        break;
                }
            }
        }

        builder.AddWorkflow(WorkflowDefinition.Create(Workflow, coordination: durable
            ? WorkflowCoordinationConfiguration.Durable
            : WorkflowCoordinationConfiguration.Default), plan => Build(plan, this.root));
    }

    public async Task Check(IWorkSystem system, WorkflowRunId run, bool repaired)
    {
        var expected = repaired ? this.Completed : this.Blocked;
        var adapter = new WorkflowRunViewAdapter();
        var context = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var detail = await adapter.Run(system, context, run);
        Assert.Equal(repaired ? WorkflowRunStatus.Completed : WorkflowRunStatus.Blocked, detail!.Status);
        var nodes = Flatten(detail.Steps).ToDictionary(step => step.Name);
        Assert.Equal(expected.Dispatched.Order(), this.calls.Keys.Order());
        foreach (var name in expected.Dispatched)
        {
            var id = new WorkerId(Assert.Single(nodes[name].ChildWorkerIds));
            this.identities.TryAdd(name, id);
            Assert.Equal(this.identities[name], id);
            var count = repaired && name == Fault ? 2 : 1;
            Assert.Equal(Enumerable.Repeat(id, count), this.calls[name].ToArray());
        }

        foreach (var name in this.Completed.Dispatched.Except(expected.Dispatched))
        {
            Assert.Equal(WorkflowOperatorNodeStatus.Pending, nodes[name].Status);
            Assert.Empty(nodes[name].ChildWorkerIds);
        }

        Assert.Equal(expected.Dispatched.Count, this.identities.Values.Distinct().Count());
        Assert.Equal(repaired ? 0 : 1, detail.OutstandingChildren.Total);
        if (expected.BlockedJoin is { } waiting)
        {
            Assert.Equal(WorkflowOperatorNodeStatus.Blocked, nodes[waiting].Status);
            Assert.Equal(this.FailedWorker.Value, Assert.Single(nodes[waiting].ChildWorkerIds));
            var page = await adapter.StepChildren(system, context, run, waiting, take: 1);
            Assert.Equal(1, page!.TotalCount);
            Assert.Equal(this.FailedWorker.Value, Assert.Single(page.Workers).WorkerId);
        }

        foreach (var name in expected.BlockedGroups)
        {
            Assert.Equal(WorkflowOperatorNodeStatus.Blocked, nodes[name].Status);
        }

        foreach (var (group, members) in expected.Members)
        {
            var ids = members.Select(name => this.identities[name].Value).Order().ToArray();
            Assert.Equal(ids, nodes[group].ChildWorkerIds.Order());
            var page = await adapter.StepChildren(system, context, run, group, take: 1);
            Assert.Equal(ids.Length, page!.TotalCount);
            Assert.Contains(Assert.Single(page.Workers).WorkerId, ids);
        }

        foreach (var name in expected.Joined)
        {
            Assert.Equal(WorkflowOperatorNodeStatus.Completed, nodes[name].Status);
            Assert.Empty(nodes[name].ChildWorkerIds);
            var page = await adapter.StepChildren(system, context, run, name);
            Assert.Equal(0, page!.TotalCount);
        }

        if (repaired)
        {
            Assert.All(nodes.Values, step => Assert.Equal(WorkflowOperatorNodeStatus.Completed, step.Status));
        }
    }

    private static IEnumerable<WorkflowStepOperatorView> Flatten(IReadOnlyList<WorkflowStepOperatorView> steps)
        => steps.SelectMany(step => Flatten(step.Steps).Prepend(step));

    public override string ToString()
    {
        static string Print(Step[] steps) => string.Join(" ", steps.Select(step => step is Fork fork
            ? $"{fork.Name}({string.Join(" | ", fork.Branches.Select(branch => $"{branch.Name}[{Print(branch.Steps)}]"))})"
            : step.Name));
        return Print(this.root);
    }
}
