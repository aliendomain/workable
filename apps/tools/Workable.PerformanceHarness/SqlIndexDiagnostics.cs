using Microsoft.Data.SqlClient;
using Workable;
using Workable.PerformanceHarness;
using Workable.SqlServer;

internal static partial class ScenarioBenchmarkSuite
{
    private static async Task PrepareQueueFixture(
        HarnessOptions options, string connectionString, WorkableSqlServerQueueDurabilityStore store,
        ScenarioMetrics metrics, CancellationToken token)
    {
        metrics.Add("sql_fixture", options.SqlFixture, "mode");
        if (options.SqlFixture == "clean")
        {
            await CaptureIndexes(options, connectionString, metrics, "queue", "initial", token);
            var initial = await ReadDurableStateCounts(connectionString, options.DurabilitySchemaName, token);
            if (initial.WorkEntries != 0 || initial.WorkflowRuns != 0)
            {
                throw new InvalidOperationException("Clean fixture requires an empty benchmark database.");
            }
        }

        if (options.SqlFixture != "churn")
        {
            return;
        }

        const int rows = 6400;
        const int batch = 80;
        await PrefillDurableWorkEntries(connectionString, options.DurabilitySchemaName, options.Scenario, rows, token);
        var request = new WorkQueueDurabilityClaimRequest(DurableBenchmarkSystemName, "churn", batch, TimeSpan.FromMinutes(1));
        for (var remaining = rows; remaining > 0; remaining -= batch)
        {
            var cleanup = new List<WorkQueueDurabilityCleanupRequest>(batch);
            await foreach (var entry in store.ClaimReady(request, token))
            {
                cleanup.Add(new(entry.Lease.WorkerId, entry.Lease));
            }

            if (cleanup.Count != batch)
            {
                throw new InvalidOperationException("Unexpected queue churn claim count.");
            }

            await store.DeleteFinal(cleanup, token);
        }

        var state = await ReadDurableStateCounts(connectionString, options.DurabilitySchemaName, token);
        if (state.WorkEntries != 0)
        {
            throw new InvalidOperationException("Queue churn left durable workers behind.");
        }

        metrics.Add("queue_churn_rows", rows, "workers");
    }

    private static async Task PrepareScheduleFixture(
        HarnessOptions options, string connectionString, ScenarioMetrics metrics, CancellationToken token)
    {
        if (options.SqlFixture == "clean")
        {
            await CaptureIndexes(options, connectionString, metrics, "schedule", "initial", token);
        }

        if (options.SqlFixture != "churn")
        {
            return;
        }

        // Normal inserts and bulk seeding produce different page layouts. Use the provider.
        const int scopes = 2;
        const int perScope = 260;
        for (var scope = 0; scope < scopes; scope++)
        {
            var fixture = await SqlScheduleBenchmarkStore.Create($"churn-{Guid.NewGuid():N}", connectionString);
            try
            {
                for (var i = 0; i < perScope; i++)
                {
                    var record = fixture.CreateRecord(WorkScheduleId.New(), DateTimeOffset.UtcNow.AddDays(1));
                    var request = SqlScheduleBenchmarkStore.CreateStoreRequest(record);
                    if (await fixture.Store.Create(request, token) != WorkScheduleStoreCreationStatus.Accepted)
                    {
                        throw new InvalidOperationException("Schedule churn admission failed.");
                    }
                }
            }
            finally
            {
                await fixture.Reset();
            }
        }

        metrics.Add("schedule_churn_rows", scopes * perScope, "schedules");
    }

    private static async Task CaptureIndexes(
        HarnessOptions options, string connectionString, ScenarioMetrics metrics,
        string workload, string phase, CancellationToken token)
    {
        var verifyClean = phase == "initial";
        if (workload == "workflow" || (!verifyClean && options.SqlDiagnostics != "indexes"))
        {
            return;
        }

        var table = workload == "schedule"
            ? $"{QuoteIdentifier(SqlScheduleBenchmarkStore.SchemaName)}.[WorkSchedules]"
            : $"{QuoteIdentifier(options.DurabilitySchemaName)}.[WorkQueueEntries]";
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        // NULL object IDs would expand the DMV scan to the entire database.
        command.CommandText = """
            DECLARE @id int = OBJECT_ID(@table, N'U');
            IF @id IS NULL THROW 50000, 'Benchmark table unavailable for index diagnostics.', 1;
            SELECT i.name, SUM(p.record_count), SUM(p.ghost_record_count),
                   SUM(p.version_ghost_record_count), SUM(p.page_count), CONVERT(int, MAX(p.index_depth))
            FROM sys.dm_db_index_physical_stats(DB_ID(), @id, NULL, NULL, 'DETAILED') p
            JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
            WHERE p.index_level = 0 AND p.alloc_unit_type_desc = 'IN_ROW_DATA'
            GROUP BY i.name;
            """;
        command.Parameters.AddWithValue("@table", table);
        await using var reader = await command.ExecuteReaderAsync(token);
        var found = false;
        while (await reader.ReadAsync(token))
        {
            found = true;
            var name = reader.GetString(0);
            var records = reader.GetInt64(1);
            var ghosts = reader.GetInt64(2);
            var versionGhosts = reader.GetInt64(3);
            if (verifyClean && (records != 0 || ghosts != 0 || versionGhosts != 0))
            {
                throw new InvalidOperationException($"Index {name} contains live or deleted entries. Use a fresh disposable database.");
            }

            var prefix = $"{workload}_{phase}_{name}";
            metrics.Add($"{prefix}_records", records, "records");
            metrics.Add($"{prefix}_ghosts", ghosts, "records");
            metrics.Add($"{prefix}_version_ghosts", versionGhosts, "records");
            metrics.Add($"{prefix}_pages", reader.GetInt64(4), "pages");
            metrics.Add($"{prefix}_depth", reader.GetInt32(5), "levels");
        }

        if (!found)
        {
            throw new InvalidOperationException($"No index statistics returned for {table}.");
        }
    }
}
