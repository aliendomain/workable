using System.Diagnostics;
using Workable;
using Workable.PerformanceHarness;
using Workable.SqlServer;

internal static partial class ScenarioBenchmarkSuite
{
    private static async Task<ScenarioMetrics> RunSqlSteady(
        string scenario, HarnessOptions options, CancellationToken token)
    {
        if ((long)options.Workers + options.WarmupWorkers > 20_000)
        {
            throw new ArgumentException("Schedule fixture supports at most 20,000 warmup and measured iterations combined.");
        }

        var (connectionString, _) = await ResolveDurability(options);
        var schema = options.DurabilitySchemaName;
        await BenchmarkSqlServerEnvironment.PrepareSchema(connectionString, schema, options.SqlFixture != "clean", token);
        var store = new WorkableSqlServerQueueDurabilityStore(new()
        {
            ConnectionString = connectionString,
            SchemaName = schema,
            EnqueueBatchSize = 1,
        });
        var metrics = new ScenarioMetrics(scenario);
        await PrepareQueueFixture(options, connectionString, store, metrics, token);
        var context = BenchmarkRequestContexts.CreateAnonymous("SQL steady-state benchmark.");
        var system = WorkSystemId.New();
        var definition = WorkDefinition.Create(DurableFastWorkName);
        var configuration = CreateDurablePrefillConfiguration();
        var claim = new WorkQueueDurabilityClaimRequest(DurableBenchmarkSystemName, "steady", 1, TimeSpan.FromMinutes(1));
        await Measure("worker", async () =>
        {
            var id = WorkerId.New();
            var subject = new WorkSubjectId("benchmark", Guid.NewGuid().ToString("N"));
            await store.Enqueue(new(system, DurableBenchmarkSystemName, id, definition,
                WorkInput.Empty.WithSubject(subject), WorkerOptions.Default, configuration, context,
                DateTimeOffset.UtcNow, options.QueueMode == HarnessQueueMode.DurableIdempotent
                    ? new WorkQueueDurabilityIdempotency(subject) : null, null), token);
            var rows = new List<WorkQueueDurabilityEntry>();
            await foreach (var row in store.ClaimReady(claim, token))
            {
                rows.Add(row);
            }

            if (rows.Count != 1 || rows[0].Lease.WorkerId != id)
            {
                throw new InvalidOperationException("Unexpected worker claim.");
            }

            await store.DeleteFinal([new(id, rows[0].Lease)], token);
        });

        const string workflow = "perf.workflow.steady";
        var version = WorkflowDefinition.Create(workflow).Version;
        await Measure("workflow", async () =>
        {
            var id = WorkflowRunId.New();
            var now = DateTimeOffset.UtcNow;
            await store.UpsertWorkflowRun(new(DurableBenchmarkSystemName, id, version, workflow,
                WorkInput.Empty, context, WorkflowRunStatus.Running, [], now, now, null, [], []), token);
            var count = 0;
            await foreach (var row in store.ListWorkflowRuns(new(DurableBenchmarkSystemName), token))
            {
                if (row.RunId != id || row.Status != WorkflowRunStatus.Running)
                {
                    throw new InvalidOperationException("Unexpected workflow snapshot.");
                }

                count++;
            }

            if (count != 1)
            {
                throw new InvalidOperationException("Expected one workflow snapshot.");
            }

            await store.DeleteWorkflowRun(new(id), token);
        });

        var remaining = await ReadDurableStateCounts(connectionString, schema, token);
        if (remaining.WorkEntries != 0 || remaining.WorkflowRuns != 0)
        {
            throw new InvalidOperationException("Worker or workflow rows remained after cleanup.");
        }

        var schedules = await SqlScheduleBenchmarkStore.Create($"steady-{Guid.NewGuid():N}", connectionString);
        try
        {
            await PrepareScheduleFixture(options, connectionString, metrics, token);
            await Measure("schedule", async () =>
            {
                var id = WorkScheduleId.New();
                var record = schedules.CreateRecord(id, DateTimeOffset.UtcNow.AddDays(1));
                var request = SqlScheduleBenchmarkStore.CreateStoreRequest(record, 20_000, 20_000);
                if (await schedules.Store.Create(request, token) != WorkScheduleStoreCreationStatus.Accepted ||
                    (await schedules.Store.Get(new(SqlScheduleBenchmarkStore.SystemName, id), token))?.Schedule.Id != id)
                {
                    throw new InvalidOperationException("Schedule creation or read-back failed.");
                }
            });
        }
        finally
        {
            await schedules.Reset();
        }

        return metrics;

        async Task Measure(string name, Func<Task> operation)
        {
            for (var i = 0; i < options.WarmupWorkers; i++)
            {
                await operation();
            }

            async Task<ScenarioMetrics> Run()
            {
                var recorder = new DurationRecorder();
                for (var i = 0; i < options.Workers; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    await operation();
                    recorder.Record(Stopwatch.GetElapsedTime(start));
                }

                AddDurationMetrics(metrics, name, recorder.Snapshot());
                return metrics;
            }

            var table = name == "worker" ? "queue" : name;
            await CaptureIndexes(options, connectionString, metrics, table, "before", token);
            if (options.SqlDiagnostics == "compilation")
            {
                await MeasureCompilations(connectionString, name, Run, token);
            }
            else
            {
                await Run();
            }

            await CaptureIndexes(options, connectionString, metrics, table, "after", token);
        }
    }
}
