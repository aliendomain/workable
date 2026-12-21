using System.Collections.Concurrent;
using BenchmarkDotNet.Attributes;
using Microsoft.Data.SqlClient;

namespace Workable.PerformanceHarness;

/// <summary>Serial SQL worker transitions with a warm queue. All costs are per completed worker.</summary>
[MemoryDiagnoser]
[ShortRunJob]
[InvocationCount(1)]
public class DurableWorkerTransitionBenchmarks
{
    private const int Workers = 16;
    private const int Writes = 32;
    private readonly ConcurrentDictionary<WorkerId, int> attempts = new();
    private DurableWorkBenchmarkSystem fixture = null!;
    private IWorkSystemSession requester = null!;
    private IWorkSystemSession reviewer = null!;

    [IterationSetup(Target = nameof(Complete))]
    public void PrepareCompletion() => this.Prepare().GetAwaiter().GetResult();

    [Benchmark(Baseline = true, OperationsPerInvoke = Workers)]
    public Task Complete() => this.Run();

    [IterationSetup(Target = nameof(RetryOnce))]
    public void PrepareRetry() => this.Prepare(
        configure: work => work.RetryTransientFailures(1, TimeSpan.FromMilliseconds(1), TimeSpan.Zero),
        retry: true).GetAwaiter().GetResult();

    [Benchmark(OperationsPerInvoke = Workers)]
    public Task RetryOnce() => this.Run(expectedAttempts: 2);

    [IterationSetup(Target = nameof(StartAndComplete))]
    public void PrepareStart() => this.Prepare(
        configure: work => work.DoNotStart(),
        afterQueue: this.Start).GetAwaiter().GetResult();

    [Benchmark(OperationsPerInvoke = Workers)]
    public Task StartAndComplete() => this.Run(afterQueue: this.Start);

    private async Task Start(IWorkerHandle handle, CancellationToken token)
    {
        var id = handle.WorkerId ?? throw new InvalidOperationException("Expected an accepted worker.");
        var worker = await this.fixture.WaitForWorker(id, cancellationToken: token);
        if (worker.State != WorkerState.Queued || this.attempts.ContainsKey(id)
            || !(await this.requester.Workers.Execute(worker.Version, WorkAction.Start, token)).IsAccepted)
        {
            throw new InvalidOperationException("Expected to start an unexecuted queued worker.");
        }
    }

    [IterationSetup(Target = nameof(SaveCheckpoints))]
    public void PrepareCheckpoints() => this.Prepare(
        configure: work => work.EnableCheckpoints(),
        execute: async (context, token) =>
        {
            for (var progress = 1; progress <= Writes; progress++)
            {
                await context.Checkpoints.Save(progress, token);
            }

            if (await context.Checkpoints.Load<int>(token) != Writes)
            {
                throw new InvalidOperationException("Expected the latest saved progress.");
            }

            // Verify the SQL side effect on the untimed warm-up worker while it still holds its lease.
            if (this.attempts.Count == 1)
            {
                await using var connection = new SqlConnection(this.fixture.ConnectionString);
                await connection.OpenAsync(token);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT Generation FROM [workable_perf].[WorkRecovery]
                    WHERE WorkerId = @id AND TRY_CONVERT(int, JSON_VALUE(RecoveryJson, '$.checkpoint')) = @progress;
                    """;
                command.Parameters.AddWithValue("@id", context.WorkerId.Value);
                command.Parameters.AddWithValue("@progress", Writes);
                if (await command.ExecuteScalarAsync(token) is not long generation || generation < Writes)
                {
                    throw new InvalidOperationException("Expected checkpoint replacements in SQL.");
                }
            }
        }).GetAwaiter().GetResult();

    [Benchmark(OperationsPerInvoke = Workers)]
    public Task SaveCheckpoints() => this.Run();

    [IterationSetup(Target = nameof(ApproveAndReadHistory))]
    public void PrepareApproval() => this.Prepare(
        configure: work => work.RequireApproval(),
        afterQueue: this.Approve).GetAwaiter().GetResult();

    [Benchmark(OperationsPerInvoke = Workers)]
    public Task ApproveAndReadHistory() => this.Run(afterQueue: this.Approve);

    private async Task Approve(IWorkerHandle handle, CancellationToken token)
    {
        var pending = await handle.WaitForCompletion(token);
        if (pending.Status != WorkCompletionStatus.Suspended || pending.Worker?.Suspension is not { IsApproval: true } request
            || this.attempts.ContainsKey(pending.Worker.Id))
        {
            throw new InvalidOperationException("Expected a pending approval before execution.");
        }

        var outcome = await this.reviewer.Workers.Execute(
            pending.Worker.Version, new WorkerActionRequest(WorkAction.Approve, "Verified"), token);
        if (!outcome.IsAccepted
            || await this.reviewer.Workers.ApprovalHistory(pending.Worker.Id, token) is not
                [{ Decision: "Approve", Reviewer.Id: "reviewer", Requester.Id: "requester" } record]
            || record.Request.Id != request.Id)
        {
            throw new InvalidOperationException("Expected one matching approval.");
        }
    }

    private async Task Prepare(
        Action<IWorkConfigurationBuilder>? configure = null,
        bool retry = false,
        Func<IWorkExecutionContext, CancellationToken, Task>? execute = null,
        Func<IWorkerHandle, CancellationToken, Task>? afterQueue = null)
    {
        this.attempts.Clear();
        this.fixture = await DurableWorkBenchmarkSystem.Create(
            configureFastWork: configure,
            executor: async (context, _, token) =>
            {
                var attempt = this.attempts.AddOrUpdate(context.WorkerId, 1, static (_, count) => count + 1);
                if (retry && attempt == 1)
                {
                    context.Fail("retry", "Synthetic transient failure", transient: true);
                }
                else if (execute is not null)
                {
                    await execute(context, token);
                }

                return WorkExecutionResult.Success();
            });
        this.requester = await this.fixture.System.CreateSession(WorkRequestContext.Create(
            WorkInvocationChannel.InProcess, new WorkActor("requester"), description: "Process batch", isAuthenticated: true));
        this.reviewer = await this.fixture.System.CreateSession(WorkRequestContext.Create(
            WorkInvocationChannel.InProcess, new WorkActor("reviewer"), isAuthenticated: true));
        await this.Run(retry ? 2 : 1, afterQueue, workers: 1);
    }

    private async Task Run(
        int expectedAttempts = 1,
        Func<IWorkerHandle, CancellationToken, Task>? afterQueue = null,
        int workers = Workers)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        for (var index = 0; index < workers; index++)
        {
            var handle = await this.requester.Queue.Enqueue(
                this.fixture.DurableFastWorkName, WorkableBenchmarkSystem.CreateInput(index), cancellationToken: timeout.Token);
            if (afterQueue is not null)
            {
                await afterQueue(handle, timeout.Token);
            }

            var result = await handle.WaitForCompletion(timeout.Token);
            if (!result.IsCompletedSuccessfully || handle.WorkerId is not { } id || result.Worker?.Id != id
                || !this.attempts.TryGetValue(id, out var attempts) || attempts != expectedAttempts)
            {
                throw new InvalidOperationException($"Expected completion after {expectedAttempts} attempts, got {result.Status}.");
            }
        }
    }

    [IterationCleanup]
    public void Cleanup() => this.fixture.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
