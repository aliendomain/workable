using System.Collections.Concurrent;

namespace Workable.Tests.Modeling;

// The left branch needs both a and b. The right needs only c. The last
// dispatch depends on both branch outputs. Each input takes two attempts.
internal sealed class WorkflowBlockers(bool durable, bool expandRight, WorkAction rightAction = WorkAction.Start)
{
    public const string Name = "independent-branches";
    public static readonly WorkRequestContext Maker = WorkRequestContext.Create(
        WorkInvocationChannel.InProcess, new WorkActor("maker"), isAuthenticated: true);

    private readonly ConcurrentDictionary<string, ConcurrentQueue<WorkerId>> calls = new();
    private readonly HashSet<string> repaired = [];
    public Dictionary<string, WorkerSnapshot> Original { get; } = [];

    public Func<string, CancellationToken, Task>? BeforeSuccess { get; init; }

    public void Register(IWorkSystemBuilder builder)
    {
        builder.RequireAuthorization(false);
        var work = WorkDefinition.Create("process");
        builder.AddWork(work, async (context, input, token) =>
        {
            var item = input!.ToValue<string>()!;
            var attempts = this.calls.GetOrAdd(item, _ => new());
            attempts.Enqueue(context.WorkerId);
            if (item == "c" && rightAction != WorkAction.Start)
            {
                if (context.Resolution is null)
                {
                    context.Suspend("Release c?", requireApproval: rightAction == WorkAction.Approve);
                }
                Assert.Equal("release", context.Resolution!.Response);
                Assert.Equal("checker", context.Resolution.Actor.Id);
            }
            else if ((item is "a" or "b" or "c") && attempts.Count == 1)
            {
                return WorkExecutionResult.Failure([WorkMessage.Error("first", item)]);
            }

            if (this.BeforeSuccess is not null)
            {
                await this.BeforeSuccess(item, token);
            }

            return item == "c"
                ? WorkExecutionResult.Success(WorkOutput.FromValue(new[] { "right-output" }))
                : WorkExecutionResult.Success();
        }, config =>
        {
            if (durable)
            {
                config.QueueDurably();
                if (rightAction != WorkAction.Start)
                {
                    config.EnableSuspensions();
                }
            }
        });

        builder.AddWorkflow(WorkflowDefinition.Create(Name, coordination: durable
            ? WorkflowCoordinationConfiguration.Durable : WorkflowCoordinationConfiguration.Default),
            plan => plan.RunParallel("branches", group => group
                .Branch("left", left => left.DispatchWork("a", work, WorkInput.FromValue("a"))
                    .DispatchWork("b", work, WorkInput.FromValue("b"))
                    .Join("left-join").DispatchWork("left-output", work, WorkInput.FromValue("left-output")))
                .Branch("right", right =>
                {
                    var c = right.DispatchWork<string[]>("c", work, WorkInput.FromValue("c"));
                    if (expandRight)
                    {
                        right.DispatchEach("right-output", c, work, output => output);
                    }
                    else
                    {
                        right.Join("right-join").DispatchWork("right-output", work, WorkInput.FromValue("right-output"));
                    }
                }))
                .Join("outer").DispatchWork("finish", work, WorkInput.FromValue("finish")));
    }

    public async Task Capture(IWorkSystem system)
    {
        foreach (var item in new[] { "a", "b", "c" })
        {
            WorkerSnapshot? worker = null;
            var expected = item == "c" && rightAction != WorkAction.Start ? WorkerState.Suspended : WorkerState.Failed;
            await TestEventually.Until(async () => this.calls.TryGetValue(item, out var calls) &&
                calls.TryPeek(out var id) && (worker = await system.Query.Worker(id))?.State == expected,
                $"Expected {item} to settle as {expected}.");
            this.Original.Add(item, worker!);
        }
    }

