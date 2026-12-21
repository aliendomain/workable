using System.Collections.Concurrent;
using System.Diagnostics;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Diagnostics;

internal static partial class ScenarioBenchmarkSuite
{
    // Observe client execution through command completion (reader return for queries).
    // Never retain command text, inputs, connection strings or request payloads in samples.
    private sealed class SqlOverlapTrace : IObserver<DiagnosticListener>,
        IObserver<KeyValuePair<string, object?>>, IAsyncDisposable
    {
        private const int Limit = 100_000;
        private readonly ConcurrentDictionary<Guid, Sample> pending = new();
        private readonly ConcurrentQueue<Sample> completed = new();
        private readonly ConcurrentBag<IDisposable> subscriptions = [];
        private readonly string session = $"WorkablePerf_{Guid.NewGuid():N}";
        private SqlConnection? monitor;
        private int started;
        private int errors;

        private readonly record struct Sample(string Kind, int Session, long Start, long End = 0);

        public static async Task<SqlOverlapTrace?> Start(string mode, string connectionString, CancellationToken token)
        {
            if (mode == "off")
            {
                return null;
            }

            var trace = new SqlOverlapTrace();
            try
            {
                if (mode == "scheduler")
                {
                    trace.monitor = new SqlConnection(connectionString);
                    await trace.monitor.OpenAsync(token);
                    await using var command = trace.monitor.CreateCommand();
                    command.CommandText = "SELECT CONVERT(int, DB_ID())";
                    var databaseId = (int)(await command.ExecuteScalarAsync(token))!;
                    command.CommandText = $"""
                        CREATE EVENT SESSION [{trace.session}] ON SERVER
                        ADD EVENT sqlserver.rpc_completed(SET collect_statement = (0)
                            ACTION(sqlserver.session_id, sqlos.scheduler_id)
                            WHERE (sqlserver.database_id = {databaseId} AND sqlserver.client_pid = {Environment.ProcessId}
                                   AND duration >= 2000))
                        ADD TARGET package0.ring_buffer(SET max_memory = 3072, max_events_limit = 5000)
                        WITH (MAX_DISPATCH_LATENCY = 1 SECONDS, STARTUP_STATE = OFF);
                        ALTER EVENT SESSION [{trace.session}] ON SERVER STATE = START;
                        """;
                    await command.ExecuteNonQueryAsync(token);
                }

                trace.subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(trace));
                return trace;
            }
            catch
            {
                await trace.DisposeAsync();
                throw;
            }
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name.Contains("SqlClient", StringComparison.OrdinalIgnoreCase))
            {
                this.subscriptions.Add(listener.Subscribe(this, name =>
                    name == SqlClientCommandBefore.Name || name == SqlClientCommandAfter.Name || name == SqlClientCommandError.Name));
            }
        }

        public void OnNext(KeyValuePair<string, object?> item)
        {
            switch (item.Value)
            {
                case SqlClientCommandBefore before when before.Command.Connection is { } connection:
                    var args = before.Command.Parameters;
                    var kind = args.Contains("@EntriesJson") ? "insert"
                        : args.Contains("@ClaimLockResource") ? "claim"
                        : args.Contains("@WorkersJson") ? "cleanup" : null;
                    if (kind is not null && Interlocked.Increment(ref this.started) <= Limit)
                    {
                        this.pending[before.OperationId] = new Sample(kind, connection.ServerProcessId, Stopwatch.GetTimestamp());
                    }

                    break;
                case SqlClientCommandAfter after when this.pending.TryRemove(after.OperationId, out var sample):
                    this.completed.Enqueue(sample with { End = Stopwatch.GetTimestamp() });
                    break;
                case SqlClientCommandError error when this.pending.TryRemove(error.OperationId, out _):
                    Interlocked.Increment(ref this.errors);
                    break;
            }
        }

        public void OnCompleted() { }

        public void OnError(Exception error) => Interlocked.Increment(ref this.errors);

        public async Task Report(ScenarioMetrics metrics, CancellationToken token)
        {
            var samples = this.completed.OrderBy(sample => sample.Start).ToArray();
            var schedulers = await this.ReadSchedulers(metrics, token);
            var active = new List<Sample>();
            var margin = Stopwatch.Frequency / 500;
            var durations = new Dictionary<string, DurationRecorder>();
            foreach (var sample in samples)
            {
                Record(sample.Kind, sample);
                active.RemoveAll(other => other.End <= sample.Start + margin);
                if (sample.Kind != "insert")
                {
                    active.Add(sample);
                    continue;
                }

                var overlapping = active.Where(other => other.Start + margin <= sample.Start && other.Session != sample.Session).ToArray();
                var group = overlapping.Length == 0 ? "idle"
                    : !schedulers.TryGetValue(sample.Session, out var scheduler) || overlapping.Any(other => !schedulers.ContainsKey(other.Session))
                        ? "unknown"
                        : overlapping.Any(other => schedulers[other.Session] == scheduler) ? "same" : "different";
                Record($"insert_{group}", sample);
            }

            foreach (var name in new[] { "insert", "claim", "cleanup", "insert_idle", "insert_unknown", "insert_same", "insert_different" })
            {
                AddDurationMetrics(metrics, $"sql_{name}", durations.GetValueOrDefault(name, new DurationRecorder()).Snapshot());
            }

            metrics.Add("sql_samples_omitted", this.started - samples.Length, "commands");
            metrics.Add("sql_command_errors", this.errors, "errors");

            void Record(string name, Sample sample)
            {
                if (!durations.TryGetValue(name, out var recorder))
                {
                    recorder = new DurationRecorder();
                    durations.Add(name, recorder);
                }

                recorder.Record(Stopwatch.GetElapsedTime(sample.Start, sample.End));
            }
        }

        private async Task<Dictionary<int, int>> ReadSchedulers(ScenarioMetrics metrics, CancellationToken token)
        {
            if (this.monitor is null)
            {
                return [];
            }

            // Allow one asynchronous dispatch interval outside the measured workload.
            await Task.Delay(TimeSpan.FromMilliseconds(1100), token);
            await using var command = this.monitor.CreateCommand();
            command.CommandText = """
                SELECT CONVERT(bigint, s.dropped_event_count), t.target_data
                FROM sys.dm_xe_sessions s
                JOIN sys.dm_xe_session_targets t ON s.address = t.event_session_address
                WHERE s.name = @session AND t.target_name = 'ring_buffer'
                """;
            command.Parameters.AddWithValue("@session", this.session);
            await using var reader = await command.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            var target = XElement.Parse(reader.GetString(1));
            var events = target.Elements("event").ToList();
            var incomplete = reader.GetInt64(0) != 0 || (int?)target.Attribute("truncated") == 1 ||
                (long?)target.Attribute("totalEventsProcessed") != events.Count;
            metrics.Add("sql_scheduler_events", events.Count, "events");
            metrics.Add("sql_scheduler_incomplete", incomplete ? 1 : 0, "flag");
            if (incomplete)
            {
                return [];
            }

            // Do not guess when a connection changed schedulers during the run.
            return events.GroupBy(item => ActionValue(item, "session_id"))
                .Where(group => group.Select(item => ActionValue(item, "scheduler_id")).Distinct().Count() == 1)
                .ToDictionary(group => group.Key, group => ActionValue(group.First(), "scheduler_id"));

            static int ActionValue(XElement element, string name)
                => (int)element.Elements("action").Single(a => (string?)a.Attribute("name") == name).Element("value")!;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var subscription in this.subscriptions)
            {
                subscription.Dispose();
            }

            if (this.monitor is not null)
            {
                await using var connection = this.monitor;
                if (connection.State == System.Data.ConnectionState.Open)
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = $"""
                        IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = @session)
                            DROP EVENT SESSION [{this.session}] ON SERVER;
                        """;
                    command.Parameters.AddWithValue("@session", this.session);
                    await command.ExecuteNonQueryAsync(CancellationToken.None);
                }
            }
        }
    }
}
