using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Workable;
using Workable.PerformanceHarness;
using Workable.SqlServer;

internal static partial class ScenarioBenchmarkSuite
{
    private static async Task<ScenarioMetrics> RunSqlBatches(
        string scenario,
        HarnessOptions options,
        CancellationToken cancellationToken)
    {
        const int waveSize = 80;
        if (options.Workers % waveSize != 0)
        {
            throw new ArgumentException("Use a multiple of 80 workers for durable-sql-batches.");
        }

        var (connectionString, _) = await ResolveDurability(options);
        var schema = options.DurabilitySchemaName;
        await BenchmarkSqlServerEnvironment.PrepareSchema(connectionString, schema, options.SqlFixture != "clean", cancellationToken);
        var store = new WorkableSqlServerQueueDurabilityStore(new()
        {
            ConnectionString = connectionString,
            SchemaName = schema,
        });
        var metrics = new ScenarioMetrics(scenario);
        await PrepareQueueFixture(options, connectionString, store, metrics, cancellationToken);
        await CaptureIndexes(options, connectionString, metrics, "queue", "before", cancellationToken);
        var waves = options.Workers / waveSize;
        var durations = new Dictionary<string, DurationRecorder>();
        var recovery = new WorkRecovery(Generation: 1, State: WorkerState.Running, Checkpoint: "synthetic");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        for (var wave = 0; wave < waves; wave++)
        {
            foreach (var saved in new[] { wave % 2 == 1, wave % 2 == 0 })
            {
                var prefix = saved ? "saved" : "ordinary";
                await PrefillDurableWorkEntries(connectionString, schema, scenario, waveSize, cancellationToken);
                if (saved)
                {
                    await using var seed = connection.CreateCommand();
                    seed.CommandText = $"""
                        INSERT INTO {QuoteIdentifier(schema)}.WorkRecovery (WorkerId, Generation, RecoveryJson)
                        SELECT WorkerId, 1, @snapshot FROM {QuoteIdentifier(schema)}.WorkQueueEntries
                        WHERE WorkSystemName = @system
                        """;
                    seed.Parameters.AddWithValue("@snapshot", JsonSerializer.Serialize(recovery, HarnessJson.Options));
                    seed.Parameters.AddWithValue("@system", DurableBenchmarkSystemName);
                    if (await seed.ExecuteNonQueryAsync(cancellationToken) != waveSize)
                    {
                        throw new InvalidOperationException("Unexpected recovery fixture size.");
                    }
                }

                var claimed = new List<WorkQueueDurabilityEntry>(waveSize);
                var first = wave % 2 == 0 ? 32 : 48;
                foreach (var size in new[] { first, waveSize - first })
                {
                    var request = new WorkQueueDurabilityClaimRequest(
                        DurableBenchmarkSystemName, "batch-benchmark", size, TimeSpan.FromMinutes(1));
                    var before = claimed.Count;
                    var start = Stopwatch.GetTimestamp();
                    await foreach (var entry in store.ClaimReady(request, cancellationToken))
                    {
                        claimed.Add(entry);
                    }

                    var elapsed = Stopwatch.GetElapsedTime(start);
                    var position = before == 0 ? "first" : "last";
                    Record($"{prefix}_claim_{size}", elapsed);
                    Record($"{prefix}_claim_{size}_{position}", elapsed);
                    if (claimed.Count != before + size || claimed[^1].ReadyQueueDrained != (claimed.Count == waveSize))
                    {
                        throw new InvalidOperationException("Unexpected claim size or exhaustion signal.");
                    }
                }

                var expected = saved ? recovery : new WorkRecovery();
                if (claimed.Select(entry => entry.Lease.WorkerId).Distinct().Count() != waveSize ||
                    claimed.Any(entry => entry.Recovery != expected) ||
                    !claimed.Select(entry => ParseInstrumentedWorkerIndex(entry.Input)).Order().SequenceEqual(Enumerable.Range(0, waveSize)))
                {
                    throw new InvalidOperationException("Duplicate claims or incorrect payload or recovery state.");
                }

                var cleanup = claimed.Select(entry => new WorkQueueDurabilityCleanupRequest(
                    entry.Lease.WorkerId, entry.Lease)).ToArray();
                var cleanupStart = Stopwatch.GetTimestamp();
                await store.DeleteFinal(cleanup, cancellationToken);
                Record($"{prefix}_cleanup_80", Stopwatch.GetElapsedTime(cleanupStart));

                await using var verify = connection.CreateCommand();
                verify.CommandText = $"""
                    SELECT (SELECT COUNT_BIG(*) FROM {QuoteIdentifier(schema)}.WorkEntries)
                         + (SELECT COUNT_BIG(*) FROM {QuoteIdentifier(schema)}.WorkQueueEntries)
                         + (SELECT COUNT_BIG(*) FROM {QuoteIdentifier(schema)}.WorkRecovery)
                    """;
                if ((long)(await verify.ExecuteScalarAsync(cancellationToken))! != 0)
                {
                    throw new InvalidOperationException("Durable rows remained after cleanup.");
                }
            }
        }

        await CaptureIndexes(options, connectionString, metrics, "queue", "after", cancellationToken);
        metrics.Add("verified_workers_per_condition", options.Workers, "workers");
        foreach (var (name, recorder) in durations)
        {
            AddDurationMetrics(metrics, name, recorder.Snapshot());
        }

        return metrics;

        void Record(string name, TimeSpan elapsed)
        {
            if (!durations.TryGetValue(name, out var recorder))
            {
                recorder = new DurationRecorder();
                durations.Add(name, recorder);
            }

            recorder.Record(elapsed);
        }
    }
}