    public async Task Repair(IWorkSystem system, string item)
    {
        var reviewer = await system.CreateSession(WorkRequestContext.Create(
            WorkInvocationChannel.InProcess, new WorkActor("checker"), isAuthenticated: true));
        var action = item == "c" ? rightAction : WorkAction.Start;
        var request = new WorkerActionRequest(action, action == WorkAction.Start ? null : "release");
        var version = this.Original[item].Version;
        Assert.True((await reviewer.Workers.Execute(version, request)).IsAccepted);
        Assert.False((await reviewer.Workers.Execute(version, request)).IsAccepted);
        this.repaired.Add(item);
    }

    public async Task Check(IWorkSystem system, WorkflowRunId run, IWorkPersistenceStore? store = null)
    {
        var left = this.repaired.Contains("a") && this.repaired.Contains("b");
        var right = this.repaired.Contains("c");
        var expected = new HashSet<string> { "a", "b", "c" };
        if (left) expected.Add("left-output");
        if (right) expected.Add("right-output");
        if (left && right) expected.Add("finish");
        var status = left && right ? WorkflowRunStatus.Completed : WorkflowRunStatus.Blocked;
        var outstanding = 3 - this.repaired.Count;
        var adapter = new WorkflowRunViewAdapter();
        WorkflowRunDetailView? view = null;
        await TestEventually.Until(async () =>
        {
            view = await adapter.Run(system, Maker, run);
            return view?.Status == status && view.OutstandingChildren.Total == outstanding &&
                expected.All(this.calls.ContainsKey) &&
                view.Steps.Single(step => step.Name == "branches").Steps.All(branch =>
                    branch.Status == ((branch.Name == "left" ? left : right)
                        ? WorkflowOperatorNodeStatus.Completed : WorkflowOperatorNodeStatus.Blocked));
        }, $"Expected {status} with {outstanding} blockers and calls to {string.Join(", ", expected)}.");

        Assert.Equal(expected.Order(), this.calls.Keys.Order());
        var steps = view!.Steps.Single(step => step.Name == "branches").Steps
            .SelectMany(branch => branch.Steps).Append(view.Steps.Single(step => step.Name == "finish"))
            .ToDictionary(step => step.Name);
        foreach (var key in expected)
        {
            var id = new WorkerId(Assert.Single(steps[key].ChildWorkerIds));
            Assert.Equal(Enumerable.Repeat(id, this.repaired.Contains(key) ? 2 : 1), this.calls[key].ToArray());
            if (this.Original.TryGetValue(key, out var original))
            {
                Assert.Equal(original.Id, id);
                if (!this.repaired.Contains(key))
                {
                    var pending = await system.Query.Worker(id);
                    Assert.Equal(original.State, pending!.State);
                    Assert.Equal(original.Suspension, pending.Suspension);
                }
            }
        }

        var unresolved = this.Original.Where(pair => pair.Key != "c" && !this.repaired.Contains(pair.Key))
            .Select(pair => pair.Value.Id.Value).Order();
        Assert.Equal(unresolved, steps["left-join"].ChildWorkerIds.Order());
        Assert.Equal(left && right ? WorkflowOperatorNodeStatus.Completed : WorkflowOperatorNodeStatus.Pending,
            steps["finish"].Status);
        if (store is not null)
        {
            WorkflowRunPersistenceRecord? saved = null;
            await TestEventually.Until(async () =>
            {
                await foreach (var row in store.ListWorkflowRuns(new("graphs")))
                {
                    saved = row;
                    return row.Status == status && row.ChildReceipts.Count == expected.Count - outstanding;
                }
                return false;
            }, "Expected the same blockers and receipts to survive recovery.");
            Assert.Equal(run, saved!.RunId);
            foreach (var step in saved.Steps.Where(step => steps.ContainsKey(step.Name) && step.Kind != WorkflowStepKind.Join))
            {
                Assert.Equal(steps[step.Name].ChildWorkerIds, step.WorkerIds.Select(id => id.Value));
            }
        }
    }
}
