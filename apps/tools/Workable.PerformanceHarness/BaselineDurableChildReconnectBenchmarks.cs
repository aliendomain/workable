using BenchmarkDotNet.Attributes;

namespace Workable.PerformanceHarness;

[MemoryDiagnoser]
[ShortRunJob]
[InvocationCount(1)]
/// <summary>
/// Benchmarks recovery paths that reconnect durable child workers to partially completed workflow runs.
/// </summary>
public class BaselineDurableChildReconnectBenchmarks
{
    private Guid runId;
    private DurableWorkflowBenchmarkSystem? recovered;
    private WorkerId[] children = [];

    public IEnumerable<int> BranchCounts => BenchmarkScales.RecoveryBranchCounts;

    [ParamsSource(nameof(BranchCounts))]
    public int BranchCount { get; set; }

    [IterationSetup]
    public void IterationSetup() => this.PrepareReconnect().GetAwaiter().GetResult();

    private async Task PrepareReconnect()
    {
        this.children = new WorkerId[this.BranchCount];
        var started = new int[this.BranchCount];
        var remaining = this.BranchCount;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await DurableWorkflowBenchmarkSystem.Create(
            this.BranchCount,
            childExecutorFactory: index => async (context, _, cancellationToken) =>
            {
                if (Interlocked.Increment(ref started[index]) == 1)
                {
                    this.children[index] = context.WorkerId;
                    if (Interlocked.Decrement(ref remaining) == 0)
                    {
                        ready.TrySetResult();
                    }
                }

                if (index != 0)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                return WorkExecutionResult.Success();
            });

        await using (first)
        {
            this.runId = await WorkflowBenchmarkReflection.Start(
                first.System,
                "perf.workflow.durable.parallel",
                BenchmarkRequestContexts.CreateAnonymous("Prepare durable child reconnect benchmark."));
            await DurableWorkflowBenchmarkSystem.WaitForSignal(ready.Task, "all durable children to start");
            await first.StopAfterChildReceipt(this.runId, this.children);
        }

        if (started.Any(count => count != 1) || this.children.Distinct().Count() != this.BranchCount)
        {
            throw new InvalidOperationException("Expected one distinct worker per branch before restart.");
        }

        await DurableWorkflowBenchmarkSystem.ExpireDurableWorkerLeases(first.ConnectionString, first.DurabilitySchemaName);
    }

    [Benchmark]
    public async Task ResumeOnlyIncompleteParallelBranchesOnStartup()
    {
        var resumed = new int[this.BranchCount];
        this.recovered = await DurableWorkflowBenchmarkSystem.Create(
            this.BranchCount,
            childExecutorFactory: index => (context, _, _) =>
            {
                if (this.children[index] != context.WorkerId)
                {
                    throw new InvalidOperationException($"Branch {index} changed worker identity.");
                }

                Interlocked.Increment(ref resumed[index]);
                return Task.FromResult(WorkExecutionResult.Success());
            },
            resetStore: false);
        var runtime = ((InMemoryWorkSystem)this.recovered.System).WorkflowRuntime;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await runtime.WaitForExecutions(timeout.Token);
        var status = runtime.Get(new WorkflowRunId(this.runId))?.Status;
        if (status != WorkflowRunStatus.Completed || resumed[0] != 0 || resumed.Skip(1).Any(count => count != 1))
        {
            throw new InvalidOperationException($"Recovered status '{status}', executions by branch [{string.Join(", ", resumed)}].");
        }
    }

    [IterationCleanup]
    public void IterationCleanup()
        => this.recovered?.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
