using System.Xml.Linq;
using Microsoft.Data.SqlClient;

internal static partial class ScenarioBenchmarkSuite
{
    private static async Task<ScenarioMetrics> RunCompilationDiagnostics(
        string scenario, HarnessOptions options, CancellationToken token)
    {
        var (connectionString, _) = await ResolveDurability(options);
        var application = $"WorkablePerf_{Guid.NewGuid():N}";
        var tagged = new SqlConnectionStringBuilder(connectionString) { ApplicationName = application };
        var workload = options with { DurabilityConnectionString = tagged.ConnectionString };
        if (scenario == "durable-sql-steady")
        {
            // Each workload starts its own trace after warming its pool and plans.
            return await RunSqlSteady(scenario, workload, token);
        }

        return await MeasureCompilations(tagged.ConnectionString, "sql", () =>
            RunScenario(scenario, workload with { SqlDiagnostics = "off" }, token), token);
    }

    private static async Task<ScenarioMetrics> MeasureCompilations(
        string connectionString, string prefix, Func<Task<ScenarioMetrics>> run, CancellationToken token)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        var application = builder.ApplicationName.Replace("'", "''", StringComparison.Ordinal);
        builder.ApplicationName = "WorkablePerfMonitor";
        builder.InitialCatalog = "master";
        await using var monitor = new SqlConnection(builder.ConnectionString);
        await monitor.OpenAsync(token);
        await using var command = monitor.CreateCommand();
        var session = $"WorkablePerf_{Guid.NewGuid():N}";
        // Keep aggregates only. No SQL text, parameter values or event files.
        var filter = $"WHERE sqlserver.client_app_name = N'{application}'";
        command.CommandText = $"""
            CREATE EVENT SESSION [{session}] ON SERVER
            ADD EVENT sqlserver.sql_statement_recompile({filter}),
            ADD EVENT sqlserver.rpc_completed(SET collect_statement=(0) {filter}),
            ADD EVENT sqlserver.sql_batch_completed(SET collect_batch_text=(0) {filter})
            ADD TARGET package0.event_counter,
            ADD TARGET package0.histogram(SET filtering_event_name=N'sqlserver.sql_statement_recompile',
                source=N'recompile_cause', source_type=(0), slots=(4096))
            WITH (MAX_DISPATCH_LATENCY=1 SECONDS, STARTUP_STATE=OFF);
            ALTER EVENT SESSION [{session}] ON SERVER STATE=START;
            """;
        try
        {
            await command.ExecuteNonQueryAsync(token);
            var metrics = await run();
            command.Parameters.AddWithValue("@session", session);
            command.CommandText = """
                SELECT CAST(s.dropped_event_count AS bigint), CAST(s.dropped_buffer_count AS bigint), t.target_data
                FROM sys.dm_xe_sessions s JOIN sys.dm_xe_session_targets t ON t.event_session_address = s.address
                WHERE s.name = @session;
                """;
            // Reading the targets requests a flush. Read the resulting snapshot after dispatch.
            await command.ExecuteNonQueryAsync(token);
            await using var reader = await command.ExecuteReaderAsync(token);
            var totals = new Dictionary<string, long>();
            var causes = new Dictionary<int, long>();
            var targets = 0;
            while (await reader.ReadAsync(token))
            {
                var target = XElement.Parse(reader.GetString(2));
                if (reader.GetInt64(0) != 0 || reader.GetInt64(1) != 0 || (int?)target.Attribute("truncated") != 0)
                {
                    throw new InvalidOperationException("Incomplete SQL compilation trace (events lost or target truncated).");
                }

                targets++;
                foreach (var item in target.Descendants("Event"))
                {
                    totals.Add((string)item.Attribute("name")!, (long)item.Attribute("count")!);
                }

                foreach (var slot in target.Elements("Slot"))
                {
                    causes.Add((int)slot.Element("value")!, (long)slot.Attribute("count")!);
                }
            }

            var rpc = totals.GetValueOrDefault("rpc_completed");
            var batches = totals.GetValueOrDefault("sql_batch_completed");
            var total = totals.GetValueOrDefault("sql_statement_recompile");
            if (targets != 2 || rpc + batches == 0 || total != causes.Values.Sum())
            {
                throw new InvalidOperationException("Missing SQL activity or inconsistent compilation counters.");
            }

            metrics.Add($"{prefix}_rpc", rpc, "calls");
            metrics.Add($"{prefix}_batches", batches, "batches");
            metrics.Add($"{prefix}_recompiles", total, "events");
            // SQL Server statement_recompile_cause map keys.
            metrics.Add($"{prefix}_recompile_schema", causes.GetValueOrDefault(1), "events");
            metrics.Add($"{prefix}_recompile_statistics", causes.GetValueOrDefault(2), "events");
            metrics.Add($"{prefix}_recompile_deferred", causes.GetValueOrDefault(3), "events");
            metrics.Add($"{prefix}_recompile_set", causes.GetValueOrDefault(4), "events");
            metrics.Add($"{prefix}_recompile_other", causes.Where(pair => pair.Key is < 1 or > 4).Sum(pair => pair.Value), "events");
            return metrics;
        }
        finally
        {
            command.Parameters.Clear();
            command.CommandText = $"""
                IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'{session}')
                    DROP EVENT SESSION [{session}] ON SERVER;
                """;
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
