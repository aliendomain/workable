using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Workable;
using Workable.SqlServer;
using Xunit.Abstractions;

namespace Workable.Tests;

[Collection(nameof(SqlServerTestHostCollection))]
[Trait("Category", "SqlServerIntegration")]
[Trait("Category", "PersistenceIntegration")]
public sealed partial class WorkableSqlServerPersistenceTests : IAsyncLifetime
{
    private const int DatabaseCreationAttempts = 3;
    private const int TransientFileInitializationErrorNumber = 17053;
    private const string SchemaName = "workable";
    private static readonly JsonSerializerOptions DurableJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ITestOutputHelper output;
    private readonly SqlServerTestHost sqlServer;
    private string databaseName = CreateDatabaseName();

    public WorkableSqlServerPersistenceTests(
        SqlServerTestHost sqlServer,
        ITestOutputHelper output)
    {
        this.sqlServer = sqlServer;
        this.output = output;
    }

    private string ConnectionString => this.sqlServer.BuildConnectionString(this.databaseName);

    public async Task InitializeAsync()
    {
        this.output.WriteLine($"SQL Server test host: {this.sqlServer.Description}");

        for (var attempt = 1; attempt <= DatabaseCreationAttempts; attempt++)
        {
            await using var connection = new SqlConnection(this.sqlServer.MasterConnectionString);
            await connection.OpenAsync();

            try
            {
                await Execute(connection, $"CREATE DATABASE {Quote(this.databaseName)};");
                return;
            }
            catch (SqlException exception) when (
                attempt < DatabaseCreationAttempts &&
                IsTransientFileInitializationFailure(exception))
            {
                this.output.WriteLine(
                    $"SQL Server transiently failed to initialize database files for '{this.databaseName}' " +
                    $"(attempt {attempt} of {DatabaseCreationAttempts}); retrying with a fresh database name.");
                await DropDatabaseIfExists(connection, this.databaseName);
                this.databaseName = CreateDatabaseName();
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt));
            }
        }

        throw new InvalidOperationException("SQL Server database creation retry loop completed unexpectedly.");
    }

    public async Task DisposeAsync()
    {
        // Release sessions for this database only. Other tests and connection
        // fault relays have separate connection strings and lifetimes.
        await using var database = new SqlConnection(this.ConnectionString);
        SqlConnection.ClearPool(database);
        await using var connection = new SqlConnection(this.sqlServer.MasterConnectionString);
        await connection.OpenAsync();
        await DropDatabaseIfExists(connection, this.databaseName);
    }

    [Fact]
    public async Task PersistClaimCompleteQueryAndCancelRuntimeSchedules()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var options = new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = "schedule-tests",
        };
        var store = new WorkableSqlServerScheduleStore(options);
        await store.Initialize(new WorkScheduleStoreInitializationContext("operations"));
        var now = DateTimeOffset.UtcNow;
        var actor = new WorkActor("sql-scheduler", "SQL Scheduler");
        var context = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            actor,
            "Persist this schedule",
            "https://workable.test/schedules",
            isAuthenticated: true);
        var recurringId = WorkScheduleId.New();
        var recurring = new WorkSchedulePersistenceRecord(
            new WorkScheduleSnapshot(
                recurringId,
                "operations",
                "sql.scheduled",
                new WorkScheduleTiming(now - TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)),
                WorkInput.FromValue(new { value = "alpha" }),
                new WorkerOptions(ProfilingEnabled: true),
                WorkScheduleStatus.Active,
                now - TimeSpan.FromMinutes(3),
                actor,
                now - TimeSpan.FromMinutes(2),
                null,
                null,
                null),
            context,
            WorkScheduleExecutionGrant.Unrestricted);
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(recurring)));

        var persisted = await store.Get(new("operations", recurringId));
        var listed = await store.List(new("operations", "sql.scheduled", WorkScheduleStatus.Active));
        var unfiltered = await store.List(new("operations"));
        var missing = await store.Get(new("operations", WorkScheduleId.New()));
        var claim = Assert.Single(await store.ClaimDue(new(
            "operations",
            now,
            TimeSpan.FromMinutes(1))));
        Assert.True(await store.BeginDispatch(new(
            "operations",
            recurringId,
            claim.LeaseId,
            now,
            now + TimeSpan.FromMinutes(5))));
        var workerId = WorkerId.New();
        var occurrence = new WorkScheduleOccurrence(
            Guid.NewGuid(),
            recurringId,
            claim.ScheduledAt,
            now,
            WorkScheduleOccurrenceStatus.Accepted,
            WorkQueueStatus.Accepted,
            workerId,
            [WorkMessage.Information("scheduled", "Accepted")],
            now + TimeSpan.FromDays(1));
        await store.CompleteClaim(new(
            "operations",
            recurringId,
            claim.LeaseId,
            occurrence,
            WorkScheduleStatus.Active,
            now + TimeSpan.FromMinutes(3),
            100_000,
            67_108_864));

        var completed = await store.Get(new("operations", recurringId));
        var occurrences = await store.ListOccurrences(new("operations", recurringId));
        var overview = await store.GetOverview(new(
            "operations",
            recurringId,
            RecentScheduleTake: 10,
            OccurrenceTake: 10));

        Assert.NotNull(persisted);
        Assert.Equal(context with { Authorization = null }, persisted.RequestContext);
        Assert.Equal(WorkScheduleExecutionGrant.Unrestricted, persisted.ExecutionGrant);
        Assert.Equal(100, persisted.SerializedPayloadBytes);
        Assert.True(persisted.Schedule.WorkerOptions!.HasExplicitProfilingEnabled);
        Assert.True(persisted.Schedule.WorkerOptions.ProfilingEnabled);
        Assert.Single(listed);
        Assert.Single(unfiltered);
        Assert.Null(missing);
        Assert.Equal(now + TimeSpan.FromMinutes(3), completed!.Schedule.NextRunAt);
        Assert.Equal(now, completed.Schedule.LastRunAt);
        var storedOccurrence = Assert.Single(occurrences);
        Assert.Equal(workerId, storedOccurrence.WorkerId);
        Assert.Equal("scheduled", Assert.Single(storedOccurrence.Messages).Code);
        Assert.Equal(recurringId, Assert.Single(overview.Recent.Schedules).Id);
        Assert.Equal(recurringId, Assert.Single(overview.Upcoming.Schedules).Id);
        Assert.Equal(recurringId, overview.SelectedSchedule!.Id);
        var overviewOccurrence = Assert.Single(overview.Occurrences);
        Assert.Equal(storedOccurrence.OccurrenceId, overviewOccurrence.OccurrenceId);
        Assert.Equal(storedOccurrence.Status, overviewOccurrence.Status);
        Assert.Equal("scheduled", Assert.Single(overviewOccurrence.Messages).Code);

        var canceler = new WorkActor("sql-canceler");
        var canceled = await store.Cancel(new(
            "operations",
            recurringId,
            now + TimeSpan.FromMinutes(1),
            canceler));
        var secondCancel = await store.Cancel(new(
            "operations",
            recurringId,
            now + TimeSpan.FromMinutes(2),
            canceler));
        Assert.Equal(WorkScheduleStatus.Canceled, canceled!.Schedule.Status);
        Assert.Equal(canceler, canceled.Schedule.CanceledBy);
        Assert.True(canceled.SerializedPayloadBytes > completed.SerializedPayloadBytes);
        Assert.Null(secondCancel);
        Assert.Equal(1, await store.DeleteExpiredSchedules(new("operations", now + TimeSpan.FromMinutes(2))));
        Assert.Null(await store.Get(new("operations", recurringId)));
        Assert.Empty(await store.ListOccurrences(new("operations", recurringId)));

        var expiredId = WorkScheduleId.New();
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(recurring with
        {
            Schedule = recurring.Schedule with
            {
                Id = expiredId,
                CreatedAt = now,
                NextRunAt = now,
            },
        })));
        var expiredClaim = Assert.Single(await store.ClaimDue(new(
            "operations",
            now,
            TimeSpan.FromMinutes(1))));
        Assert.True(await store.BeginDispatch(new(
            "operations",
            expiredId,
            expiredClaim.LeaseId,
            now,
            now + TimeSpan.FromMinutes(5))));
        await store.CompleteClaim(new(
            "operations",
            expiredId,
            expiredClaim.LeaseId,
            occurrence with
            {
                OccurrenceId = Guid.NewGuid(),
                ScheduleId = expiredId,
                Status = WorkScheduleOccurrenceStatus.Skipped,
                QueueStatus = null,
                WorkerId = null,
                ExpiresAt = now - TimeSpan.FromSeconds(1),
            },
            WorkScheduleStatus.Completed,
            null,
            100_000,
            67_108_864));
        Assert.Equal(1, await store.DeleteExpiredOccurrences(new("operations", now)));
        Assert.Empty(await store.ListOccurrences(new("operations", expiredId)));

        var releasedId = WorkScheduleId.New();
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(recurring with
        {
            Schedule = recurring.Schedule with
            {
                Id = releasedId,
                CreatedAt = now,
                NextRunAt = now,
                WorkerOptions = null,
            },
        })));
        var releasedClaim = Assert.Single(await store.ClaimDue(new(
            "operations",
            now,
            TimeSpan.FromMinutes(1))));
        await store.ReleaseClaim(new("operations", releasedId, releasedClaim.LeaseId));
        var reclaimed = Assert.Single(await store.ClaimDue(new(
            "operations",
            now,
            TimeSpan.FromMinutes(1))));
        Assert.Equal(releasedId, reclaimed.Record.Schedule.Id);
        Assert.Null((await store.Get(new("operations", releasedId)))!.Schedule.WorkerOptions);
        Assert.Equal(1, await store.DeleteExpiredSchedules(new("operations", now + TimeSpan.FromDays(1))));
        Assert.NotNull(await store.Get(new("operations", releasedId)));

        var unnamedId = WorkScheduleId.New();
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(recurring with
        {
            Schedule = recurring.Schedule with
            {
                Id = unnamedId,
                WorkSystemName = null,
                CreatedAt = now,
                NextRunAt = now + TimeSpan.FromDays(1),
                WorkerOptions = new WorkerOptions
                {
                    ProfilingCaptureMode = WorkProfileCaptureMode.Full,
                },
            },
        })));
        var unnamed = await store.Get(new(null, unnamedId));
        Assert.Null(unnamed!.Schedule.WorkSystemName);
        Assert.False(unnamed.Schedule.WorkerOptions!.HasExplicitProfilingEnabled);
        Assert.True(unnamed.Schedule.WorkerOptions.HasExplicitProfilingCaptureMode);
        Assert.Equal(WorkProfileCaptureMode.Full, unnamed.Schedule.WorkerOptions.ProfilingCaptureMode);
    }

    [Fact]
    public async Task ReadAFilteredScheduleOverviewWithActiveRecentAndExplicitlySelectedSchedules()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = "schedule-overview-tests",
        });
        await store.Initialize(new WorkScheduleStoreInitializationContext("operations"));
        var now = DateTimeOffset.UtcNow;
        const string visibleDefinition = "sql.schedule.overview.visible";
        var selected = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            visibleDefinition,
            WorkScheduleTiming.Once(now + TimeSpan.FromHours(1)),
            now - TimeSpan.FromMinutes(3));
        var active = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            visibleDefinition,
            WorkScheduleTiming.Once(now + TimeSpan.FromHours(2)),
            now - TimeSpan.FromMinutes(2));
        var recent = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            visibleDefinition,
            WorkScheduleTiming.Once(now + TimeSpan.FromHours(3)),
            now - TimeSpan.FromMinutes(1));
        var hidden = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.overview.hidden",
            WorkScheduleTiming.Once(now + TimeSpan.FromHours(4)),
            now);
        foreach (var record in new[] { selected, active, recent, hidden })
        {
            Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(record with
            {
                Schedule = record.Schedule with { WorkSystemName = "operations" },
            })));
        }

        Assert.NotNull(await store.Cancel(new("operations", selected.Schedule.Id, now, new WorkActor("canceler"))));
        Assert.NotNull(await store.Cancel(new("operations", recent.Schedule.Id, now, new WorkActor("canceler"))));
        var visibleDefinitions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { visibleDefinition };

        var overview = await store.GetOverview(new(
            "operations",
            selected.Schedule.Id,
            RecentScheduleTake: 1,
            OccurrenceTake: 10,
            DefinitionNames: visibleDefinitions));
        var defaultSelection = await store.GetOverview(new(
            "operations",
            RecentScheduleTake: 1,
            OccurrenceTake: 10,
            DefinitionNames: visibleDefinitions));
        var empty = await store.GetOverview(new(
            "operations",
            RecentScheduleTake: 1,
            OccurrenceTake: 10,
            DefinitionNames: new HashSet<string>()));

        Assert.Equal(recent.Schedule.Id, Assert.Single(overview.Recent.Schedules).Id);
        Assert.Equal(active.Schedule.Id, Assert.Single(overview.Upcoming.Schedules).Id);
        Assert.DoesNotContain(overview.Recent.Schedules, schedule => schedule.Id == hidden.Schedule.Id);
        Assert.DoesNotContain(overview.Upcoming.Schedules, schedule => schedule.Id == hidden.Schedule.Id);
        Assert.Equal(selected.Schedule.Id, overview.SelectedSchedule!.Id);
        Assert.Empty(overview.Occurrences);
        Assert.Equal(1, overview.Upcoming.ActiveScheduleCount);
        Assert.Equal(1, overview.Upcoming.UpcomingScheduleCount);
        Assert.Equal(0, overview.Upcoming.RecurringScheduleCount);
        Assert.Equal(recent.Schedule.Id, defaultSelection.SelectedSchedule!.Id);
        Assert.Empty(empty.Recent.Schedules);
        Assert.Empty(empty.Upcoming.Schedules);
        Assert.Null(empty.SelectedSchedule);
        Assert.Empty(empty.Occurrences);
    }

    [Fact]
    public async Task ReportACanceledSqlScheduleOverviewAsACanceledOperation()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string persistenceScope = "schedule-overview-cancellation-tests";
        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = persistenceScope,
        });
        await store.Initialize(new WorkScheduleStoreInitializationContext("operations"));
        var record = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.overview.cancel",
            WorkScheduleTiming.Once(DateTimeOffset.UtcNow + TimeSpan.FromHours(1)),
            DateTimeOffset.UtcNow);
        Assert.Equal(
            WorkScheduleStoreCreationStatus.Accepted,
            await store.Create(CreateStoreRequest(record with
            {
                Schedule = record.Schedule with { WorkSystemName = "operations" },
            })));

        await using var blocker = new SqlConnection(this.ConnectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var command = blocker.CreateCommand())
        {
            command.Transaction = (SqlTransaction)transaction;
            command.CommandText = """
UPDATE workable.WorkSchedules
SET LastRunAt = LastRunAt
WHERE PersistenceScope = @PersistenceScope
  AND WorkSystemName = N'operations'
  AND ScheduleId = @ScheduleId;
""";
            command.Parameters.AddWithValue("@PersistenceScope", persistenceScope);
            command.Parameters.AddWithValue("@ScheduleId", record.Schedule.Id.Value);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        using var cancellation = new CancellationTokenSource();
        var overview = store.GetOverview(new("operations"), cancellation.Token);
        await Task.Delay(100);
        cancellation.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => overview);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.IsType<SqlException>(exception.InnerException);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task ReportACanceledSqlUpcomingScheduleQueryAsACanceledOperation()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var persistenceScope = "schedule-upcoming-cancel-tests";
        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = persistenceScope,
        });
        await store.Initialize(new WorkScheduleStoreInitializationContext("operations"));
        var record = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.upcoming.cancel",
            WorkScheduleTiming.Once(DateTimeOffset.UtcNow + TimeSpan.FromHours(1)),
            DateTimeOffset.UtcNow);
        Assert.Equal(
            WorkScheduleStoreCreationStatus.Accepted,
            await store.Create(CreateStoreRequest(record with
            {
                Schedule = record.Schedule with { WorkSystemName = "operations" },
            })));

        await using var blocker = new SqlConnection(this.ConnectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var command = blocker.CreateCommand())
        {
            command.Transaction = (SqlTransaction)transaction;
            command.CommandText = """
UPDATE workable.WorkSchedules
SET LastRunAt = LastRunAt
WHERE PersistenceScope = @PersistenceScope
  AND WorkSystemName = N'operations'
  AND ScheduleId = @ScheduleId;
""";
            command.Parameters.AddWithValue("@PersistenceScope", persistenceScope);
            command.Parameters.AddWithValue("@ScheduleId", record.Schedule.Id.Value);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        using var cancellation = new CancellationTokenSource();
        var upcoming = store.ListUpcoming(new("operations"), cancellation.Token);
        await Task.Delay(100);
        cancellation.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upcoming);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task PageTheSqlScheduleOverviewByNextRunTime()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = "schedule-overview-limit-tests",
        });
        await store.Initialize(new WorkScheduleStoreInitializationContext("operations"));
        var now = DateTimeOffset.UtcNow;
        var template = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.overview.limit",
            WorkScheduleTiming.Once(now + TimeSpan.FromHours(1)),
            now);
        template = template with
        {
            Schedule = template.Schedule with { WorkSystemName = "operations" },
        };
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(template)));

        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, $"""
;WITH Numbers AS
(
    SELECT TOP (100)
           ROW_NUMBER() OVER (ORDER BY first.object_id, second.object_id) AS Number
    FROM sys.all_objects first
    CROSS JOIN sys.all_objects second
)
INSERT INTO workable.WorkSchedules
(
    ScheduleId, PersistenceScope, WorkSystemName, DefinitionName, TimingJson, InputJson,
    WorkerOptionsJson, RequestContextJson, Status, CreatedAt, NextRunAt, LastRunAt,
    CanceledAt, CanceledByJson, LeaseId, LeaseExpiresAt, DispatchStarted,
    ExecutionGrantJson, CreatedByJson, CreatedByKey, PayloadSizeBytes,
    CancellationPayloadReserveBytes
)
SELECT NEWID(), template.PersistenceScope, template.WorkSystemName, template.DefinitionName,
       template.TimingJson, template.InputJson, template.WorkerOptionsJson,
       template.RequestContextJson, template.Status,
       DATEADD(millisecond, -numbers.Number, template.CreatedAt), template.NextRunAt,
       template.LastRunAt, template.CanceledAt, template.CanceledByJson, template.LeaseId,
       template.LeaseExpiresAt, template.DispatchStarted, template.ExecutionGrantJson,
       template.CreatedByJson, template.CreatedByKey, template.PayloadSizeBytes,
       template.CancellationPayloadReserveBytes
FROM workable.WorkSchedules template
CROSS JOIN Numbers numbers
WHERE template.ScheduleId = '{template.Schedule.Id.Value:D}';
""");
        }

        var overview = await store.GetOverview(new(
            "operations",
            RecentScheduleTake: 1,
            UpcomingScheduleTake: 100,
            OccurrenceTake: 1));

        Assert.Equal(100, overview.Upcoming.Schedules.Count);
        Assert.Equal(101, overview.Upcoming.ActiveScheduleCount);
        Assert.Equal(101, overview.Upcoming.UpcomingScheduleCount);
        Assert.NotNull(overview.Upcoming.Cursor);
        Assert.NotNull(overview.Recent.Cursor);
        var anchoredOverview = await store.GetOverview(new(
            "operations",
            RecentScheduleTake: 100,
            UpcomingScheduleTake: 100,
            OccurrenceTake: 1,
            RecentCursor: overview.Recent.Cursor,
            UpcomingCursor: overview.Upcoming.Cursor));
        Assert.Equal(100, anchoredOverview.Recent.Schedules.Count);
        Assert.Single(anchoredOverview.Upcoming.Schedules);
        Assert.DoesNotContain(
            anchoredOverview.Recent.Schedules,
            schedule => overview.Recent.Schedules.Any(first => first.Id == schedule.Id));
        Assert.DoesNotContain(
            anchoredOverview.Upcoming.Schedules,
            schedule => overview.Upcoming.Schedules.Any(first => first.Id == schedule.Id));
        var next = await store.ListUpcoming(new(
            "operations",
            Take: 100,
            Cursor: overview.Upcoming.Cursor));
        Assert.Single(next.Schedules);
        Assert.DoesNotContain(next.Schedules, schedule =>
            overview.Upcoming.Schedules.Any(first => first.Id == schedule.Id));
    }

    [Fact]
    public async Task PageSchedulesAcrossEqualCreationTimesWithoutDuplicates()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var options = new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = "schedule-page-tests",
        };
        var store = new WorkableSqlServerScheduleStore(options);
        await store.Initialize(new WorkScheduleStoreInitializationContext("operations"));
        var createdAt = DateTimeOffset.UtcNow;
        var expectedIds = new[]
        {
            new WorkScheduleId(Guid.Parse("11111111-1111-1111-1111-111111111111")),
            new WorkScheduleId(Guid.Parse("22222222-2222-2222-2222-222222222222")),
            new WorkScheduleId(Guid.Parse("33333333-3333-3333-3333-333333333333")),
            new WorkScheduleId(Guid.Parse("44444444-4444-4444-4444-444444444444")),
        };
        foreach (var record in expectedIds.Select(id =>
        {
            var record = CreateSqlScheduleRecord(
                id,
                "sql.schedule.page",
                WorkScheduleTiming.Once(createdAt + TimeSpan.FromHours(1)),
                createdAt);
            return record with { Schedule = record.Schedule with { WorkSystemName = "operations" } };
        }))
        {
            Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(record)));
        }

        var first = await store.List(new WorkScheduleStoreListRequest(
            "operations",
            Status: WorkScheduleStatus.Active,
            Take: 2));
        var firstLast = first[^1];
        var second = await store.List(new WorkScheduleStoreListRequest(
            "operations",
            Status: WorkScheduleStatus.Active,
            Take: 2,
            Cursor: new WorkScheduleCursor(firstLast.CreatedAt, firstLast.Id)));

        Assert.Equal(2, first.Count);
        Assert.Equal(2, second.Count);
        Assert.Equal(
            expectedIds.OrderBy(id => id.Value),
            first.Concat(second).Select(schedule => schedule.Id).OrderBy(id => id.Value));
    }

    [Fact]
    public async Task ApplyScheduleReadScopesBeforeTakeAndPreserveCancellationPayloadQuotas()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = $"schedule-security-bounds-{Guid.NewGuid():N}",
        });
        await store.Initialize(new(null));
        var now = DateTimeOffset.UtcNow;
        var visible = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.visible",
            WorkScheduleTiming.Once(now + TimeSpan.FromDays(1)),
            now);
        var hidden = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.hidden",
            WorkScheduleTiming.Once(now + TimeSpan.FromDays(1)),
            now + TimeSpan.FromSeconds(1));
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(visible)));
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(hidden)));

        var scoped = await store.List(new(
            null,
            Take: 1,
            DefinitionNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sql.schedule.visible" }));

        Assert.Equal("sql.schedule.visible", Assert.Single(scoped).DefinitionName);

        const long basePayloadBytes = 100;
        var reservedPayloadBytes = basePayloadBytes +
            WorkScheduleStoreCreateRequest.CancellationActorPayloadReserveBytes;
        var reserving = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.cancel-reserve",
            WorkScheduleTiming.Once(now + TimeSpan.FromDays(1)),
            now + TimeSpan.FromSeconds(2));
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(
            reserving,
            payloadSizeBytes: reservedPayloadBytes,
            cancellationPayloadReserveBytes: WorkScheduleStoreCreateRequest.CancellationActorPayloadReserveBytes)));

        var canceled = await store.Cancel(new(
            null,
            reserving.Schedule.Id,
            now,
            new WorkActor("bounded-canceler")));

        Assert.NotNull(canceled);
        Assert.True(canceled.SerializedPayloadBytes <= reservedPayloadBytes);

        var terminal = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.completed-reserve",
            WorkScheduleTiming.Once(now),
            now - TimeSpan.FromSeconds(1));
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(
            terminal,
            payloadSizeBytes: reservedPayloadBytes,
            cancellationPayloadReserveBytes: WorkScheduleStoreCreateRequest.CancellationActorPayloadReserveBytes)));
        var claim = Assert.Single(await store.ClaimDue(new(null, now, TimeSpan.FromMinutes(1))));
        Assert.True(await store.BeginDispatch(new(
            null,
            terminal.Schedule.Id,
            claim.LeaseId,
            now,
            now + TimeSpan.FromMinutes(1))));
        await store.CompleteClaim(new(
            null,
            terminal.Schedule.Id,
            claim.LeaseId,
            CreateSqlOccurrence(terminal.Schedule.Id, claim, now, WorkerId.New()),
            WorkScheduleStatus.Completed,
            NextRunAt: null,
            MaximumRetainedOccurrences: 100,
            MaximumRetainedOccurrencePayloadBytes: 1_000_000));

        var completed = await store.Get(new(null, terminal.Schedule.Id));
        Assert.Equal(basePayloadBytes, completed!.SerializedPayloadBytes);
    }

    [Fact]
    public async Task PersistCronScheduleTimingWithoutASeparateSchemaShape()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = "schedule-cron",
        });
        await store.Initialize(new WorkScheduleStoreInitializationContext("operations"));
        var startsAt = new DateTimeOffset(2026, 9, 10, 0, 0, 0, TimeSpan.Zero);
        var timing = WorkScheduleTiming.Cron(
            "0 9 * * 1-5",
            "America/Los_Angeles",
            startsAt,
            runMissedExecution: false);
        var id = WorkScheduleId.New();
        var record = CreateSqlScheduleRecord(id, "sql.schedule.cron", timing, startsAt);
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(record with
        {
            Schedule = record.Schedule with { WorkSystemName = "operations" },
        })));

        var persisted = await store.Get(new("operations", id));

        Assert.NotNull(persisted);
        Assert.Equal(timing, persisted.Schedule.Timing);
        Assert.True(persisted.Schedule.Timing.IsCron);
        Assert.Null(persisted.Schedule.Timing.Interval);
        Assert.Equal("0 9 * * 1-5", persisted.Schedule.Timing.CronExpression);
        Assert.Equal("America/Los_Angeles", persisted.Schedule.Timing.TimeZoneId);
        Assert.False(persisted.Schedule.Timing.RunMissedExecution);
    }

    [Fact]
    public async Task EnforceSqlScheduleAdmissionLimitsAtomicallyAcrossHosts()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var options = new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = "schedule-admission-limits",
        };
        var firstStore = new WorkableSqlServerScheduleStore(options);
        var secondStore = new WorkableSqlServerScheduleStore(options);
        await firstStore.Initialize(new(null));
        await secondStore.Initialize(new(null));
        var now = DateTimeOffset.UtcNow;
        var alpha = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.alpha",
            WorkScheduleTiming.Once(now + TimeSpan.FromHours(1)),
            now);
        var beta = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.beta",
            WorkScheduleTiming.Once(now + TimeSpan.FromHours(1)),
            now);
        var concurrent = await Task.WhenAll(
            firstStore.Create(CreateStoreRequest(alpha, maximumActiveSchedules: 1, maximumActiveSchedulesPerDefinition: 1)),
            secondStore.Create(CreateStoreRequest(beta, maximumActiveSchedules: 1, maximumActiveSchedulesPerDefinition: 1)));

        Assert.Single(concurrent, status => status == WorkScheduleStoreCreationStatus.Accepted);
        Assert.Single(concurrent, status => status == WorkScheduleStoreCreationStatus.SystemLimitReached);

        var accepted = (await firstStore.Get(new(null, alpha.Schedule.Id))) ?? await firstStore.Get(new(null, beta.Schedule.Id));
        Assert.NotNull(accepted);
        await firstStore.Cancel(new(null, accepted.Schedule.Id, now, new WorkActor("capacity-canceler")));
        var firstAlpha = await firstStore.Create(CreateStoreRequest(alpha with
        {
            Schedule = alpha.Schedule with { Id = WorkScheduleId.New() },
        }, maximumActiveSchedules: 2, maximumActiveSchedulesPerDefinition: 1));
        var secondAlpha = await secondStore.Create(CreateStoreRequest(alpha with
        {
            Schedule = alpha.Schedule with { Id = WorkScheduleId.New() },
        }, maximumActiveSchedules: 2, maximumActiveSchedulesPerDefinition: 1));

        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, firstAlpha);
        Assert.Equal(WorkScheduleStoreCreationStatus.DefinitionLimitReached, secondAlpha);

        var actorAlpha = alpha with
        {
            Schedule = alpha.Schedule with
            {
                Id = WorkScheduleId.New(),
                WorkSystemName = "actor-capacity",
            },
        };
        var actorBeta = beta with
        {
            Schedule = beta.Schedule with
            {
                Id = WorkScheduleId.New(),
                WorkSystemName = "actor-capacity",
            },
        };
        var actorConcurrent = await Task.WhenAll(
            firstStore.Create(CreateStoreRequest(
                actorAlpha,
                maximumActiveSchedules: 10,
                maximumActiveSchedulesPerDefinition: 10,
                maximumActiveSchedulesPerActor: 1)),
            secondStore.Create(CreateStoreRequest(
                actorBeta,
                maximumActiveSchedules: 10,
                maximumActiveSchedulesPerDefinition: 10,
                maximumActiveSchedulesPerActor: 1)));

        Assert.Single(actorConcurrent, status => status == WorkScheduleStoreCreationStatus.Accepted);
        Assert.Single(actorConcurrent, status => status == WorkScheduleStoreCreationStatus.ActiveActorLimitReached);

        var otherActor = new WorkActor("other-sql-schedule-test");
        var otherActorRecord = actorAlpha with
        {
            Schedule = actorAlpha.Schedule with
            {
                Id = WorkScheduleId.New(),
                CreatedBy = otherActor,
            },
            RequestContext = WorkRequestContext.Create(
                WorkInvocationChannel.InProcess,
                otherActor,
                isAuthenticated: true),
        };
        Assert.Equal(
            WorkScheduleStoreCreationStatus.Accepted,
            await firstStore.Create(CreateStoreRequest(
                otherActorRecord,
                maximumActiveSchedules: 10,
                maximumActiveSchedulesPerDefinition: 10,
                maximumActiveSchedulesPerActor: 1)));
    }

    [Fact]
    public async Task ConcurrentSqlScheduleCreationAndCleanupUseOneLockOrder()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var options = new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = $"schedule-create-cleanup-{Guid.NewGuid():N}",
        };
        var createStore = new WorkableSqlServerScheduleStore(options);
        var cleanupStore = new WorkableSqlServerScheduleStore(options);
        await createStore.Initialize(new(null));
        await cleanupStore.Initialize(new(null));
        var now = DateTimeOffset.UtcNow;

        for (var round = 0; round < 50; round++)
        {
            var systemName = $"create-cleanup-{round}";
            var record = CreateSqlScheduleRecord(
                WorkScheduleId.New(),
                "sql.schedule.create-cleanup",
                WorkScheduleTiming.Once(now + TimeSpan.FromDays(1)),
                now);
            record = record with { Schedule = record.Schedule with { WorkSystemName = systemName } };
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var create = Task.Run(async () =>
            {
                await gate.Task;
                return await createStore.Create(CreateStoreRequest(record));
            });
            var cleanup = Task.Run(async () =>
            {
                await gate.Task;
                return await cleanupStore.DeleteExpiredSchedules(new(systemName, now));
            });

            gate.SetResult();
            await Task.WhenAll(create, cleanup).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await create);
            Assert.Equal(0, await cleanup);
        }
    }

    [Fact]
    public async Task EnforceSqlOccurrenceCountAndPayloadQuotasAcrossConcurrentSchedules()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var persistenceScope = $"schedule-occurrence-quotas-{Guid.NewGuid():N}";
        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = persistenceScope,
        });
        const string systemName = "occurrence-quota-system";
        await store.Initialize(new(systemName));
        var now = DateTimeOffset.UtcNow;

        async Task<WorkScheduleClaim[]> PrepareClaims(int count, string definitionPrefix)
        {
            for (var index = 0; index < count; index++)
            {
                var record = CreateSqlScheduleRecord(
                    WorkScheduleId.New(),
                    $"{definitionPrefix}.{index}",
                    WorkScheduleTiming.Once(now - TimeSpan.FromSeconds(1)),
                    now - TimeSpan.FromMinutes(1));
                record = record with { Schedule = record.Schedule with { WorkSystemName = systemName } };
                Assert.Equal(
                    WorkScheduleStoreCreationStatus.Accepted,
                    await store.Create(CreateStoreRequest(record)));
            }

            var claims = (await store.ClaimDue(new(
                systemName,
                now,
                TimeSpan.FromMinutes(1),
                count))).ToArray();
            Assert.Equal(count, claims.Length);
            foreach (var claim in claims)
            {
                Assert.True(await store.BeginDispatch(new(
                    systemName,
                    claim.Record.Schedule.Id,
                    claim.LeaseId,
                    now,
                    now + TimeSpan.FromMinutes(1))));
            }

            return claims;
        }

        static Task Complete(
            WorkableSqlServerScheduleStore target,
            string workSystemName,
            WorkScheduleClaim claim,
            DateTimeOffset attemptedAt,
            int maximumCount,
            long maximumBytes)
            => target.CompleteClaim(new(
                workSystemName,
                claim.Record.Schedule.Id,
                claim.LeaseId,
                CreateSqlOccurrence(claim.Record.Schedule.Id, claim, attemptedAt, WorkerId.New()),
                WorkScheduleStatus.Completed,
                null,
                maximumCount,
                maximumBytes));

        var countClaims = await PrepareClaims(2, "sql.schedule.count-quota");
        await Task.WhenAll(countClaims.Select((claim, index) => Complete(
            store,
            systemName,
            claim,
            now + TimeSpan.FromSeconds(index),
            maximumCount: 1,
            maximumBytes: 1_000)));
        var afterCountQuota = await Task.WhenAll(countClaims.Select(claim =>
            store.ListOccurrences(new(systemName, claim.Record.Schedule.Id))));
        Assert.Equal(1, afterCountQuota.Sum(static occurrences => occurrences.Count));
        Assert.Equal((1L, 2L), await this.ReadOccurrenceUsage(persistenceScope, systemName));

        var payloadClaims = await PrepareClaims(2, "sql.schedule.payload-quota");
        await Task.WhenAll(payloadClaims.Select((claim, index) => Complete(
            store,
            systemName,
            claim,
            now + TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(index),
            maximumCount: 100,
            maximumBytes: 2)));
        var everyClaim = countClaims.Concat(payloadClaims).ToArray();
        var afterPayloadQuota = await Task.WhenAll(everyClaim.Select(claim =>
            store.ListOccurrences(new(systemName, claim.Record.Schedule.Id))));
        Assert.Equal(1, afterPayloadQuota.Sum(static occurrences => occurrences.Count));
        Assert.Equal((1L, 2L), await this.ReadOccurrenceUsage(persistenceScope, systemName));
    }

    [Fact]
    public async Task MaintainSqlOccurrenceUsageAcrossCompletionAndCleanup()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var persistenceScope = $"schedule-occurrence-usage-{Guid.NewGuid():N}";
        const string systemName = "occurrence-usage-system";
        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = persistenceScope,
        });
        await store.Initialize(new(systemName));
        var now = DateTimeOffset.UtcNow;

        async Task CompleteSchedule(string definitionName, DateTimeOffset expiresAt)
        {
            var record = CreateSqlScheduleRecord(
                WorkScheduleId.New(),
                definitionName,
                WorkScheduleTiming.Once(now - TimeSpan.FromSeconds(1)),
                now - TimeSpan.FromMinutes(1));
            record = record with { Schedule = record.Schedule with { WorkSystemName = systemName } };
            Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(record)));
            var claim = Assert.Single(await store.ClaimDue(new(systemName, now, TimeSpan.FromMinutes(1))));
            Assert.True(await store.BeginDispatch(new(
                systemName,
                record.Schedule.Id,
                claim.LeaseId,
                now,
                now + TimeSpan.FromMinutes(1))));
            await store.CompleteClaim(new(
                systemName,
                record.Schedule.Id,
                claim.LeaseId,
                CreateSqlOccurrence(record.Schedule.Id, claim, now, WorkerId.New()) with { ExpiresAt = expiresAt },
                WorkScheduleStatus.Completed,
                null,
                MaximumRetainedOccurrences: 100,
                MaximumRetainedOccurrencePayloadBytes: 1_000));
        }

        await CompleteSchedule("sql.schedule.usage.expired", now - TimeSpan.FromSeconds(1));
        await CompleteSchedule("sql.schedule.usage.retained", now + TimeSpan.FromDays(1));
        Assert.Equal((2L, 4L), await this.ReadOccurrenceUsage(persistenceScope, systemName));

        Assert.Equal(1, await store.DeleteExpiredOccurrences(new(systemName, now)));
        Assert.Equal((1L, 2L), await this.ReadOccurrenceUsage(persistenceScope, systemName));

        Assert.Equal(2, await store.DeleteExpiredSchedules(new(systemName, now + TimeSpan.FromDays(1))));
        Assert.Equal((0L, 0L), await this.ReadOccurrenceUsage(persistenceScope, systemName));

        var repairRecord = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.usage.repair",
            WorkScheduleTiming.Once(now - TimeSpan.FromSeconds(1)),
            now);
        repairRecord = repairRecord with { Schedule = repairRecord.Schedule with { WorkSystemName = systemName } };
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(repairRecord)));
        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, $"""
DELETE FROM workable.WorkScheduleOccurrenceUsage
WHERE PersistenceScope = N'{persistenceScope}'
  AND WorkSystemName = N'{systemName}';
""");
        }

        var repairClaim = Assert.Single(await store.ClaimDue(new(systemName, now, TimeSpan.FromMinutes(1))));
        Assert.True(await store.BeginDispatch(new(
            systemName,
            repairRecord.Schedule.Id,
            repairClaim.LeaseId,
            now,
            now + TimeSpan.FromMinutes(1))));
        await store.CompleteClaim(new(
            systemName,
            repairRecord.Schedule.Id,
            repairClaim.LeaseId,
            CreateSqlOccurrence(repairRecord.Schedule.Id, repairClaim, now, WorkerId.New()),
            WorkScheduleStatus.Completed,
            null,
            MaximumRetainedOccurrences: 100,
            MaximumRetainedOccurrencePayloadBytes: 1_000));
        Assert.Equal((1L, 2L), await this.ReadOccurrenceUsage(persistenceScope, systemName));
    }

    [Fact]
    public async Task BoundSqlScheduleClaimsAndOccurrenceQueriesBySerializedPayload()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = $"schedule-query-budgets-{Guid.NewGuid():N}",
        });
        const string claimSystem = "claim-byte-budget";
        const string occurrenceSystem = "occurrence-query-byte-budget";
        await store.Initialize(new(claimSystem));
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 3; index++)
        {
            var record = CreateSqlScheduleRecord(
                WorkScheduleId.New(),
                $"sql.schedule.claim-budget.{index}",
                WorkScheduleTiming.Once(now - TimeSpan.FromSeconds(1)),
                now - TimeSpan.FromMinutes(1));
            record = record with { Schedule = record.Schedule with { WorkSystemName = claimSystem } };
            Assert.Equal(
                WorkScheduleStoreCreationStatus.Accepted,
                await store.Create(CreateStoreRequest(record, payloadSizeBytes: 100)));
        }

        var boundedClaims = await store.ClaimDue(new(
            claimSystem,
            now,
            TimeSpan.FromMinutes(1),
            MaximumCount: 3,
            MaximumPayloadBytes: 150));
        Assert.Single(boundedClaims);
        Assert.Equal(100, boundedClaims[0].Record.SerializedPayloadBytes);

        var occurrenceRecord = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.occurrence-query-budget",
            WorkScheduleTiming.Every(TimeSpan.FromMinutes(1), now - TimeSpan.FromSeconds(1)),
            now - TimeSpan.FromMinutes(1));
        occurrenceRecord = occurrenceRecord with
        {
            Schedule = occurrenceRecord.Schedule with { WorkSystemName = occurrenceSystem },
        };
        Assert.Equal(
            WorkScheduleStoreCreationStatus.Accepted,
            await store.Create(CreateStoreRequest(occurrenceRecord)));

        async Task CompleteOccurrence(DateTimeOffset dueAt, WorkScheduleStatus status)
        {
            var claim = Assert.Single(await store.ClaimDue(new(
                occurrenceSystem,
                dueAt,
                TimeSpan.FromMinutes(1))));
            Assert.True(await store.BeginDispatch(new(
                occurrenceSystem,
                occurrenceRecord.Schedule.Id,
                claim.LeaseId,
                dueAt,
                dueAt + TimeSpan.FromMinutes(1))));
            await store.CompleteClaim(new(
                occurrenceSystem,
                occurrenceRecord.Schedule.Id,
                claim.LeaseId,
                CreateSqlOccurrence(occurrenceRecord.Schedule.Id, claim, dueAt, WorkerId.New()),
                status,
                status == WorkScheduleStatus.Active ? dueAt + TimeSpan.FromSeconds(1) : null,
                MaximumRetainedOccurrences: 100,
                MaximumRetainedOccurrencePayloadBytes: 1_000));
        }

        await CompleteOccurrence(now, WorkScheduleStatus.Active);
        await CompleteOccurrence(now + TimeSpan.FromSeconds(2), WorkScheduleStatus.Completed);

        var boundedOccurrences = await store.ListOccurrences(new(
            occurrenceSystem,
            occurrenceRecord.Schedule.Id,
            Take: 100,
            MaximumPayloadBytes: 2));
        Assert.Single(boundedOccurrences);
    }

    [Fact]
    public async Task ScheduleQuotasCountOnlyTheirScopeAndPreserveRejectionPrecedence()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        WorkableSqlServerScheduleStore Store(string scope) => new(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = scope,
        });
        var store = Store("quota-target");
        await store.Initialize(new(null));
        var now = DateTimeOffset.UtcNow;
        WorkSchedulePersistenceRecord Record(string system, string definition, string creator)
        {
            var item = CreateSqlScheduleRecord(WorkScheduleId.New(), definition,
                WorkScheduleTiming.Once(now.AddHours(1)), now);
            var actor = new WorkActor(creator);
            return item with
            {
                Schedule = item.Schedule with { WorkSystemName = system, CreatedBy = actor },
                RequestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess, actor, isAuthenticated: true),
            };
        }

        var other = Store("other-scope");
        await other.Initialize(new("target"));
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted,
            await other.Create(CreateStoreRequest(Record("target", "alpha", "first"))));
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted,
            await store.Create(CreateStoreRequest(Record("other", "alpha", "first"))));
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted,
            await store.Create(CreateStoreRequest(Record("target", "alpha", "first"), payloadSizeBytes: 300)));
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted,
            await store.Create(CreateStoreRequest(Record("target", "beta", "second"), payloadSizeBytes: 200)));

        var request = CreateStoreRequest(Record("target", "alpha", "first"),
            maximumActiveSchedules: 2, maximumActiveSchedulesPerDefinition: 1,
            maximumActiveSchedulesPerActor: 1, payloadSizeBytes: 100,
            maximumSchedulePayloadBytes: 99, maximumRetainedSchedules: 2, maximumRetainedSchedulesPerActor: 1,
            maximumRetainedPayloadBytes: 599, maximumRetainedPayloadBytesPerActor: 399);
        Assert.Equal(WorkScheduleStoreCreationStatus.PayloadTooLarge, await store.Create(request));
        request = request with { MaximumSchedulePayloadBytes = 100 };
        Assert.Equal(WorkScheduleStoreCreationStatus.RetainedSystemLimitReached, await store.Create(request));
        request = request with { MaximumRetainedSchedules = 3 };
        Assert.Equal(WorkScheduleStoreCreationStatus.RetainedActorLimitReached, await store.Create(request));
        request = request with { MaximumRetainedSchedulesPerActor = 2 };
        Assert.Equal(WorkScheduleStoreCreationStatus.RetainedSystemBytesLimitReached, await store.Create(request));
        request = request with { MaximumRetainedPayloadBytes = 600 };
        Assert.Equal(WorkScheduleStoreCreationStatus.RetainedActorBytesLimitReached, await store.Create(request));
        request = request with { MaximumRetainedPayloadBytesPerActor = 400 };
        Assert.Equal(WorkScheduleStoreCreationStatus.SystemLimitReached, await store.Create(request));
        request = request with { MaximumActiveSchedules = 3 };
        Assert.Equal(WorkScheduleStoreCreationStatus.ActiveActorLimitReached, await store.Create(request));
        request = request with { MaximumActiveSchedulesPerActor = 2 };
        Assert.Equal(WorkScheduleStoreCreationStatus.DefinitionLimitReached, await store.Create(request));
        request = request with { MaximumActiveSchedulesPerDefinition = 2 };
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(request));
    }

    [Fact]
    public async Task EnforceSqlSchedulePayloadAndRetainedHistoryLimits()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = $"schedule-retained-limits-{Guid.NewGuid():N}",
        });
        await store.Initialize(new(null));
        var now = DateTimeOffset.UtcNow;
        WorkSchedulePersistenceRecord Record(string systemName)
        {
            var record = CreateSqlScheduleRecord(
                WorkScheduleId.New(),
                "sql.schedule.retained",
                WorkScheduleTiming.Once(now + TimeSpan.FromHours(1)),
                now);
            return record with { Schedule = record.Schedule with { WorkSystemName = systemName } };
        }

        var payloadTooLarge = await store.Create(CreateStoreRequest(
            Record("payload"),
            payloadSizeBytes: 101,
            maximumSchedulePayloadBytes: 100));

        var systemCountSeed = Record("system-count");
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(
            systemCountSeed,
            maximumRetainedSchedules: 1,
            maximumRetainedSchedulesPerActor: 10)));
        Assert.NotNull(await store.Cancel(new("system-count", systemCountSeed.Schedule.Id, now, new WorkActor("canceler"))));
        var retainedSystemCount = await store.Create(CreateStoreRequest(
            Record("system-count"),
            maximumRetainedSchedules: 1,
            maximumRetainedSchedulesPerActor: 10));

        var actorCountSeed = Record("actor-count");
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(
            actorCountSeed,
            maximumRetainedSchedules: 10,
            maximumRetainedSchedulesPerActor: 1)));
        Assert.NotNull(await store.Cancel(new("actor-count", actorCountSeed.Schedule.Id, now, new WorkActor("canceler"))));
        var retainedActorCount = await store.Create(CreateStoreRequest(
            Record("actor-count"),
            maximumRetainedSchedules: 10,
            maximumRetainedSchedulesPerActor: 1));

        var retainedSystemBytes = await store.Create(CreateStoreRequest(
            Record("system-bytes"),
            payloadSizeBytes: 100,
            maximumRetainedPayloadBytes: 50,
            maximumRetainedPayloadBytesPerActor: 1_000));
        var retainedActorBytes = await store.Create(CreateStoreRequest(
            Record("actor-bytes"),
            payloadSizeBytes: 100,
            maximumRetainedPayloadBytes: 1_000,
            maximumRetainedPayloadBytesPerActor: 50));
        var longActor = new WorkActor(new string('a', 5_000));
        var longActorContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            longActor,
            isAuthenticated: true);
        var longActorRecord = Record("long-actor");
        longActorRecord = longActorRecord with
        {
            Schedule = longActorRecord.Schedule with { CreatedBy = longActor },
            RequestContext = longActorContext,
        };
        var longActorStatus = await store.Create(CreateStoreRequest(longActorRecord, payloadSizeBytes: 10_000));
        var persistedLongActor = await store.Get(new("long-actor", longActorRecord.Schedule.Id));
        var maximumDefinitionRecord = Record("maximum-definition");
        maximumDefinitionRecord = maximumDefinitionRecord with
        {
            Schedule = maximumDefinitionRecord.Schedule with { DefinitionName = new string('d', 450) },
        };
        var maximumDefinitionStatus = await store.Create(CreateStoreRequest(maximumDefinitionRecord));
        var longDefinitionRecord = Record("long-definition");
        longDefinitionRecord = longDefinitionRecord with
        {
            Schedule = longDefinitionRecord.Schedule with { DefinitionName = new string('d', 451) },
        };
        var longDefinitionStatus = await store.Create(CreateStoreRequest(longDefinitionRecord));

        Assert.Equal(WorkScheduleStoreCreationStatus.PayloadTooLarge, payloadTooLarge);
        Assert.Equal(WorkScheduleStoreCreationStatus.RetainedSystemLimitReached, retainedSystemCount);
        Assert.Equal(WorkScheduleStoreCreationStatus.RetainedActorLimitReached, retainedActorCount);
        Assert.Equal(WorkScheduleStoreCreationStatus.RetainedSystemBytesLimitReached, retainedSystemBytes);
        Assert.Equal(WorkScheduleStoreCreationStatus.RetainedActorBytesLimitReached, retainedActorBytes);
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, longActorStatus);
        Assert.Equal(longActor.Id, persistedLongActor!.Schedule.CreatedBy.Id);
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, maximumDefinitionStatus);
        Assert.Equal(WorkScheduleStoreCreationStatus.InvalidDefinitionName, longDefinitionStatus);
        Assert.Null(await store.Get(new("long-definition", longDefinitionRecord.Schedule.Id)));
    }

    [Fact]
    public async Task TrackSchedulerAvailabilityPerHostAndSystem()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = $"schedule-host-presence-{Guid.NewGuid():N}",
        });
        await store.Initialize(new("operations"));
        var hostRunId = Guid.NewGuid();
        var startedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1);
        var observedAt = DateTimeOffset.UtcNow;
        var availableAt = observedAt + TimeSpan.FromSeconds(2);
        var unavailableAt = observedAt + TimeSpan.FromSeconds(4);
        Assert.Empty(await store.ClaimDueAndObserveHost(
            new("operations", observedAt, TimeSpan.FromMinutes(1)),
            new(
                "operations",
                hostRunId,
                startedAt,
                observedAt,
                observedAt + TimeSpan.FromSeconds(3),
                observedAt - TimeSpan.FromDays(7))));

        var available = await store.FindAvailableTimes(new(
            "operations",
            new HashSet<DateTimeOffset> { availableAt, unavailableAt }));
        var otherSystem = await store.FindAvailableTimes(new(
            "other",
            new HashSet<DateTimeOffset> { availableAt }));
        await store.EndHost(new("operations", hostRunId, observedAt + TimeSpan.FromSeconds(1)));
        var afterEnd = await store.FindAvailableTimes(new(
            "operations",
            new HashSet<DateTimeOffset> { availableAt }));

        Assert.Contains(availableAt, available);
        Assert.DoesNotContain(unavailableAt, available);
        Assert.Empty(otherSystem);
        Assert.Empty(afterEnd);
    }

    [Fact]
    public async Task RecoverSqlBackedSchedulesAfterRestartUsingTheirMissedExecutionPolicy()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var executions = 0;
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerPersistence(
                this.ConnectionString,
                SchemaName,
                persistenceScope: "schedule-restart")
            .AddWorkableSystem(builder => builder
                .RequireAuthorization(false)
                .EnableScheduling()
                .AddWork(
                    WorkDefinition.Create("sql.schedule.restart"),
                    (_, _, _) =>
                    {
                        Interlocked.Increment(ref executions);
                        return Task.FromResult(WorkExecutionResult.Success());
                    }))
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        // Keep the due boundary beyond the scheduler's five-second host-presence lease so
        // a delayed graceful shutdown cannot make this host appear available at that time.
        var dueAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6);
        var retry = await system.Schedules.Create(new(
            "sql.schedule.restart",
            WorkScheduleTiming.Once(dueAt, runMissedExecution: true)));
        var skip = await system.Schedules.Create(new(
            "sql.schedule.restart",
            WorkScheduleTiming.Once(dueAt, runMissedExecution: false)));
        await system.Stop();
        var restartDelay = dueAt + TimeSpan.FromMilliseconds(150) - DateTimeOffset.UtcNow;
        if (restartDelay > TimeSpan.Zero)
        {
            await Task.Delay(restartDelay);
        }

        await system.Start();
        var retryOccurrence = await WaitForSqlOccurrence(system.Schedules, retry.Schedule!.Id);
        var skipOccurrence = await WaitForSqlOccurrence(system.Schedules, skip.Schedule!.Id);

        Assert.Equal(WorkScheduleOccurrenceStatus.Accepted, retryOccurrence.Status);
        Assert.Equal(WorkScheduleOccurrenceStatus.Skipped, skipOccurrence.Status);
        Assert.Equal(1, Volatile.Read(ref executions));
    }

    [Fact]
    public async Task DispatchOneDueScheduleAcrossTwoSqlBackedSchedulerHosts()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var options = new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = "schedule-multi-host",
        };
        var preparationStore = new WorkableSqlServerScheduleStore(options);
        await preparationStore.Initialize(new(null));
        var scheduleId = WorkScheduleId.New();
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await preparationStore.Create(CreateStoreRequest(CreateSqlScheduleRecord(
            scheduleId,
            "sql.schedule.multi-host",
            new WorkScheduleTiming(now - TimeSpan.FromSeconds(1)),
            createdAt: now - TimeSpan.FromSeconds(2)))));
        var coordinator = new FirstClaimCoordinator(participantCount: 2);
        var executions = 0;
        var firstStore = new CoordinatedScheduleStore(new WorkableSqlServerScheduleStore(options), coordinator);
        var secondStore = new CoordinatedScheduleStore(new WorkableSqlServerScheduleStore(options), coordinator);
        await using var firstProvider = CreateScheduledSqlHost(firstStore, () => Interlocked.Increment(ref executions));
        await using var secondProvider = CreateScheduledSqlHost(secondStore, () => Interlocked.Increment(ref executions));
        var firstSystem = firstProvider.GetRequiredService<IWorkSystemRegistry>().Default;
        var secondSystem = secondProvider.GetRequiredService<IWorkSystemRegistry>().Default;

        await Task.WhenAll(firstSystem.Start(), secondSystem.Start());
        await TestEventually.Until(
            () => Volatile.Read(ref executions) == 1,
            "Expected one scheduler host to dispatch the due SQL schedule.");
        var occurrence = await WaitForSqlOccurrence(firstSystem.Schedules, scheduleId);
        await Task.Delay(TimeSpan.FromMilliseconds(1_200));

        Assert.Equal(1, Volatile.Read(ref executions));
        Assert.Equal(WorkScheduleOccurrenceStatus.Accepted, occurrence.Status);
        Assert.Equal(2, coordinator.Arrivals);
        Assert.True(firstStore.ClaimCalls > 0);
        Assert.True(secondStore.ClaimCalls > 0);
    }

    [Fact]
    public async Task ReclaimAnExpiredSqlScheduleLeaseAndFenceItsStaleCompletion()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var options = new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = "schedule-lease-replay",
        };
        var firstStore = new WorkableSqlServerScheduleStore(options);
        var secondStore = new WorkableSqlServerScheduleStore(options);
        await firstStore.Initialize(new(null));
        await secondStore.Initialize(new(null));
        var scheduleId = WorkScheduleId.New();
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await firstStore.Create(CreateStoreRequest(CreateSqlScheduleRecord(
            scheduleId,
            "sql.schedule.lease",
            new WorkScheduleTiming(now - TimeSpan.FromSeconds(1)),
            createdAt: now - TimeSpan.FromSeconds(2)))));
        var firstClaim = Assert.Single(await firstStore.ClaimDue(new(
            null,
            now,
            TimeSpan.FromSeconds(1))));
        Assert.False(await firstStore.BeginDispatch(new(
            null,
            scheduleId,
            Guid.NewGuid(),
            now + TimeSpan.FromMilliseconds(500),
            now + TimeSpan.FromSeconds(1))));
        Assert.True(await firstStore.BeginDispatch(new(
            null,
            scheduleId,
            firstClaim.LeaseId,
            now + TimeSpan.FromMilliseconds(500),
            now + TimeSpan.FromSeconds(1))));
        Assert.Null(await secondStore.Cancel(new(
            null,
            scheduleId,
            now + TimeSpan.FromMilliseconds(500),
            new WorkActor("dispatch-race-canceler"))));

        Assert.Empty(await secondStore.ClaimDue(new(
            null,
            now + TimeSpan.FromMilliseconds(500),
            TimeSpan.FromSeconds(1))));
        var replayedClaim = Assert.Single(await secondStore.ClaimDue(new(
            null,
            now + TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1))));
        Assert.False(await firstStore.BeginDispatch(new(
            null,
            scheduleId,
            firstClaim.LeaseId,
            now + TimeSpan.FromSeconds(1),
            now + TimeSpan.FromSeconds(2))));
        Assert.True(await secondStore.BeginDispatch(new(
            null,
            scheduleId,
            replayedClaim.LeaseId,
            now + TimeSpan.FromSeconds(1),
            now + TimeSpan.FromSeconds(2))));
        var staleOccurrence = CreateSqlOccurrence(scheduleId, firstClaim, now, WorkerId.New());
        await firstStore.CompleteClaim(new(
            null,
            scheduleId,
            firstClaim.LeaseId,
            staleOccurrence,
            WorkScheduleStatus.Completed,
            null,
            100_000,
            67_108_864));

        Assert.Empty(await firstStore.ListOccurrences(new(null, scheduleId)));
        Assert.Equal(WorkScheduleStatus.Active, (await firstStore.Get(new(null, scheduleId)))!.Schedule.Status);
        var acceptedWorkerId = WorkerId.New();
        await secondStore.CompleteClaim(new(
            null,
            scheduleId,
            replayedClaim.LeaseId,
            CreateSqlOccurrence(scheduleId, replayedClaim, now + TimeSpan.FromSeconds(1), acceptedWorkerId),
            WorkScheduleStatus.Completed,
            null,
            100_000,
            67_108_864));

        var occurrence = Assert.Single(await firstStore.ListOccurrences(new(null, scheduleId)));
        Assert.Equal(acceptedWorkerId, occurrence.WorkerId);
        Assert.Equal(WorkScheduleStatus.Completed, (await firstStore.Get(new(null, scheduleId)))!.Schedule.Status);
    }

    private static string CreateDatabaseName()
        => "WorkableTests_" + Guid.NewGuid().ToString("N");

    private static bool IsTransientFileInitializationFailure(SqlException exception)
        => exception.Errors.Cast<SqlError>()
            .Any(error => error.Number == TransientFileInitializationErrorNumber);

    private static Task DropDatabaseIfExists(SqlConnection connection, string databaseName)
        => Execute(connection, $"""
IF DB_ID(N'{Escape(databaseName)}') IS NOT NULL
BEGIN
    ALTER DATABASE {Quote(databaseName)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE {Quote(databaseName)};
END
""");

    [Fact]
    public async Task StartInitializesWorkEntriesSchema()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var system = this.CreateSystem(
            "sql-schema",
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration.QueueDurably().DoNotStart());

        await system.Start();
        await StopWithTimeout(system);

        await using var connection = await this.OpenConnection();
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.tables tables
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable' AND tables.name = N'WorkEntries';
"""));
        Assert.Equal(0, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkEntries'
  AND columns.name IN
  (
      N'IsDurableQueued', N'HasPersistentConcurrency', N'ConcurrencyType', N'ConcurrencyValue',
      N'ClaimedBy', N'ClaimedAt', N'LeaseId', N'LeaseExpiresAt', N'ConcurrencyBucket'
  );
"""));
        Assert.Equal(2, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkEntries'
	  AND columns.name IN (N'FailedAt', N'FailureMessagesJson');
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkEntries'
  AND columns.name = N'WorkflowProvenanceJson';
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.tables tables
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable' AND tables.name = N'WorkQueueEntries';
"""));
        Assert.Equal(6, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkQueueEntries'
  AND columns.name IN (N'WorkerId', N'HasPersistentConcurrency', N'ConcurrencyScope', N'ConcurrencyMaximumCapacity', N'LeaseExpiresAt', N'ConcurrencyBucket');
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkQueueEntries'
  AND columns.name = N'Disposition';
"""));
        Assert.Equal(0, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkEntries'
  AND indexes.name IN
  (
      N'IX_WorkableWorkEntries_Ready',
      N'IX_WorkableWorkEntries_PersistentConcurrencyReady',
      N'IX_WorkableWorkEntries_Concurrency'
  );
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkQueueEntries'
  AND indexes.name = N'IX_WorkableWorkQueueEntries_Ready'
  AND indexes.filter_definition LIKE N'%Disposition%Ready%';
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkQueueEntries'
  AND indexes.name = N'IX_WorkableWorkQueueEntries_Failed';
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkQueueEntries'
  AND indexes.name = N'IX_WorkableWorkQueueEntries_PersistentConcurrencyReady'
  AND indexes.filter_definition LIKE N'%Disposition%Ready%'
  AND indexes.filter_definition LIKE N'%HasPersistentConcurrency%';
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkQueueEntries'
  AND indexes.name = N'IX_WorkableWorkQueueEntries_Concurrency';
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkEntries'
  AND indexes.name = N'UX_WorkableWorkEntries_Idempotency'
  AND indexes.filter_definition LIKE N'%HasIdempotencyReservation%';
"""));
        Assert.Equal(0, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkEntries'
  AND columns.name IN (N'WorkSystemId', N'DefinitionId');
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.tables tables
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable' AND tables.name = N'WorkflowRuns';
"""));
        Assert.Equal(7, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkflowRuns'
  AND columns.name IN (N'PersistenceScope', N'DefinitionFingerprint', N'RequestContextJson', N'WorkflowInputJson', N'StepsJson', N'PendingControlAction', N'PendingControlRequestContextJson');
"""));
        Assert.Equal(0, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkflowRuns'
  AND columns.name IN (N'WorkSystemId', N'UpdatedAt');
"""));
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkflowRuns'
  AND indexes.name = N'IX_WorkableWorkflowRuns_Recovery';
"""));
    }

    [Fact]
    public async Task GeneratedSchemaScriptRunsWhenSessionStartsWithQuotedIdentifierOff()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await using var connection = await this.OpenConnection();
        await Execute(connection, "SET QUOTED_IDENTIFIER OFF;");
        foreach (var batch in WorkableSqlServerSchema.CreateBatches(SchemaName))
        {
            await Execute(connection, batch);
        }

        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkQueueEntries'
  AND indexes.name = N'IX_WorkableWorkQueueEntries_Ready';
"""));
    }

    [Fact]
    public async Task SchemaApplySupportsSchemaNamesContainingSqlLiteralCharacters()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string quotedSchemaName = "workable'quoted";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, quotedSchemaName);
        await WorkableSqlServerSchema.ValidateInstalled(this.ConnectionString, quotedSchemaName);
        await WorkableSqlServerSchema.ValidateWorkflowPersistenceInstalled(this.ConnectionString, quotedSchemaName);
        await WorkableSqlServerSchema.ValidateExecutionDiagnosticsInstalled(this.ConnectionString, quotedSchemaName);
        await WorkableSqlServerSchema.ValidateSchedulingInstalled(this.ConnectionString, quotedSchemaName);
    }

    [Fact]
    public async Task SchemaApplyCreatesCurrentSchemaFromNoWorkableObjects()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string freshSchemaName = "workable_fresh_path";
        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, $"CREATE SCHEMA {WorkableSqlServerSchema.QuoteIdentifier(freshSchemaName)};");
            await Execute(connection, $"""
CREATE TABLE {WorkableSqlServerSchema.QuoteIdentifier(freshSchemaName)}.Unrelated
(
    Id int NOT NULL
);
""");
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, freshSchemaName);
        await WorkableSqlServerSchema.ValidateInstalled(this.ConnectionString, freshSchemaName);
        await WorkableSqlServerSchema.ValidateWorkflowPersistenceInstalled(this.ConnectionString, freshSchemaName);
        await WorkableSqlServerSchema.ValidateExecutionDiagnosticsInstalled(this.ConnectionString, freshSchemaName);
        await WorkableSqlServerSchema.ValidateSchedulingInstalled(this.ConnectionString, freshSchemaName);

        await using var verification = await this.OpenConnection();
        Assert.Equal(4, await Scalar<int>(verification, $"""
SELECT COUNT(*)
FROM {WorkableSqlServerSchema.QuoteIdentifier(freshSchemaName)}.SchemaVersion;
"""));
        Assert.Equal(3, await Scalar<int>(verification, $"""
SELECT Version
FROM {WorkableSqlServerSchema.QuoteIdentifier(freshSchemaName)}.SchemaVersion
WHERE Component = N'Scheduling';
"""));
    }

    [Fact]
    public async Task SchemaApplyAddsFinalSchedulingSchemaToAnExistingWorkableDatabase()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, """
DROP TABLE workable.WorkScheduleOccurrences;
DROP TABLE workable.WorkSchedules;
DROP TABLE workable.WorkScheduleOccurrenceUsage;
DELETE FROM workable.SchemaVersion WHERE Component = N'Scheduling';
""");
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await WorkableSqlServerSchema.ValidateSchedulingInstalled(this.ConnectionString, SchemaName);

        await using var verification = await this.OpenConnection();
        Assert.Equal(3, await Scalar<int>(verification, """
SELECT Version
FROM workable.SchemaVersion
WHERE Component = N'Scheduling';
"""));
        Assert.Equal(0, await Scalar<int>(verification, """
SELECT
    (SELECT COUNT(1) FROM workable.WorkSchedules) +
    (SELECT COUNT(1) FROM workable.WorkScheduleOccurrenceUsage) +
    (SELECT COUNT(1) FROM workable.WorkScheduleOccurrences);
"""));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SchemaApplyUpgradesSchedulingWithoutLosingSchedules(int version)
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var store = new WorkableSqlServerScheduleStore(new WorkableSqlServerPersistenceOptions
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
            PersistenceScope = "schedule-schema-upgrade",
        });
        await store.Initialize(new WorkScheduleStoreInitializationContext("operations"));
        var now = DateTimeOffset.UtcNow;
        var record = CreateSqlScheduleRecord(
            WorkScheduleId.New(),
            "sql.schedule.schema-upgrade",
            WorkScheduleTiming.Once(now + TimeSpan.FromHours(1)),
            now);
        record = record with
        {
            Schedule = record.Schedule with
            {
                WorkSystemName = "operations",
            },
        };
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(record)));

        await using (var connection = await this.OpenConnection())
        {
            if (version == 1)
            {
                await Execute(connection, "DROP INDEX IX_WorkableWorkSchedules_ActiveList ON workable.WorkSchedules;");
            }

            await Execute(connection, """
CREATE INDEX IX_WorkableWorkSchedules_RetainedCreator ON workable.WorkSchedules
    (PersistenceScope, WorkSystemName, CreatedByKey, ScheduleId)
    INCLUDE (PayloadSizeBytes) WITH (DROP_EXISTING = ON);
""");
            var incomplete = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                WorkableSqlServerSchema.ValidateSchedulingInstalled(this.ConnectionString, SchemaName));
            Assert.Contains("IX_WorkableWorkSchedules_RetainedCreator", incomplete.Message);
            await Execute(connection, $"""
UPDATE workable.SchemaVersion
SET Version = {version}
WHERE Component = N'Scheduling';
""");
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await WorkableSqlServerSchema.ValidateSchedulingInstalled(this.ConnectionString, SchemaName);

        await using var verification = await this.OpenConnection();
        Assert.Equal(3, await Scalar<int>(verification, """
SELECT Version
FROM workable.SchemaVersion
WHERE Component = N'Scheduling';
"""));
        Assert.Equal(1, await Scalar<int>(verification, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkSchedules'
  AND indexes.name = N'IX_WorkableWorkSchedules_ActiveList';
"""));
        Assert.NotNull(await store.Get(new("operations", record.Schedule.Id)));
    }

    [Fact]
    public async Task SchemaValidatorsDescribeEveryMissingFeatureOfAnEmptySchema()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string emptySchemaName = "workable_validation_empty";
        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, $"""
IF SCHEMA_ID(N'{emptySchemaName}') IS NULL
    EXEC(N'CREATE SCHEMA {WorkableSqlServerSchema.QuoteIdentifier(emptySchemaName)}');
""");
        }

        var queue = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkableSqlServerSchema.ValidateInstalled(this.ConnectionString, emptySchemaName));
        Assert.Contains($"{emptySchemaName}.WorkEntries", queue.Message, StringComparison.Ordinal);
        Assert.Contains("IX_WorkableWorkQueueEntries_Concurrency", queue.Message, StringComparison.Ordinal);

        var workflow = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkableSqlServerSchema.ValidateWorkflowPersistenceInstalled(this.ConnectionString, emptySchemaName));
        Assert.Contains($"{emptySchemaName}.WorkflowRuns", workflow.Message, StringComparison.Ordinal);
        Assert.Contains("IX_WorkableWorkflowRuns_Recovery", workflow.Message, StringComparison.Ordinal);

        var diagnostics = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkableSqlServerSchema.ValidateExecutionDiagnosticsInstalled(this.ConnectionString, emptySchemaName));
        Assert.Contains($"{emptySchemaName}.WorkIterationDiagnostics", diagnostics.Message, StringComparison.Ordinal);
        Assert.Contains("IX_WorkableWorkDiagnosticCaptureRules_System", diagnostics.Message, StringComparison.Ordinal);

        var scheduling = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkableSqlServerSchema.ValidateSchedulingInstalled(this.ConnectionString, emptySchemaName));
        Assert.Contains($"{emptySchemaName}.WorkSchedules", scheduling.Message, StringComparison.Ordinal);
        Assert.Contains($"{emptySchemaName}.WorkScheduleOccurrenceUsage", scheduling.Message, StringComparison.Ordinal);
        Assert.Contains("IX_WorkableWorkSchedules_ActiveDefinition", scheduling.Message, StringComparison.Ordinal);
        Assert.Contains("IX_WorkableWorkSchedules_ActiveList", scheduling.Message, StringComparison.Ordinal);
        Assert.Contains("IX_WorkableWorkScheduleOccurrences_Retention", scheduling.Message, StringComparison.Ordinal);
        Assert.Contains("IX_WorkableWorkScheduleOccurrences_Expiration", scheduling.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SchemaScalarRejectsMissingRowsAndDatabaseNullValues()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await using var connection = await this.OpenConnection();
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InvokeSchemaScalar<int>(connection, "SELECT 1 WHERE 1 = 0;"));
        var databaseNull = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InvokeSchemaScalar<int>(connection, "SELECT CAST(NULL AS int);"));

        Assert.Equal("Expected SQL scalar query to return a value.", missing.Message);
        Assert.Equal("Expected SQL scalar query to return a value.", databaseNull.Message);
    }

    [Fact]
    public async Task ConcurrentFreshSchemaApplySerializesCreation()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string concurrentSchemaName = "workable_concurrent_fresh";
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            WorkableSqlServerSchema.Apply(this.ConnectionString, concurrentSchemaName)));

        await WorkableSqlServerSchema.ValidateInstalled(this.ConnectionString, concurrentSchemaName);
        await WorkableSqlServerSchema.ValidateWorkflowPersistenceInstalled(this.ConnectionString, concurrentSchemaName);
        await WorkableSqlServerSchema.ValidateExecutionDiagnosticsInstalled(this.ConnectionString, concurrentSchemaName);
        await WorkableSqlServerSchema.ValidateSchedulingInstalled(this.ConnectionString, concurrentSchemaName);
    }

    [Fact]
    public void GeneratedSchemaScriptDoesNotRewriteApplicationData()
    {
        var script = WorkableSqlServerSchema.GenerateScript(SchemaName);
        var applicationDataDml = new Regex(
            @"(?im)^\s*(?:UPDATE|INSERT\s+INTO|DELETE\s+FROM|MERGE)\s+(?<target>[^\s;]+)",
            RegexOptions.CultureInvariant);

        var dmlTargets = applicationDataDml.Matches(script)
            .Select(match => match.Groups["target"].Value)
            .ToArray();
        Assert.NotEmpty(dmlTargets);
        Assert.All(dmlTargets, target => Assert.Equal("[workable].[SchemaVersion]", target));
    }

    [Fact]
    public async Task SchemaApplyUpgradesExecutionDiagnosticMetadata()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, """
ALTER TABLE workable.WorkIterationDiagnostics
DROP CONSTRAINT DF_WorkableWorkIterationDiagnostics_ProfileDropped;
ALTER TABLE workable.WorkIterationDiagnostics
DROP COLUMN SqlClientProfilingAvailable, HttpClientProfilingAvailable, ProfileDropped;
DROP INDEX IX_WorkableWorkIterationDiagnostics_RecentWork
ON workable.WorkIterationDiagnostics;
CREATE INDEX IX_WorkableWorkIterationDiagnostics_RecentWork
ON workable.WorkIterationDiagnostics
    (PersistenceScope, WorkSystemName, DefinitionName, CompletedAt DESC, DiagnosticId);
UPDATE workable.SchemaVersion
SET Version = 6
WHERE Component = N'ExecutionDiagnostics';
""");
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await WorkableSqlServerSchema.ValidateExecutionDiagnosticsInstalled(this.ConnectionString, SchemaName);

        await using var verification = await this.OpenConnection();
        Assert.Equal(3, await Scalar<int>(verification, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkIterationDiagnostics'
  AND columns.name IN (N'SqlClientProfilingAvailable', N'HttpClientProfilingAvailable', N'ProfileDropped');
"""));
        Assert.Equal(2, await Scalar<int>(verification, """
SELECT COUNT(*)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkIterationDiagnostics'
  AND indexes.name IN
  (
      N'IX_WorkableWorkIterationDiagnostics_ExpirationByScope',
      N'IX_WorkableWorkIterationDiagnostics_IncompleteByScope'
  );
"""));
        Assert.Equal("WorkSystemName", await Scalar<string>(verification, """
SELECT columns.name
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
INNER JOIN sys.index_columns index_columns
    ON index_columns.object_id = indexes.object_id
   AND index_columns.index_id = indexes.index_id
   AND index_columns.key_ordinal = 1
INNER JOIN sys.columns columns
    ON columns.object_id = index_columns.object_id
   AND columns.column_id = index_columns.column_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkIterationDiagnostics'
  AND indexes.name = N'IX_WorkableWorkIterationDiagnostics_RecentWork';
"""));
        Assert.Equal(1438, await Scalar<int>(verification, """
SELECT SUM(columns.max_length)
FROM sys.indexes indexes
INNER JOIN sys.tables tables ON tables.object_id = indexes.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
INNER JOIN sys.index_columns index_columns
    ON index_columns.object_id = indexes.object_id
   AND index_columns.index_id = indexes.index_id
   AND index_columns.key_ordinal > 0
INNER JOIN sys.columns columns
    ON columns.object_id = index_columns.object_id
   AND columns.column_id = index_columns.column_id
WHERE schemas.name = N'workable'
  AND tables.name = N'WorkIterationDiagnostics'
  AND indexes.name = N'IX_WorkableWorkIterationDiagnostics_RecentWork';
"""));
        Assert.Equal(7, await Scalar<int>(verification, """
SELECT Version
FROM workable.SchemaVersion
WHERE Component = N'ExecutionDiagnostics';
"""));
    }

    [Fact]
    public async Task SchemaApplyUsesTheQueueVersionForTheCollapsedVersionFourUpgrade()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, """
DROP INDEX IX_WorkableWorkQueueEntries_Failed ON workable.WorkQueueEntries;
DROP INDEX IX_WorkableWorkQueueEntries_Ready ON workable.WorkQueueEntries;
DROP INDEX IX_WorkableWorkQueueEntries_PersistentConcurrencyReady ON workable.WorkQueueEntries;
ALTER TABLE workable.WorkEntries DROP COLUMN WorkflowProvenanceJson, FailedAt, FailureMessagesJson;
ALTER TABLE workable.WorkQueueEntries
    DROP CONSTRAINT DF_WorkableWorkQueueEntries_Disposition;
ALTER TABLE workable.WorkQueueEntries DROP COLUMN Disposition;
ALTER TABLE workable.WorkEntries ADD
    IsDurableQueued bit NOT NULL CONSTRAINT DF_WorkableWorkEntries_IsDurableQueued DEFAULT (0),
    HasPersistentConcurrency bit NOT NULL CONSTRAINT DF_WorkableWorkEntries_HasPersistentConcurrency DEFAULT (0),
    ConcurrencyType nvarchar(256) NULL,
    ConcurrencyValue nvarchar(450) NULL,
    ClaimedBy nvarchar(450) NULL,
    ClaimedAt datetimeoffset NULL,
    LeaseId nvarchar(64) NULL,
    LeaseExpiresAt datetimeoffset NULL,
    ConcurrencyBucket nvarchar(32) NULL;
EXEC(N'CREATE INDEX IX_WorkableWorkEntries_Ready
    ON workable.WorkEntries (WorkSystemName, LeaseExpiresAt, CreatedAt, WorkerId)
    WHERE IsDurableQueued = 1;');
EXEC(N'CREATE INDEX IX_WorkableWorkEntries_PersistentConcurrencyReady
    ON workable.WorkEntries (WorkSystemName, LeaseExpiresAt, CreatedAt, WorkerId)
    WHERE IsDurableQueued = 1 AND HasPersistentConcurrency = 1;');
EXEC(N'CREATE INDEX IX_WorkableWorkEntries_Concurrency
    ON workable.WorkEntries
        (WorkSystemName, DefinitionName, ConcurrencyBucket, LeaseExpiresAt, SubjectType, SubjectValue, ConcurrencyType, ConcurrencyValue)
    WHERE ConcurrencyBucket IS NOT NULL;');
ALTER TABLE workable.WorkQueueEntries ADD ClaimedBy nvarchar(450) NULL, ClaimedAt datetimeoffset NULL;
ALTER TABLE workable.WorkflowRuns ADD UpdatedAt datetimeoffset NULL;
UPDATE workable.SchemaVersion
SET Version = 3
WHERE Component = N'QueueDurability';
""");
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await WorkableSqlServerSchema.ValidateInstalled(this.ConnectionString, SchemaName);

        await using var verification = await this.OpenConnection();
        Assert.Equal(6, await Scalar<int>(verification, """
SELECT Version
FROM workable.SchemaVersion
WHERE Component = N'QueueDurability';
"""));
        Assert.Equal(0, await Scalar<int>(verification, """
SELECT COUNT(*)
FROM sys.columns columns
INNER JOIN sys.tables tables ON tables.object_id = columns.object_id
INNER JOIN sys.schemas schemas ON schemas.schema_id = tables.schema_id
WHERE schemas.name = N'workable'
  AND
  (
      tables.name = N'WorkEntries'
      AND columns.name IN
      (
          N'IsDurableQueued', N'HasPersistentConcurrency', N'ConcurrencyType', N'ConcurrencyValue',
          N'ClaimedBy', N'ClaimedAt', N'LeaseId', N'LeaseExpiresAt', N'ConcurrencyBucket'
      )
      OR tables.name = N'WorkQueueEntries' AND columns.name IN (N'ClaimedBy', N'ClaimedAt')
      OR tables.name = N'WorkflowRuns' AND columns.name = N'UpdatedAt'
  );
"""));
    }

    [Fact]
    public async Task SchemaApplyDoesNotRewriteCurrentVersionMetadata()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var connection = await this.OpenConnection();
        var before = await Scalar<DateTimeOffset>(connection, """
SELECT UpdatedAt
FROM workable.SchemaVersion
WHERE Component = N'QueueDurability';
""");

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);

        var after = await Scalar<DateTimeOffset>(connection, """
SELECT UpdatedAt
FROM workable.SchemaVersion
WHERE Component = N'QueueDurability';
""");
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task SchemaApplyRunsEveryRequiredMigrationAndPreservesForwardComponents()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var connection = await this.OpenConnection();
        await Execute(connection, """
UPDATE workable.SchemaVersion
SET Version = CASE Component
    WHEN N'QueueDurability' THEN 3
    WHEN N'WorkflowPersistence' THEN 6
    WHEN N'ExecutionDiagnostics' THEN 6
END,
UpdatedAt = '2000-01-01T00:00:00+00:00'
WHERE Component IN (N'QueueDurability', N'WorkflowPersistence', N'ExecutionDiagnostics');
""");

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);

        Assert.Equal(6, await Scalar<int>(connection, """
SELECT Version FROM workable.SchemaVersion WHERE Component = N'QueueDurability';
"""));
        Assert.Equal(6, await Scalar<int>(connection, """
SELECT Version FROM workable.SchemaVersion WHERE Component = N'WorkflowPersistence';
"""));
        Assert.Equal(7, await Scalar<int>(connection, """
SELECT Version FROM workable.SchemaVersion WHERE Component = N'ExecutionDiagnostics';
"""));
        Assert.Equal(
            DateTimeOffset.Parse("2000-01-01T00:00:00+00:00"),
            await Scalar<DateTimeOffset>(connection, """
SELECT UpdatedAt FROM workable.SchemaVersion WHERE Component = N'WorkflowPersistence';
"""));
    }

    [Fact]
    public async Task SchemaApplyRejectsUnsupportedVersionBeforeApplyingSupportedMigrations()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var connection = await this.OpenConnection();
        await Execute(connection, """
UPDATE workable.SchemaVersion
SET Version = CASE Component
    WHEN N'QueueDurability' THEN 3
    WHEN N'WorkflowPersistence' THEN 3
    ELSE Version
END
WHERE Component IN (N'QueueDurability', N'WorkflowPersistence');
""");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName));

        Assert.Contains("WorkflowPersistence", exception.Message);
        Assert.Contains("no ordered migration", exception.Message);
        Assert.Equal(3, await Scalar<int>(connection, """
SELECT Version FROM workable.SchemaVersion WHERE Component = N'QueueDurability';
"""));
    }

    [Fact]
    public async Task SchemaApplyRejectsVersionedSchemaWithMissingComponentVersion()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var connection = await this.OpenConnection();
        await Execute(connection, """
DELETE FROM workable.SchemaVersion
WHERE Component = N'WorkflowPersistence';
""");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName));

        Assert.Contains("no 'WorkflowPersistence' version row", exception.Message);
        Assert.Equal(3, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.SchemaVersion;"));
    }

    [Fact]
    public async Task AutoDeploySchemaCanBeDisabledWhenSchemaAlreadyExists()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);

        var system = this.CreateSystem(
            "sql-schema-preinstalled",
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration.QueueDurably().DoNotStart(),
            autoDeploySchema: false);

        await system.Start();
        await system.Stop();
    }

    [Fact]
    public async Task AutoDeploySchemaDisabledFailsStartupWhenSchemaIsMissing()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var system = this.CreateSystem(
            "sql-schema-missing",
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration.QueueDurably().DoNotStart(),
            autoDeploySchema: false);

        var exception = await Assert.ThrowsAsync<WorkableSqlServerSchemaDeploymentException>(() => system.Start());

        Assert.Contains("could not validate schema", exception.Message);
        Assert.IsType<InvalidOperationException>(exception.InnerException);
    }

    [Fact]
    public async Task AutoDeploySchemaRejectsExistingWorkableTablesWithoutVersionMetadata()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await using var connection = await this.OpenConnection();
        await Execute(connection, "CREATE SCHEMA workable;");
        await Execute(connection, """
CREATE TABLE workable.WorkEntries
(
    WorkerId uniqueidentifier NOT NULL CONSTRAINT PK_WorkableWorkEntries PRIMARY KEY,
    WorkSystemName nvarchar(256) NOT NULL,
    DefinitionName nvarchar(450) NOT NULL
);
""");

        var system = this.CreateSystem(
            "sql-schema-incomplete",
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration.QueueDurably().DoNotStart());

        var exception = await Assert.ThrowsAsync<WorkableSqlServerSchemaDeploymentException>(() => system.Start());

        Assert.Contains("could not deploy schema", exception.Message);
        var validation = Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.Contains("no schema version metadata", validation.Message);
    }

    [Fact]
    public async Task DurableWorkflowCanStartAndCompleteWithSqlServerPersistence()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.dispatch"),
                    (_, _, _) => Task.FromResult(WorkExecutionResult.Success()));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        "workflow.durable.dispatch",
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow.DispatchWork("dispatch", WorkDefinition.Create("sample.dispatch")));
            })
            .BuildServiceProvider();
        var registry = provider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(registry.TryGet("workflow-tests", out var namedSystem));
        var system = namedSystem!;
        await system.Start();

        var handle = await StartWorkflow(system, "workflow.durable.dispatch");
        var completion = await WaitForWorkflowCompletion(handle);

        Assert.True(IsWorkflowAccepted(handle));
        Assert.Equal(WorkflowRunStatus.Completed.ToString(), WorkflowCompletionStatus(completion));

        await using var connection = await this.OpenConnection();
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkflowRuns;
"""));
        await TestEventually.Until(
            async () => await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkEntries;
""") == 0,
            "Expected durable workflow child work entries to be cleaned up.");
        await system.Stop();
    }

    [Fact]
    public async Task DurableWorkflowCanceledByShutdownRecoversAfterRestart()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workflowName = "workflow.durable.parallel.recover";
        var alphaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var firstProvider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.alpha"),
                    async (_, _, cancellationToken) =>
                    {
                        alphaStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return WorkExecutionResult.Success();
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWork(
                    WorkDefinition.Create("sample.beta"),
                    async (_, _, cancellationToken) =>
                    {
                        betaStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return WorkExecutionResult.Success();
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        workflowName,
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow
                        .RunParallel("dispatch", parallel => parallel
                            .DispatchWork("alpha", WorkDefinition.Create("sample.alpha"))
                            .DispatchWork("beta", WorkDefinition.Create("sample.beta")))
                        .Join("join"));
            })
            .BuildServiceProvider();
        var firstRegistry = firstProvider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(firstRegistry.TryGet("workflow-tests", out var firstNamedSystem));
        var firstSystem = firstNamedSystem!;
        await firstSystem.Start();

        var handle = await StartWorkflow(firstSystem, workflowName);
        var runId = RequiredWorkflowRunId(handle);
        await WaitWithTimeout(alphaStarted.Task);
        await WaitWithTimeout(betaStarted.Task);

        await using (var beforeStop = await this.OpenConnection())
        {
            await TestEventually.Until(
                async () => await Scalar<int>(beforeStop, """
SELECT COUNT(*)
FROM workable.WorkflowRuns;
""") == 1,
                "Expected the durable workflow run to be persisted before shutdown.");
            await TestEventually.Until(
                async () => await Scalar<int>(beforeStop, """
SELECT COUNT(*)
FROM workable.WorkEntries
WHERE WorkSystemName = N'workflow-tests'
  AND DefinitionName IN (N'sample.alpha', N'sample.beta');
""") == 2,
                "Expected both durable child workers to be persisted before shutdown.");
        }

        await StopWithTimeout(firstSystem);
        var canceled = await WaitForWorkflowCompletion(handle);
        Assert.Equal(WorkflowRunStatus.Canceled.ToString(), WorkflowCompletionStatus(canceled));
        await using (var afterStop = await this.OpenConnection())
        {
            Assert.Equal(1, await Scalar<int>(afterStop, $"""
SELECT COUNT(*)
FROM workable.WorkflowRuns
WHERE RunId = '{runId.Value:D}';
"""));
        }

        await using (var expired = await this.OpenConnection())
        {
            await Execute(expired, """
UPDATE workable.WorkQueueEntries
SET LeaseExpiresAt = DATEADD(second, -1, SYSDATETIMEOFFSET())
WHERE WorkSystemName = N'workflow-tests'
  AND DefinitionName IN (N'sample.alpha', N'sample.beta');
""");
        }

        var resumedChildren = 0;
        var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var secondProvider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.alpha"),
                    (_, _, _) =>
                    {
                        if (Interlocked.Increment(ref resumedChildren) == 2)
                        {
                            replayed.TrySetResult();
                        }

                        return Task.FromResult(WorkExecutionResult.Success());
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWork(
                    WorkDefinition.Create("sample.beta"),
                    (_, _, _) =>
                    {
                        if (Interlocked.Increment(ref resumedChildren) == 2)
                        {
                            replayed.TrySetResult();
                        }

                        return Task.FromResult(WorkExecutionResult.Success());
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        workflowName,
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow
                        .RunParallel("dispatch", parallel => parallel
                            .DispatchWork("alpha", WorkDefinition.Create("sample.alpha"))
                            .DispatchWork("beta", WorkDefinition.Create("sample.beta")))
                        .Join("join"));
            })
            .BuildServiceProvider();
        var secondRegistry = secondProvider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(secondRegistry.TryGet("workflow-tests", out var secondNamedSystem));
        var secondSystem = secondNamedSystem!;
        await secondSystem.Start();
        await WaitWithTimeout(replayed.Task);

        await TestEventually.Until(
            () => WorkflowStatus(secondSystem, runId) == WorkflowRunStatus.Completed.ToString(),
            "Expected the durable workflow to recover and complete after restart.",
            timeout: TimeSpan.FromSeconds(15));

        await using (var verification = await this.OpenConnection())
        {
            await TestEventually.Until(
                async () => await Scalar<int>(verification, """
SELECT COUNT(*)
FROM workable.WorkflowRuns;
""") == 1,
                "Expected the recovered durable workflow run to remain persisted while its final child workers are still retained.");
            await TestEventually.Until(
                async () => await Scalar<int>(verification, """
SELECT COUNT(*)
FROM workable.WorkEntries
WHERE WorkSystemName = N'workflow-tests';
""") == 0,
                "Expected recovered durable workflow child workers to be cleaned up after completion.");
        }

        await StopWithTimeout(secondSystem);
        Assert.Equal(2, Volatile.Read(ref resumedChildren));
    }

    [Fact]
    public async Task DurableWorkflowPauseRequestPersistsWhileOutstandingChildRuns()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workflowName = "workflow.durable.stop.persist.sql";
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastRuns = 0;
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.stop.slow"),
                    async (_, _, cancellationToken) =>
                    {
                        slowStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return WorkExecutionResult.Success();
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWork(
                    WorkDefinition.Create("sample.stop.fast"),
                    (_, _, _) =>
                    {
                        Interlocked.Increment(ref fastRuns);
                        return Task.FromResult(WorkExecutionResult.Success());
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        workflowName,
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow
                        .DispatchWork("slow", WorkDefinition.Create("sample.stop.slow"))
                        .Join("join")
                        .DispatchWork("fast", WorkDefinition.Create("sample.stop.fast")));
            })
            .BuildServiceProvider();
        var registry = provider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(registry.TryGet("workflow-tests", out var namedSystem));
        var system = namedSystem!;
        await system.Start();

        var handle = await StartWorkflow(system, workflowName);
        var runId = RequiredWorkflowRunId(handle);
        await WaitWithTimeout(slowStarted.Task);

        var pause = await ExecuteWorkflowAction(system, runId, "Pause");
        Assert.True(WorkflowActionAccepted(pause));

        await using (var connection = await this.OpenConnection())
        {
            await TestEventually.Until(
                async () =>
                {
                    var pendingAction = await Scalar<string?>(
                        connection,
                        """
SELECT TOP (1) PendingControlAction
FROM workable.WorkflowRuns
WHERE RunId = @RunId;
""",
                        new SqlParameter("@RunId", runId.Value));
                    if (string.Equals(pendingAction, "Pause", StringComparison.Ordinal))
                    {
                        return true;
                    }

                    var status = await Scalar<string?>(
                        connection,
                        """
SELECT TOP (1) Status
FROM workable.WorkflowRuns
WHERE RunId = @RunId;
""",
                        new SqlParameter("@RunId", runId.Value));
                    return string.Equals(status, nameof(WorkflowRunStatus.Paused), StringComparison.Ordinal);
                },
                "Expected the durable workflow pause request to be persisted or applied while the outstanding child is still running.",
                timeout: TimeSpan.FromSeconds(10));
        }

        await system.Stop();
        var canceled = await WaitForWorkflowCompletion(handle);
        Assert.Equal(WorkflowRunStatus.Canceled.ToString(), WorkflowCompletionStatus(canceled));
        Assert.Equal(0, Volatile.Read(ref fastRuns));
    }

    [Fact]
    public async Task DurableWorkflowRecoveryOnlyReplaysIncompleteParallelChildren()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workflowName = "workflow.durable.parallel.partial-recover";
        await using var firstProvider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.alpha"),
                    (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWork(
                    WorkDefinition.Create("sample.beta"),
                    async (_, _, cancellationToken) =>
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return WorkExecutionResult.Success();
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        workflowName,
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow
                        .RunParallel("dispatch", parallel => parallel
                            .DispatchWork("alpha", WorkDefinition.Create("sample.alpha"))
                            .DispatchWork("beta", WorkDefinition.Create("sample.beta")))
                        .Join("join"));
            })
            .BuildServiceProvider();
        var firstRegistry = firstProvider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(firstRegistry.TryGet("workflow-tests", out var firstNamedSystem));
        var firstSystem = firstNamedSystem!;
        await firstSystem.Start();

        var handle = await StartWorkflow(firstSystem, workflowName);
        var runId = RequiredWorkflowRunId(handle);
        await TestEventually.Until(
            () => WorkflowStepWorkerIds(firstSystem, runId, "join").Count == 1,
            "Expected the durable join step to retain only the unfinished child before shutdown.",
            timeout: TimeSpan.FromSeconds(15));

        var remainingWorkerId = WorkflowStepWorkerIds(firstSystem, runId, "join").Single();
        await StopWithTimeout(firstSystem);
        var canceled = await WaitForWorkflowCompletion(handle);
        Assert.Equal(WorkflowRunStatus.Canceled.ToString(), WorkflowCompletionStatus(canceled));
        await using (var afterStop = await this.OpenConnection())
        {
            Assert.Equal(1, await Scalar<int>(afterStop, $"""
SELECT COUNT(*)
FROM workable.WorkflowRuns
WHERE RunId = '{runId.Value:D}';
"""));
        }

        await using (var expired = await this.OpenConnection())
        {
            await Execute(expired, $"""
UPDATE workable.WorkQueueEntries
SET LeaseExpiresAt = DATEADD(second, -1, SYSDATETIMEOFFSET())
WHERE WorkerId = '{remainingWorkerId.Value:D}';
""");
        }

        var replayedAlpha = 0;
        var replayedBeta = 0;
        await using var secondProvider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.alpha"),
                    (_, _, _) =>
                    {
                        Interlocked.Increment(ref replayedAlpha);
                        return Task.FromResult(WorkExecutionResult.Success());
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWork(
                    WorkDefinition.Create("sample.beta"),
                    (_, _, _) =>
                    {
                        Interlocked.Increment(ref replayedBeta);
                        return Task.FromResult(WorkExecutionResult.Success());
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        workflowName,
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow
                        .RunParallel("dispatch", parallel => parallel
                            .DispatchWork("alpha", WorkDefinition.Create("sample.alpha"))
                            .DispatchWork("beta", WorkDefinition.Create("sample.beta")))
                        .Join("join"));
            })
            .BuildServiceProvider();
        var secondRegistry = secondProvider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(secondRegistry.TryGet("workflow-tests", out var secondNamedSystem));
        var secondSystem = secondNamedSystem!;
        await secondSystem.Start();

        await TestEventually.Until(
            () => WorkflowStatus(secondSystem, runId) == WorkflowRunStatus.Completed.ToString(),
            "Expected the durable workflow to recover and complete after replaying only the unfinished child.",
            timeout: TimeSpan.FromSeconds(15));

        await StopWithTimeout(secondSystem);
        Assert.NotEqual(Guid.Empty, remainingWorkerId.Value);
        Assert.Equal(0, Volatile.Read(ref replayedAlpha));
        Assert.Equal(1, Volatile.Read(ref replayedBeta));
    }

    [Fact]
    public async Task WorkflowRunViewShowsRecoveredSqlDurableWorkflowState()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workflowName = "workflow.durable.parallel.status-recover";
        await using var firstProvider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.alpha"),
                    (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWork(
                    WorkDefinition.Create("sample.beta"),
                    async (_, _, cancellationToken) =>
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return WorkExecutionResult.Success();
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        workflowName,
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow
                        .RunParallel("dispatch", parallel => parallel
                            .DispatchWork("alpha", WorkDefinition.Create("sample.alpha"))
                            .DispatchWork("beta", WorkDefinition.Create("sample.beta")))
                        .Join("join"));
            })
            .BuildServiceProvider();
        var firstRegistry = firstProvider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(firstRegistry.TryGet("workflow-tests", out var firstNamedSystem));
        var firstSystem = firstNamedSystem!;
        await firstSystem.Start();

        var handle = await StartWorkflow(firstSystem, workflowName);
        var runId = RequiredWorkflowRunId(handle);
        await TestEventually.Until(
            () => WorkflowStepWorkerIds(firstSystem, runId, "join").Count == 1,
            "Expected the durable join step to retain only the unfinished child before shutdown.",
            timeout: TimeSpan.FromSeconds(15));

        var remainingWorkerId = WorkflowStepWorkerIds(firstSystem, runId, "join").Single();
        await StopWithTimeout(firstSystem);
        await WaitForWorkflowCompletion(handle);

        await using (var expired = await this.OpenConnection())
        {
            await Execute(expired, $"""
UPDATE workable.WorkQueueEntries
SET LeaseExpiresAt = DATEADD(second, -1, SYSDATETIMEOFFSET())
WHERE WorkerId = '{remainingWorkerId.Value:D}';
""");
        }

        var resumedBetaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedBetaRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var secondProvider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.alpha"),
                    (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWork(
                    WorkDefinition.Create("sample.beta"),
                    async (_, _, cancellationToken) =>
                    {
                        resumedBetaStarted.TrySetResult();
                        await resumedBetaRelease.Task.WaitAsync(cancellationToken);
                        return WorkExecutionResult.Success();
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        workflowName,
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow
                        .RunParallel("dispatch", parallel => parallel
                            .DispatchWork("alpha", WorkDefinition.Create("sample.alpha"))
                            .DispatchWork("beta", WorkDefinition.Create("sample.beta")))
                        .Join("join"));
            })
            .BuildServiceProvider();
        var secondRegistry = secondProvider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(secondRegistry.TryGet("workflow-tests", out var secondNamedSystem));
        var secondSystem = secondNamedSystem!;
        await secondSystem.Start();
        await resumedBetaStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var detail = await new WorkflowRunViewAdapter().Run(
            secondSystem,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            runId);

        resumedBetaRelease.TrySetResult();
        try
        {
            await TestEventually.Until(
                () => WorkflowStatus(secondSystem, runId) == WorkflowRunStatus.Completed.ToString(),
                "Expected the recovered durable workflow to complete after inspection.",
                timeout: TimeSpan.FromSeconds(15));
        }
        catch (Xunit.Sdk.XunitException)
        {
            try
            {
                const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
                var runtime = secondSystem.GetType().GetProperty("WorkflowRuntime", PrivateInstance)?.GetValue(secondSystem);
                var runs = runtime?.GetType().GetField("runs", PrivateInstance)?.GetValue(runtime) as System.Collections.IDictionary;
                var run = runs?[runId];
                var completion = run?.GetType().GetMethod("WaitForCompletion")?.Invoke(run, null) as Task;
                this.output.WriteLine($"Recovered workflow {runId} completion task: {completion?.Status.ToString() ?? "unavailable"}");
                if (completion?.Exception is { } completionError)
                {
                    this.output.WriteLine(completionError.ToString());
                }

                var snapshot = WorkflowSnapshot(secondSystem, runId);
                this.output.WriteLine($"Workflow and step states: {JsonSerializer.Serialize(snapshot, DurableJsonOptions)}");
                using var diagnosticTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var session = await secondSystem.CreateSession(
                    WorkRequestContext.Create(WorkInvocationChannel.InProcess),
                    diagnosticTimeout.Token);
                var beta = await session.Query.Worker(remainingWorkerId, diagnosticTimeout.Token);
                this.output.WriteLine($"Recovered worker {remainingWorkerId}: {beta?.State.ToString() ?? "unavailable"}");
            }
            catch (Exception diagnosticError)
            {
                this.output.WriteLine($"Unable to collect recovered workflow diagnostics: {diagnosticError.Message}");
            }

            throw;
        }

        await StopWithTimeout(secondSystem);

        Assert.NotNull(detail);
        Assert.Equal("dispatch", detail!.CurrentStepName);
        Assert.Equal(1, detail.OutstandingChildren.Active);
        Assert.Equal(0, detail.OutstandingChildren.Unavailable);
        Assert.Equal(2, Assert.Single(detail.Steps, step => step.Name == "dispatch").Children.Total);
        Assert.Equal(1, Assert.Single(detail.Steps, step => step.Name == "join").Children.Total);
    }

    [Fact]
    public async Task WorkflowRunsRoundTripThroughTheSqlPersistenceStore()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var run = CreateWorkflowRun("workflow-tests", "workflow.sql.roundtrip");

        await store.UpsertWorkflowRun(run);
        var loaded = new List<WorkflowRunPersistenceRecord>();
        await foreach (var item in store.ListWorkflowRuns(
            new WorkflowPersistenceReadRequest("workflow-tests")))
        {
            loaded.Add(item);
        }

        await store.DeleteWorkflowRun(new WorkflowPersistenceDeleteRequest(run.RunId));

        Assert.Single(loaded);
        Assert.Equal(run.RunId, loaded[0].RunId);
        Assert.Equal(run.DefinitionName, loaded[0].DefinitionName);
        Assert.Equal(run.DefinitionFingerprint, loaded[0].DefinitionFingerprint);
        Assert.Equal(run.PendingControlAction, loaded[0].PendingControlAction);
        Assert.Equal(run.PendingControlRequestContext, loaded[0].PendingControlRequestContext);
        Assert.Equal(run.Input?.Json, loaded[0].Input?.Json);
        Assert.Equal(run.RequestContext.Actor.Id, loaded[0].RequestContext.Actor.Id);
        Assert.Equal(run.Steps.Single().WorkerIds, loaded[0].Steps.Single().WorkerIds);
        Assert.Equal(run.ChildReceipts.Single().WorkerId, loaded[0].ChildReceipts.Single().WorkerId);
        Assert.Equal(run.ChildReceipts.Single().StepName, loaded[0].ChildReceipts.Single().StepName);
        Assert.Equal(run.ChildReceipts.Single().DefinitionName, loaded[0].ChildReceipts.Single().DefinitionName);
        Assert.Equal(run.ChildReceipts.Single().CompletionStatus, loaded[0].ChildReceipts.Single().CompletionStatus);

        await using var connection = await this.OpenConnection();
        Assert.Equal(0, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkflowRuns;
"""));
    }

    [Fact]
    public async Task WorkflowRunReaderRestoresLegacyNullOptionalValues()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var runId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        const string persistenceScope = "workflow-null-coverage";
        await using (var connection = await this.OpenConnection())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
DELETE FROM workable.WorkflowRuns WHERE PersistenceScope = @PersistenceScope;

INSERT INTO workable.WorkflowRuns
(
    RunId, PersistenceScope, WorkSystemName, DefinitionId, DefinitionRevision, DefinitionName,
    DefinitionFingerprint, RequestContextJson, WorkflowInputJson, Status, StepsJson, MessagesJson,
    ChildReceiptsJson, PendingControlAction, PendingControlRequestContextJson, CreatedAt, StartedAt, CompletedAt
)
VALUES
(
    @RunId, @PersistenceScope, NULL, @DefinitionId, 1, N'workflow.legacy.nulls',
    N'legacy-fingerprint', @RequestContextJson, NULL, N'Running', N'null', N'null',
    N'null', NULL, NULL, @CreatedAt, NULL, NULL
);
""";
            command.Parameters.AddWithValue("@RunId", runId);
            command.Parameters.AddWithValue("@PersistenceScope", persistenceScope);
            command.Parameters.AddWithValue("@DefinitionId", definitionId);
            command.Parameters.AddWithValue(
                "@RequestContextJson",
                JsonSerializer.Serialize(
                    WorkOrigin.Create(WorkInvocationChannel.InProcess),
                    DurableJsonOptions));
            command.Parameters.AddWithValue("@CreatedAt", DateTimeOffset.UtcNow);
            await command.ExecuteNonQueryAsync();
        }

        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var loaded = new List<WorkflowRunPersistenceRecord>();
        await foreach (var item in store.ListWorkflowRuns(new WorkflowPersistenceReadRequest(persistenceScope)))
        {
            loaded.Add(item);
        }

        var restored = Assert.Single(loaded);
        Assert.Null(restored.WorkSystemName);
        Assert.Null(restored.Input);
        Assert.Null(restored.StartedAt);
        Assert.Null(restored.CompletedAt);
        Assert.Empty(restored.Steps);
        Assert.Empty(restored.Messages);
        Assert.Empty(restored.ChildReceipts);
        Assert.Null(restored.PendingControlAction);
        Assert.Null(restored.PendingControlRequestContext);
        Assert.Equal(WorkInvocationChannel.InProcess, restored.RequestContext.Origin.Channel);

        await store.DeleteWorkflowRun(new WorkflowPersistenceDeleteRequest(new WorkflowRunId(runId)));
    }

    [Fact]
    public async Task WorkflowTransactionCommitsWorkflowRunsAndDurableWorkersAtomically()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var run = CreateWorkflowRun("workflow-tests", "workflow.sql.transaction.commit");
        var workerId = WorkerId.New();

        await using (var transaction = await store.BeginWorkflowTransaction(
            new WorkflowPersistenceTransactionRequest("workflow-tests")))
        {
            await store.UpsertWorkflowRun(run, transaction);
            await store.Enqueue(CreateDurableEnqueueRequest(
                WorkSystemId.New(),
                "workflow-tests",
                workerId,
                "sample.dispatch",
                "workflow-transaction-commit",
                transaction));

            await transaction.Commit();
        }

        await using var connection = await this.OpenConnection();
        Assert.Equal(1, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkflowRuns;
"""));
        Assert.Equal(1, await CountRowsForSubject(connection, "workflow-transaction-commit"));

        await using (var transaction = await store.BeginWorkflowTransaction(
            new WorkflowPersistenceTransactionRequest("workflow-tests")))
        {
            await store.DeleteWorkflowRun(
                new WorkflowPersistenceDeleteRequest(run.RunId),
                transaction);
            await transaction.Commit();
        }

        Assert.Equal(0, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkflowRuns;
"""));
    }

    [Fact]
    public async Task WorkflowWritesUseOneRoundTripAndHonorChangedTransactionSettings()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var store = new WorkableSqlServerQueueDurabilityStore(new() { ConnectionString = this.ConnectionString });
        const string system = "workflow-options";
        var run = CreateWorkflowRun(system, "workflow.sql.options");
        await using var transaction = Assert.IsType<WorkableSqlServerWorkflowPersistenceTransaction>(
            await store.BeginWorkflowTransaction(new(system)));
        var connection = Assert.IsType<SqlConnection>(transaction.Connection);
        connection.StatisticsEnabled = true;

        await CheckWrite(() => store.UpsertWorkflowRun(run, transaction));
        await CheckWrite(() => store.Enqueue(CreateDurableEnqueueRequest(
            WorkSystemId.New(), system, WorkerId.New(), "sample.dispatch", "single-trip", transaction)));
        await CheckWrite(() => store.DeleteWorkflowRun(new(run.RunId), transaction));
        await transaction.Commit();

        await using var verification = await this.OpenConnection();
        Assert.Equal(1, await CountRowsForSubject(verification, "single-trip"));
        Assert.Equal(0, await Scalar<int>(verification, "SELECT COUNT(*) FROM workable.WorkflowRuns"));

        async Task CheckWrite(Func<Task> write)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = (SqlTransaction)transaction.Transaction;
            command.CommandText = "SET QUOTED_IDENTIFIER OFF; SET ARITHABORT OFF; SET NUMERIC_ROUNDABORT ON;";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "SELECT @@OPTIONS";
            var original = await command.ExecuteScalarAsync();
            connection.ResetStatistics();
            await write();
            Assert.Equal(1L, connection.RetrieveStatistics()["ServerRoundtrips"]);
            Assert.Equal(original, await command.ExecuteScalarAsync());
        }
    }

    [Fact]
    public async Task BatchChecksDurableWorkerExistence()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var systemId = WorkSystemId.New();
        var alpha = WorkerId.New();
        var beta = WorkerId.New();
        var missing = WorkerId.New();
        await store.Enqueue(CreateDurableEnqueueRequest(
            systemId,
            "workflow-tests",
            alpha,
            "sample.dispatch",
            "batch-existence-alpha",
            transaction: null));
        await store.Enqueue(CreateDurableEnqueueRequest(
            systemId,
            "workflow-tests",
            beta,
            "sample.dispatch",
            "batch-existence-beta",
            transaction: null));

        var existing = await store.DurableWorkersExist([alpha, missing, beta]);

        Assert.True(existing.SetEquals([alpha, beta]));
        Assert.True(await store.DurableWorkerExists(alpha));
        Assert.False(await store.DurableWorkerExists(missing));
    }

    [Fact]
    public async Task EmptyDurabilityBatchesAreNoOpsAndTransactionsRemainProviderBound()
    {
        var store = new WorkableSqlServerQueueDurabilityStore(new WorkableSqlServerQueueDurabilityOptions
        {
            ConnectionString = this.ConnectionString,
        });
        var foreignTransaction = new ForeignDurabilityTransaction();

        Assert.Empty(await store.DurableWorkersExist([]));
        await store.RenewLeases([], TimeSpan.FromMinutes(1));
        await store.RetainFailed(Array.Empty<WorkQueueDurabilityCleanupRequest>());
        await store.RetainFailed(Array.Empty<WorkQueueDurabilityFailureRequest>());
        await store.DeleteFinal([]);
        await store.DeleteFinal([], foreignTransaction);

        var workerId = WorkerId.New();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteFinal(
            [new WorkQueueDurabilityCleanupRequest(workerId, Lease: null)],
            foreignTransaction));
        Assert.Contains("requires a SQL Server durability transaction", exception.Message);
    }

    [Fact]
    public async Task IdempotencyReservationsCommitRollbackAndHonorAnExistingSqlTransaction()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var store = new WorkableSqlServerQueueDurabilityStore(new WorkableSqlServerQueueDurabilityOptions
        {
            ConnectionString = this.ConnectionString,
        });
        var systemId = WorkSystemId.New();
        var definition = WorkDefinition.Create("sql.idempotency.reservation");
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var committedSubject = new WorkSubjectId("coverage", $"committed-{Guid.NewGuid():N}");
        var committed = new WorkIdempotencyPersistenceRequest(
            systemId,
            "reservation-tests",
            WorkerId.New(),
            definition,
            committedSubject,
            requestContext,
            DateTimeOffset.UtcNow,
            Transaction: null);

        await store.ReserveIdempotency(committed);
        var duplicate = await Assert.ThrowsAsync<WorkQueueDurabilityDuplicateException>(() =>
            store.ReserveIdempotency(committed with { WorkerId = WorkerId.New() }));
        Assert.Contains(committedSubject.ToString(), duplicate.Message, StringComparison.Ordinal);

        var rolledBackSubject = new WorkSubjectId("coverage", $"rolled-back-{Guid.NewGuid():N}");
        await using (var connection = await this.OpenConnection())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            connection.StatisticsEnabled = true;
            connection.ResetStatistics();
            await store.ReserveIdempotency(committed with
            {
                WorkerId = WorkerId.New(),
                SubjectId = rolledBackSubject,
                Transaction = new WorkableSqlServerQueueDurabilityTransaction(connection, transaction),
            });
            Assert.Equal(1L, connection.RetrieveStatistics()["ServerRoundtrips"]);
            await transaction.RollbackAsync();
        }

        await store.ReserveIdempotency(committed with
        {
            WorkerId = WorkerId.New(),
            SubjectId = rolledBackSubject,
        });
    }

    [Fact]
    public void DurabilitySerializationHandlesNullsDefaultsAndReadOnlySets()
    {
        Assert.Equal("default", InvokeDurabilityHelper<string>("NormalizeWorkSystemName", (object?)null));
        Assert.Equal("default", InvokeDurabilityHelper<string>("NormalizeWorkSystemName", "   "));
        Assert.Equal("orders", InvokeDurabilityHelper<string>("NormalizeWorkSystemName", "orders"));
        Assert.Null(InvokeGenericDurabilityHelper("Serialize", typeof(object), null));
        Assert.Contains("value", InvokeGenericDurabilityHelper("Serialize", typeof(object), new { value = 1 }) as string);
        Assert.Null(InvokeDurabilityHelper<object?>("SerializeWorkerOptions", (object?)null));
        Assert.NotNull(InvokeDurabilityHelper<object?>("SerializeWorkerOptions", new WorkerOptions()));

        var factoryType = typeof(WorkableSqlServerQueueDurabilityStore).GetNestedType(
            "IReadOnlySetJsonConverterFactory",
            BindingFlags.NonPublic)!;
        var factory = Assert.IsAssignableFrom<JsonConverterFactory>(Activator.CreateInstance(factoryType));
        Assert.True(factory.CanConvert(typeof(IReadOnlySet<string>)));
        Assert.False(factory.CanConvert(typeof(List<string>)));

        var options = new JsonSerializerOptions();
        options.Converters.Add(factory);
        var serialized = JsonSerializer.Serialize<IReadOnlySet<string>>(new HashSet<string> { "a", "b" }, options);
        var roundTrip = JsonSerializer.Deserialize<IReadOnlySet<string>>(serialized, options);
        var fromNull = JsonSerializer.Deserialize<IReadOnlySet<string>>("null", options);

        Assert.NotNull(roundTrip);
        Assert.True(roundTrip.SetEquals(["a", "b"]));
        Assert.Null(fromNull);
    }

    [Fact]
    public void DurabilityPayloadSerializationCoversOptionalAndPersistentConcurrencyShapes()
    {
        var systemId = WorkSystemId.New();
        var explicitOptions = new WorkerOptions(ProfilingEnabled: true)
        {
            ProfilingCaptureMode = WorkProfileCaptureMode.Full,
        };
        var persistent = CreateDurableEnqueueRequest(
            systemId,
            "orders",
            WorkerId.New(),
            "orders.persistent",
            "100",
            transaction: null,
            enableIdempotency: true,
            options: explicitOptions);
        var nonPersistent = CreateNonConcurrentDurableEnqueueRequest(
            systemId,
            WorkerId.New(),
            "orders.non-persistent",
            "200");
        var withoutInput = new WorkQueueDurabilityEnqueueRequest(
            systemId,
            " ",
            WorkerId.New(),
            WorkDefinition.Create("orders.no-input"),
            null,
            WorkerOptions.Default,
            WorkConfiguration.Default,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            DateTimeOffset.UtcNow,
            Idempotency: null,
            Transaction: null);
        var withConcurrencyAndProvenance = withoutInput with
        {
            Input = WorkInput.Empty.WithConcurrencyKey(new WorkConcurrencyKey("tenant", "west")),
            WorkflowProvenance = new WorkflowProvenance(
                WorkflowRunId.New(),
                "orders.workflow",
                "dispatch"),
        };

        var persistentJson = SerializePrivatePayload("CreateEnqueuePayload", persistent);
        var nonPersistentJson = SerializePrivatePayload("CreateEnqueuePayload", nonPersistent);
        var withoutInputJson = SerializePrivatePayload("CreateEnqueuePayload", withoutInput);
        var concurrencyJson = SerializePrivatePayload("CreateEnqueuePayload", withConcurrencyAndProvenance);

        Assert.Contains("\"hasPersistentConcurrency\":true", persistentJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"hasIdempotencyReservation\":true", persistentJson, StringComparison.OrdinalIgnoreCase);
        using var persistentDocument = JsonDocument.Parse(persistentJson);
        var optionsJson = persistentDocument.RootElement.GetProperty("optionsJson").GetString();
        Assert.Contains("\"profilingEnabled\":true", optionsJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"profilingCaptureMode\":\"Full\"", optionsJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"hasPersistentConcurrency\":false", nonPersistentJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"concurrencyScope\":null", nonPersistentJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"workSystemName\":\"default\"", withoutInputJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"subjectType\":null", withoutInputJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"inputJson\":null", withoutInputJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"concurrencyType\":\"tenant\"", concurrencyJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"concurrencyValue\":\"west\"", concurrencyJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("orders.workflow", concurrencyJson, StringComparison.OrdinalIgnoreCase);

        var lease = new WorkQueueDurabilityLease(WorkerId.New(), "owner", "lease");
        var cleanupJson = InvokeDurabilityHelper<string>(
            "SerializeCleanupRequests",
            new WorkQueueDurabilityCleanupRequest[]
            {
                new(lease.WorkerId, lease),
                new(WorkerId.New(), null),
            });
        var failureJson = InvokeDurabilityHelper<string>(
            "SerializeFailureRequests",
            new WorkQueueDurabilityFailureRequest[]
            {
                new(lease.WorkerId, lease, DateTimeOffset.UtcNow, [WorkMessage.Error("failed", "Failed")]),
                new(WorkerId.New(), null, DateTimeOffset.UtcNow, []),
            });
        var renewalJson = InvokeDurabilityHelper<string>(
            "SerializeRenewalLeases",
            new WorkQueueDurabilityLease[] { lease });
        Assert.Contains("lease", cleanupJson, StringComparison.Ordinal);
        Assert.Contains("\"leaseId\":null", cleanupJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", failureJson, StringComparison.Ordinal);
        Assert.Contains("lease", renewalJson, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData("input-subject", null, "input", "input-subject")]
    [InlineData(null, "reserved-subject", "reservation", "reserved-subject")]
    [InlineData("input-subject", "reserved-subject", "reservation", "reserved-subject")]
    public void DurableEnqueuePayloadPreservesOptionalSubjectAndReservationPrecedence(
        string? inputSubject,
        string? reservedSubject,
        string? expectedType,
        string? expectedValue)
    {
        var request = CreateNonConcurrentDurableEnqueueRequest(
            WorkSystemId.New(), WorkerId.New(), "subject-projection", "unused") with
        {
            Input = inputSubject is null ? null : WorkInput.Empty.WithSubject(new WorkSubjectId("input", inputSubject)),
            Idempotency = reservedSubject is null ? null : new WorkQueueDurabilityIdempotency(new WorkSubjectId("reservation", reservedSubject)),
        };

        using var payload = JsonDocument.Parse(SerializePrivatePayload("CreateEnqueuePayload", request));

        Assert.Equal(expectedType, payload.RootElement.GetProperty("subjectType").GetString());
        Assert.Equal(expectedValue, payload.RootElement.GetProperty("subjectValue").GetString());
    }

    [Fact]
    public void DurabilityDeserializationSupportsNullPayloadEnvelopeAndLegacyOriginRows()
    {
        using var nullReader = CreateStringReader(DBNull.Value);
        Assert.True(nullReader.Read());
        Assert.Null(InvokeGenericDurabilityReader("Deserialize", typeof(WorkInput), nullReader, 0));
        Assert.Null(InvokeDurabilityReader("DeserializeWorkerOptions", nullReader, 0));
        Assert.Null(InvokeDurabilityReader("DeserializeOptionalRequestContext", nullReader, 0));
        var fallback = Assert.IsType<WorkRequestContext>(
            InvokeDurabilityReader("DeserializeRequestContext", nullReader, 0));
        Assert.Equal(WorkInvocationChannel.InProcess, fallback.Origin.Channel);

        var origin = WorkOrigin.Create(WorkInvocationChannel.HttpApi);
        var envelopeJson = JsonSerializer.Serialize(new
        {
            origin,
            description = "persisted request",
            url = "/orders",
            authorization = (WorkAuthorizationSnapshot?)null,
            isAuthenticated = true,
        }, DurableJsonOptions);
        using var envelopeReader = CreateStringReader(envelopeJson);
        Assert.True(envelopeReader.Read());
        var envelope = Assert.IsType<WorkRequestContext>(
            InvokeDurabilityReader("DeserializeRequestContext", envelopeReader, 0));
        Assert.Equal("persisted request", envelope.Description);
        Assert.Equal("/orders", envelope.Url);
        Assert.True(envelope.IsAuthenticated);

        using var legacyReader = CreateStringReader(JsonSerializer.Serialize(origin, DurableJsonOptions));
        Assert.True(legacyReader.Read());
        var legacy = Assert.IsType<WorkRequestContext>(
            InvokeDurabilityReader("DeserializeRequestContext", legacyReader, 0));
        Assert.Equal(WorkInvocationChannel.HttpApi, legacy.Origin.Channel);

        var persistedOptionsType = typeof(WorkableSqlServerQueueDurabilityStore).GetNestedType(
            "PersistedWorkerOptions",
            BindingFlags.NonPublic)!;
        var withFlags = Activator.CreateInstance(
            persistedOptionsType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [true, WorkProfileCaptureMode.Full, WorkConfiguration.Default],
            culture: null)!;
        var defaults = Activator.CreateInstance(
            persistedOptionsType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [null, null, WorkConfiguration.Default],
            culture: null)!;
        var explicitWorkerOptions = Assert.IsType<WorkerOptions>(
            persistedOptionsType.GetMethod("ToWorkerOptions")!.Invoke(withFlags, null));
        var defaultWorkerOptions = Assert.IsType<WorkerOptions>(
            persistedOptionsType.GetMethod("ToWorkerOptions")!.Invoke(defaults, null));
        Assert.True(explicitWorkerOptions.ProfilingEnabled);
        Assert.Equal(WorkProfileCaptureMode.Full, explicitWorkerOptions.ProfilingCaptureMode);
        Assert.False(defaultWorkerOptions.HasExplicitProfilingEnabled);
        Assert.False(defaultWorkerOptions.HasExplicitProfilingCaptureMode);
    }

    [Theory]
    [InlineData(-2, 0, true)]
    [InlineData(2, 0, true)]
    [InlineData(53, 0, true)]
    [InlineData(64, 0, true)]
    [InlineData(233, 0, true)]
    [InlineData(4060, 0, true)]
    [InlineData(18456, 0, true)]
    [InlineData(50000, 20, true)]
    [InlineData(50000, 16, false)]
    public void ClassifyEverySqlServerAvailabilityError(int number, byte errorClass, bool expected)
    {
        var exception = CreateSqlException(number, errorClass);

        Assert.Equal(expected, InvokeDurabilityHelper<bool>("IsStoreUnavailable", exception));
        Assert.Equal(
            expected,
            (bool)typeof(WorkableSqlServerExecutionDiagnosticsRepository)
                .GetMethod("IsStoreUnavailable", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [exception])!);
    }

    [Fact]
    public void ReadOnlySetConverterFactoryRejectsUnrelatedShapesAndRoundTripsSets()
    {
        var factoryType = typeof(WorkableSqlServerQueueDurabilityStore)
            .GetNestedType("IReadOnlySetJsonConverterFactory", BindingFlags.NonPublic)!;
        var factory = Assert.IsAssignableFrom<JsonConverterFactory>(Activator.CreateInstance(factoryType, nonPublic: true));

        Assert.False(factory.CanConvert(typeof(string)));
        Assert.False(factory.CanConvert(typeof(List<string>)));
        Assert.True(factory.CanConvert(typeof(IReadOnlySet<string>)));

        var options = new JsonSerializerOptions();
        options.Converters.Add(factory);
        IReadOnlySet<string> source = new HashSet<string>(["alpha", "beta"], StringComparer.Ordinal);
        var json = JsonSerializer.Serialize(source, options);
        var restored = JsonSerializer.Deserialize<IReadOnlySet<string>>(json, options);

        Assert.NotNull(restored);
        Assert.True(restored.SetEquals(source));
    }

    [Theory]
    [InlineData("queue", true)]
    [InlineData("queue", false)]
    [InlineData("workflow", true)]
    [InlineData("workflow", false)]
    [InlineData("diagnostics", true)]
    [InlineData("diagnostics", false)]
    public async Task InitializationClassifiesAMissingDatabaseAsStoreUnavailable(
        string component,
        bool autoDeploySchema)
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var connectionString = new SqlConnectionStringBuilder(this.ConnectionString)
        {
            InitialCatalog = $"workable_missing_{Guid.NewGuid():N}",
            ConnectTimeout = 1,
        }.ConnectionString;
        var systemId = WorkSystemId.New();

        var exception = component switch
        {
            "queue" => await Assert.ThrowsAsync<WorkPersistenceStoreUnavailableException>(() =>
                new WorkableSqlServerQueueDurabilityStore(new WorkableSqlServerQueueDurabilityOptions
                {
                    ConnectionString = connectionString,
                    AutoDeploySchema = autoDeploySchema,
                }).Initialize(new WorkQueueDurabilityInitializationContext(systemId, "coverage", []))),
            "workflow" => await Assert.ThrowsAsync<WorkPersistenceStoreUnavailableException>(() =>
                new WorkableSqlServerQueueDurabilityStore(new WorkableSqlServerQueueDurabilityOptions
                {
                    ConnectionString = connectionString,
                    AutoDeploySchema = autoDeploySchema,
                }).InitializeWorkflows(new WorkflowPersistenceInitializationContext("coverage", []))),
            "diagnostics" => await Assert.ThrowsAsync<WorkPersistenceStoreUnavailableException>(() =>
                new WorkableSqlServerExecutionDiagnosticsRepository(new WorkableSqlServerPersistenceOptions
                {
                    ConnectionString = connectionString,
                    AutoDeploySchema = autoDeploySchema,
                }).Initialize(new WorkExecutionDiagnosticsInitializationContext(systemId, "coverage"))),
            _ => throw new InvalidOperationException($"Unknown persistence component '{component}'."),
        };

        Assert.Contains("could not reach SQL Server", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<SqlException>(exception.InnerException);
    }

    [Fact]
    public async Task UnavailableDiagnosticsDatabaseDoesNotFailMultiSystemHostStartup()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var connectionString = new SqlConnectionStringBuilder(this.ConnectionString)
        {
            InitialCatalog = $"workable_missing_host_{Guid.NewGuid():N}",
            ConnectTimeout = 1,
        }.ConnectionString;
        var services = new ServiceCollection()
            .AddWorkableSqlServerPersistence(connectionString)
            .AddWorkableSystem(builder => builder
                .StartWithHost()
                .RequireAuthorization(false))
            .AddWorkableSystem("second", builder => builder
                .StartWithHost()
                .RequireAuthorization(false));
        await using var provider = services.BuildServiceProvider();
        var hostedService = Assert.Single(provider.GetServices<IHostedService>());
        var registry = provider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(registry.TryGet("second", out var second));

        await hostedService.StartAsync(CancellationToken.None);

        Assert.Equal(WorkSystemState.Started, registry.Default.State);
        Assert.Equal(WorkSystemState.Started, second.State);
        Assert.False((await registry.Default.CreateSession(
            WorkRequestContext.Create(WorkInvocationChannel.InProcess))).Capabilities.ExecutionDiagnosticsPersistenceAvailable);
        Assert.False((await second.CreateSession(
            WorkRequestContext.Create(WorkInvocationChannel.InProcess))).Capabilities.ExecutionDiagnosticsPersistenceAvailable);

        await hostedService.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("workflow-list")]
    [InlineData("claim-ready")]
    [InlineData("claim-failed")]
    [InlineData("renew")]
    [InlineData("retain-failed")]
    [InlineData("delete-final")]
    public async Task QueueOperationsClassifyAMissingDatabaseAsStoreUnavailable(string operation)
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var connectionString = new SqlConnectionStringBuilder(this.ConnectionString)
        {
            InitialCatalog = $"workable_missing_operation_{Guid.NewGuid():N}",
            ConnectTimeout = 1,
        }.ConnectionString;
        var store = new WorkableSqlServerQueueDurabilityStore(new WorkableSqlServerQueueDurabilityOptions
        {
            ConnectionString = connectionString,
        });
        var workerId = WorkerId.New();
        var lease = new WorkQueueDurabilityLease(workerId, "coverage-owner", "coverage-lease");

        var exception = await Assert.ThrowsAsync<WorkPersistenceStoreUnavailableException>(async () =>
        {
            switch (operation)
            {
                case "workflow-list":
                    await foreach (var _ in store.ListWorkflowRuns(new WorkflowPersistenceReadRequest("coverage")))
                    {
                        // Enumerate the lazy query so connection failures reach the assertion.
                    }
                    break;
                case "claim-ready":
                    await ClaimReady(store, "coverage-owner", 1, "coverage");
                    break;
                case "claim-failed":
                    await ClaimFailed(store, "coverage-owner", 1, "coverage");
                    break;
                case "renew":
                    await store.RenewLeases([lease], TimeSpan.FromMinutes(1));
                    break;
                case "retain-failed":
                    await store.RetainFailed([
                        new WorkQueueDurabilityFailureRequest(
                            workerId,
                            lease,
                            DateTimeOffset.UtcNow,
                            [WorkMessage.Error("coverage", "coverage")]),
                    ]);
                    break;
                case "delete-final":
                    await store.DeleteFinal([new WorkQueueDurabilityCleanupRequest(workerId, lease)]);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown operation '{operation}'.");
            }
        });

        Assert.Contains("could not reach SQL Server", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<SqlException>(exception.InnerException);
    }

    [Fact]
    public async Task DurableQueueRoundTripsSystemAssignedWorkflowProvenance()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var systemName = $"workflow-provenance-{Guid.NewGuid():N}";
        var subject = $"workflow-provenance-{Guid.NewGuid():N}";
        var workerId = WorkerId.New();
        var provenance = new WorkflowProvenance(
            WorkflowRunId.New(),
            "workflow.sql.provenance",
            "dispatch");
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        await store.Enqueue(CreateDurableEnqueueRequest(
            WorkSystemId.New(),
            systemName,
            workerId,
            "sample.dispatch",
            subject,
            transaction: null) with
        {
            WorkflowProvenance = provenance,
        });

        var ready = Assert.Single(await ClaimReady(
            store,
            "workflow-provenance-ready",
            batchSize: 10,
            workSystemName: systemName));
        Assert.Equal(provenance, ready.WorkflowProvenance);

        await store.RetainFailed([
            new WorkQueueDurabilityFailureRequest(
                workerId,
                ready.Lease,
                DateTimeOffset.UtcNow,
                [WorkMessage.Error("workflow.provenance.test", "Retained for provenance round-trip testing.")]),
        ]);
        await using (var connection = await this.OpenConnection())
        {
            await ExpireLease(connection, subject);
        }

        var failed = Assert.Single(await ClaimFailed(
            store,
            "workflow-provenance-failed",
            batchSize: 10,
            workSystemName: systemName));
        Assert.Equal(provenance, failed.WorkflowProvenance);
    }

    [Fact]
    public async Task OrderedLookaheadLeavesTheNextWorkerUnleasedForACompetingOwner()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var store = new WorkableSqlServerQueueDurabilityStore(new() { ConnectionString = this.ConnectionString });
        var system = WorkSystemId.New();
        var now = DateTimeOffset.UtcNow;
        var ids = Enumerable.Range(0, 81).Select(_ => WorkerId.New()).ToArray();
        for (var i = ids.Length - 1; i >= 0; i--)
        {
            var request = CreateNonConcurrentDurableEnqueueRequest(
                system, ids[i], i == 80 ? "beta" : "alpha", ids[i].ToString());
            await store.Enqueue(request with { CreatedAt = now.AddSeconds(i == 80 ? -1 : i) });
        }

        var first = await ClaimReady(store, "first", 48, "default");
        Assert.Equal(48, first.Count);
        Assert.All(first, entry => Assert.True(entry.IsFirstClaim));
        Assert.False(first[^1].ReadyQueueDrained);
        Assert.True(ids.Take(48).ToHashSet().SetEquals(first.Select(row => row.Lease.WorkerId)));
        var second = await ClaimReady(store, "second", 32, "default");
        Assert.Equal(32, second.Count);
        Assert.False(second[^1].ReadyQueueDrained);
        Assert.True(ids.Skip(48).Take(32).ToHashSet().SetEquals(second.Select(row => row.Lease.WorkerId)));
        var last = Assert.Single(await ClaimReady(store, "third", int.MaxValue, "default"));
        Assert.Equal(ids[^1], last.Lease.WorkerId);
        Assert.True(last.ReadyQueueDrained);
    }

    [Fact]
    public async Task ReadyClaimsReportExhaustionOnlyAfterTheLastVisibleWorker()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var store = new WorkableSqlServerQueueDurabilityStore(new()
        {
            ConnectionString = this.ConnectionString,
            SchemaName = SchemaName,
        });
        var system = WorkSystemId.New();
        var workers = new[] { WorkerId.New(), WorkerId.New() };
        foreach (var id in workers)
        {
            await store.Enqueue(CreateNonConcurrentDurableEnqueueRequest(system, id, "drain", id.ToString()));
        }

        var first = Assert.Single(await ClaimReady(store, "owner", 1, "default"));
        Assert.False(first.ReadyQueueDrained);
        var last = Assert.Single(await ClaimReady(store, "owner", 1, "default"));
        Assert.True(last.ReadyQueueDrained);
        Assert.NotEqual(first.Lease.WorkerId, last.Lease.WorkerId);
        Assert.Empty(await ClaimReady(store, "owner", 1, "default"));
    }

    [Fact]
    public void PersistenceCommandKeepsExplicitMaxSizesAndRejectsUnsupportedTypes()
    {
        using var command = new SqlCommand("SELECT @payload");
        command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = "short";
        command.WithDmlOptions();
        Assert.Contains("@payload nvarchar(max)", command.CommandText);
        Assert.Equal("SELECT @payload", command.Parameters["@WorkableBatch"].Value);

        using var unsupported = new SqlCommand("SELECT @amount");
        unsupported.Parameters.Add("@amount", SqlDbType.Decimal).Value = 2.5m;
        Assert.Throws<NotSupportedException>(() => unsupported.WithDmlOptions());
        Assert.Equal("SELECT @amount", unsupported.CommandText);
    }

    [Fact]
    public async Task PersistenceBatchAppliesOptionsBeforeCompilingAndKeepsValuesBound()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await using var connection = await this.OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SET ARITHABORT OFF;";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "SELECT SESSIONPROPERTY('ARITHABORT'), @label, @payload, @optional, @bytes, @count";
        const string label = "François O'Brien";
        var payload = new string('β', 6000);
        command.Parameters.AddWithValue("@label", label);
        command.Parameters.AddWithValue("@payload", payload);
        command.Parameters.AddWithValue("@optional", DBNull.Value);
        command.Parameters.AddWithValue("@bytes", new byte[] { 0, 1, 2 });
        command.Parameters.AddWithValue("@count", long.MaxValue);
        var prepared = command.WithDmlOptions();
        Assert.DoesNotContain(label, prepared.CommandText);
        Assert.DoesNotContain(payload, prepared.CommandText);
        Assert.Contains("sp_executesql", prepared.CommandText);
        await using var reader = await prepared.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal(label, reader.GetString(1));
        Assert.Equal(payload, reader.GetString(2));
        Assert.True(reader.IsDBNull(3));
        Assert.Equal(new byte[] { 0, 1, 2 }, reader.GetFieldValue<byte[]>(4));
        Assert.Equal(long.MaxValue, reader.GetInt64(5));
    }

    private static WorkQueueDurabilityEnqueueRequest CapacityEntry(string system, string subject)
        => CreateDurableEnqueueRequest(WorkSystemId.New(), system, WorkerId.New(), "limited", subject, null,
            enableIdempotency: false) with
        {
            Configuration = DurablePersistenceConcurrencyConfiguration(
                scope: WorkConcurrencyScope.PerDefinition, enableIdempotency: false),
        };

    [Fact]
    public async Task LifecycleInteractionPauseRetainsSlotThroughExecutorCleanup()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string name = "pause-test";
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(name, builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(WorkDefinition.Create("limited"), async (_, _, token) =>
                {
                    try
                    {
                        started.TrySetResult();
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    finally
                    {
                        cleanup.TrySetResult();
                        await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    return WorkExecutionResult.Success();
                }, config => config.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(1))
                    .LimitConcurrency(1, scope: WorkConcurrencyScope.PerDefinition,
                        blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                        limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
            }).BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        try
        {
            var handle = await system.Queue.Enqueue("limited", WorkInput.Empty.WithSubject(new WorkSubjectId("order", "first")));
            await WaitWithTimeout(started.Task);
            var id = RequiredWorkerId(handle);
            await WaitForWorkerState(system, id, WorkerState.Running);
            var pause = await system.Workers.Execute((await system.Query.Worker(id))!.Version, WorkAction.Pause);
            Assert.True(pause.IsAccepted);
            await WaitWithTimeout(cleanup.Task);
            Assert.Equal(WorkerState.Pausing, pause.Worker!.State);
            var second = CapacityEntry(name, "second");
            await store.Enqueue(second);
            var executions = new System.Collections.Concurrent.ConcurrentQueue<WorkerId>();
            await using var otherProvider = new ServiceCollection()
                .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
                .AddWorkableSystem(name, builder =>
                {
                    builder.RequireAuthorization(false);
                    builder.AddWork(WorkDefinition.Create("limited"), (context, _, _) =>
                    {
                        executions.Enqueue(context.WorkerId);
                        return Task.FromResult(WorkExecutionResult.Success());
                    }, config => config.QueueDurably()
                        .LimitConcurrency(1, scope: WorkConcurrencyScope.PerDefinition,
                            blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                            limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
                }).BuildServiceProvider();
            var other = otherProvider.GetRequiredService<IWorkSystemRegistry>().Default;
            // Probe the competing host's actual claim while cleanup is held, without a timing-based negative assertion.
            Assert.Empty(await ClaimReady(otherProvider.GetRequiredService<IWorkPersistenceStore>(), "other-host", 1, name));
            release.TrySetResult();
            await WaitForWorkerState(system, id, WorkerState.Paused);
            await other.Start();
            try
            {
                await WaitForWorkerState(other, second.WorkerId, WorkerState.Completed);
                Assert.Equal(second.WorkerId, Assert.Single(executions));
            }
            finally
            {
                await other.Stop();
            }
        }
        finally
        {
            release.TrySetResult();
            await system.Stop();
        }
    }

    [Theory]
    [InlineData(WorkerState.Paused)]
    [InlineData(WorkerState.Suspended)]
    public async Task LifecycleInteractionReclaimHeldWithoutDisplacingActiveWorker(WorkerState state)
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string name = "reclaim-test";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName).BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var lifecycle = Assert.IsAssignableFrom<IWorkLifecycleStore>(store);
        await store.Enqueue(CapacityEntry(name, "held"));
        var original = Assert.Single(await ClaimReady(store, "owner", 1, name));
        Assert.True(original.IsFirstClaim);
        var prior = original.Lease;
        await lifecycle.Save(prior, new WorkRecovery(Generation: 1, State: state), null, default);
        await store.Enqueue(CapacityEntry(name, "active"));
        var active = Assert.Single(await ClaimReady(store, "other", 1, name)).Lease;
        await using var connection = await this.OpenConnection();
        await ExpireLease(connection, "held");
        var replacement = Assert.Single(await ClaimReady(store, "replacement", 1, name));
        Assert.Equal(prior.WorkerId, replacement.Lease.WorkerId);
        Assert.False(replacement.IsFirstClaim);
        Assert.Equal(state, replacement.Recovery!.State);
        await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => lifecycle.Load(prior, default));
        Assert.False(await lifecycle.TryReserveExecution(replacement.Lease, default));
        await store.DeleteFinal([new WorkQueueDurabilityCleanupRequest(active.WorkerId, active)]);
        Assert.True(await lifecycle.TryReserveExecution(replacement.Lease, default));
    }

    [Fact]
    public async Task LifecycleInteractionExpiredApprovalIsAuditedWhileAnotherOwnerIsExecuting()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string name = "expiry-handoff";
        var calls = 0;
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(name, builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(WorkDefinition.Create("limited"), (_, _, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, config => config.QueueDurably()
                    .LimitConcurrency(1, scope: WorkConcurrencyScope.PerDefinition,
                        blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                        limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
            }).BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var lifecycle = Assert.IsAssignableFrom<IWorkLifecycleStore>(store);
        await store.Enqueue(CapacityEntry(name, "expired"));
        var lease = Assert.Single(await ClaimReady(store, "first", 1, name)).Lease;
        var now = DateTimeOffset.UtcNow;
        var pending = new WorkSuspension(Guid.NewGuid(), "Review", true, now.AddMinutes(-2), now.AddMinutes(-1));
        await lifecycle.Save(lease, new WorkRecovery(Generation: 1, State: WorkerState.Suspended, Suspension: pending), null, default);
        await store.Enqueue(CapacityEntry(name, "busy"));
        var busy = Assert.Single(await ClaimReady(store, "other", 1, name)).Lease;
        await using var connection = await this.OpenConnection();
        await ExpireLease(connection, "expired");
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        try
        {
            await WaitForWorkerState(system, lease.WorkerId, WorkerState.Canceled);
            var audit = Assert.Single(await lifecycle.ApprovalHistory(name, lease.WorkerId, default));
            Assert.Equal(pending.Id, audit.Request.Id);
            Assert.Equal("Expired", audit.Decision);
            Assert.True(await lifecycle.TryReserveExecution(busy, default));
            Assert.Equal(0, calls);
        }
        finally
        {
            await system.Stop();
        }
    }

    [Fact]
    public async Task LifecycleInteractionSuspendedWorkflowChildResumesTheSameRun()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workflow = "order-flow";
        var calls = new System.Collections.Concurrent.ConcurrentQueue<WorkerId>();
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("orders", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(WorkDefinition.Create("order"), (context, _, _) =>
                {
                    calls.Enqueue(context.WorkerId);
                    if (context.Resolution is null)
                    {
                        context.Suspend("Which order?");
                    }
                    Assert.Equal("order-12", context.Resolution!.Response);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, config => config.QueueDurably().EnableSuspensions());
                builder.AddWorkflow(WorkflowDefinition.Create(workflow, coordination: WorkflowCoordinationConfiguration.Durable),
                    plan => plan.DispatchWork("choose", WorkDefinition.Create("order")));
            }).BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        try
        {
            var handle = await StartWorkflow(system, workflow);
            var run = RequiredWorkflowRunId(handle);
            await TestEventually.Until(() => WorkflowStatus(system, run) == "Blocked", "Suspension must block the parent.");
            var id = Assert.Single(calls);
            await WaitForWorkerState(system, id, WorkerState.Suspended);
            var reviewer = await system.CreateSession(WorkRequestContext.Create(WorkInvocationChannel.InProcess,
                new WorkActor("operator"), isAuthenticated: true));
            var resolved = await reviewer.Workers.Execute((await system.Query.Worker(id))!.Version,
                new WorkerActionRequest(WorkAction.Resolve, "order-12"));
            Assert.True(resolved.IsAccepted);
            Assert.Equal("Completed", WorkflowCompletionStatus(await WaitForWorkflowCompletion(handle)));
            Assert.Equal("Completed", WorkflowStatus(system, run));
            Assert.Equal(new[] { id, id }, calls.ToArray());
        }
        finally
        {
            await system.Stop();
        }
    }

    [Fact]
    public async Task LifecycleHeldWorkerReleasesCapacityAndReacquiresItBeforeResume()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string system = "capacity";
        var first = WorkerId.New();
        var second = WorkerId.New();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var lifecycle = Assert.IsAssignableFrom<IWorkLifecycleStore>(store);
        WorkQueueDurabilityEnqueueRequest Request(WorkerId id) => CreateDurableEnqueueRequest(
            WorkSystemId.New(), system, id, "limit", id.Value.ToString(), null) with
        {
            Configuration = DurablePersistenceConcurrencyConfiguration(scope: WorkConcurrencyScope.PerDefinition),
        };
        await store.Enqueue(Request(first));
        var claimed = Assert.Single(await ClaimReady(store, "first", 1, system));
        Assert.False(claimed.ReadyQueueDrained);
        var owner = claimed.Lease;
        await store.Enqueue(Request(second));
        Assert.Empty(await ClaimReady(store, "second", 1, system));
        await lifecycle.Save(owner, new WorkRecovery(Generation: 1, State: WorkerState.Suspended), null, default);
        var other = Assert.Single(await ClaimReady(store, "second", 1, system)).Lease;
        Assert.False(await lifecycle.TryReserveExecution(owner, default));
        await store.DeleteFinal([new WorkQueueDurabilityCleanupRequest(second, other)]);
        Assert.True(await lifecycle.TryReserveExecution(owner, default));
    }

    [Fact]
    public async Task LifecycleWritesRequireCurrentLeaseAndGenerationAndAuditSurvivesCleanup()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string systemName = "lifecycle";
        var id = WorkerId.New();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var lifecycle = Assert.IsAssignableFrom<IWorkLifecycleStore>(store);
        await store.Enqueue(CreateDurableEnqueueRequest(WorkSystemId.New(), systemName, id,
            "sample.dispatch", "synthetic-order", transaction: null));
        var lease = Assert.Single(await ClaimReady(store, "first", 1, systemName)).Lease;
        Assert.Null(await lifecycle.Load(lease, default));
        Assert.True(await lifecycle.TryReserveExecution(lease, default));
        var request = new WorkSuspension(Guid.NewGuid(), "Release order", true, DateTimeOffset.UtcNow, null);
        var pending = new WorkRecovery(1, 3, State: WorkerState.Suspended, Suspension: request, Checkpoint: "42");
        await lifecycle.Save(lease, pending, null, default);
        Assert.Equal(pending, await lifecycle.Load(lease, default));
        var audit = new WorkApprovalRecord(id, "sample.dispatch", null, new WorkActor("maker"),
            null, new(RequireApproval: true), request, "Approve", new WorkActor("reviewer"),
            "Checked", DateTimeOffset.UtcNow, "{}");
        var next = pending with { State = WorkerState.Running, Generation = 2, Suspension = null };
        await using (var connection = await this.OpenConnection())
        {
            await ExpireLease(connection, "synthetic-order");
        }

        var second = Assert.Single(await ClaimReady(store, "second", 1, systemName)).Lease;
        await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => lifecycle.Load(lease, default));
        await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => lifecycle.TryReserveExecution(lease, default));
        await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => lifecycle.Save(lease, next, audit, default));
        Assert.Empty(await lifecycle.ApprovalHistory(systemName, id, default));
        var writes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Record.ExceptionAsync(() => lifecycle.Save(second, next, audit, default))));
        Assert.Single(writes, failure => failure is null);
        Assert.Single(writes, failure => failure is WorkQueueDurabilityLeaseLostException);
        Assert.Equal(next, await lifecycle.Load(second, default));
        await store.DeleteFinal([new WorkQueueDurabilityCleanupRequest(id, second)]);
        Assert.Equal(audit, Assert.Single(await lifecycle.ApprovalHistory(systemName, id, default)));
        Assert.Empty(await lifecycle.ApprovalHistory("other", id, default));
        await using var verification = await this.OpenConnection();
        Assert.Equal(0, await Scalar<int>(verification, "SELECT COUNT(*) FROM workable.WorkRecovery;"));
    }

    [Fact]
    public async Task FailedClaimRestoresLegacyNullPayloadColumnsWithSafeDefaults()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var systemName = $"failed-null-payload-{Guid.NewGuid():N}";
        var workerId = WorkerId.New();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        await store.Enqueue(CreateDurableEnqueueRequest(
            WorkSystemId.New(),
            systemName,
            workerId,
            "sample.dispatch",
            $"failed-null-payload-{Guid.NewGuid():N}",
            transaction: null));
        var ready = Assert.Single(await ClaimReady(store, "failed-null-ready", 10, systemName));
        await store.RetainFailed([
            new WorkQueueDurabilityFailureRequest(
                workerId,
                ready.Lease,
                DateTimeOffset.UtcNow,
                [WorkMessage.Error("temporary", "This payload is cleared to simulate a legacy row.")]),
        ]);

        await using (var connection = await this.OpenConnection())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
UPDATE workable.WorkEntries
SET InputJson = NULL,
    OptionsJson = NULL,
    ConfigurationJson = NULL,
    OriginJson = N'null',
    WorkflowProvenanceJson = NULL,
    FailureMessagesJson = NULL
WHERE WorkerId = @WorkerId;
UPDATE workable.WorkQueueEntries
SET LeaseExpiresAt = NULL
WHERE WorkerId = @WorkerId;
""";
            command.Parameters.AddWithValue("@WorkerId", workerId.Value);
            await command.ExecuteNonQueryAsync();
        }

        var failed = Assert.Single(await ClaimFailed(store, "failed-null-claim", 10, systemName));
        Assert.Null(failed.Input);
        Assert.Equal(WorkerOptions.Default, failed.Options);
        Assert.Equal(WorkConfiguration.Default, failed.Configuration);
        Assert.Equal(WorkInvocationChannel.InProcess, failed.RequestContext.Origin.Channel);
        Assert.Null(failed.WorkflowProvenance);
        var warning = Assert.Single(failed.Messages);
        Assert.Equal("workable.queue_durability.legacy_failure_restored", warning.Code);
    }

    [Fact]
    public async Task ReadyClaimRestoresLegacyNullPayloadColumnsWithSafeDefaults()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var systemName = $"ready-null-payload-{Guid.NewGuid():N}";
        var workerId = WorkerId.New();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        await store.Enqueue(CreateDurableEnqueueRequest(
            WorkSystemId.New(),
            systemName,
            workerId,
            "sample.dispatch",
            $"ready-null-payload-{Guid.NewGuid():N}",
            transaction: null));

        await using (var connection = await this.OpenConnection())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
UPDATE workable.WorkEntries
SET InputJson = NULL,
    OptionsJson = NULL,
    ConfigurationJson = NULL,
    OriginJson = N'null',
    WorkflowProvenanceJson = NULL
WHERE WorkerId = @WorkerId;
""";
            command.Parameters.AddWithValue("@WorkerId", workerId.Value);
            await command.ExecuteNonQueryAsync();
        }

        var ready = Assert.Single(await ClaimReady(store, "ready-null-claim", 10, systemName));
        Assert.Null(ready.Input);
        Assert.Equal(WorkerOptions.Default, ready.Options);
        Assert.Equal(WorkConfiguration.Default, ready.Configuration);
        Assert.Equal(WorkInvocationChannel.InProcess, ready.RequestContext.Origin.Channel);
        Assert.Null(ready.WorkflowProvenance);
    }

    [Fact]
    public async Task DuplicateWorkerWithoutSubjectUsesTheSafeDiagnosticPlaceholder()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var store = new WorkableSqlServerQueueDurabilityStore(new WorkableSqlServerQueueDurabilityOptions
        {
            ConnectionString = this.ConnectionString,
            EnqueueBatchSize = 1,
        });
        var workerId = WorkerId.New();
        var request = CreateDurableEnqueueRequest(
            WorkSystemId.New(),
            $"duplicate-worker-{Guid.NewGuid():N}",
            workerId,
            "sample.dispatch",
            $"unused-{Guid.NewGuid():N}",
            transaction: null) with
        {
            Input = null,
            Idempotency = null,
        };

        await store.Enqueue(request);
        var exception = await Assert.ThrowsAsync<WorkQueueDurabilityDuplicateException>(() => store.Enqueue(request));

        Assert.Contains("<none>", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurableQueueRoundTripsExplicitProfilingCaptureModes()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var systemName = $"profiling-capture-mode-{Guid.NewGuid():N}";
        const string fullDefinitionName = "profiling-capture-mode-full";
        const string boundedDefinitionName = "profiling-capture-mode-bounded";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var systemId = WorkSystemId.New();
        var fullWorkerId = WorkerId.New();
        var boundedWorkerId = WorkerId.New();

        await store.Enqueue(CreateDurableEnqueueRequest(
            systemId,
            systemName,
            fullWorkerId,
            fullDefinitionName,
            "profiling-full",
            transaction: null,
            enableIdempotency: false,
            options: new WorkerOptions
            {
                ProfilingEnabled = true,
                ProfilingCaptureMode = WorkProfileCaptureMode.Full,
            }));
        await store.Enqueue(CreateDurableEnqueueRequest(
            systemId,
            systemName,
            boundedWorkerId,
            boundedDefinitionName,
            "profiling-bounded",
            transaction: null,
            enableIdempotency: false,
            options: new WorkerOptions
            {
                ProfilingEnabled = true,
                ProfilingCaptureMode = WorkProfileCaptureMode.Bounded,
            }));

        var claimed = await ClaimReady(
            store,
            "profiling-consumer",
            batchSize: 10,
            workSystemName: systemName);
        var byWorkerId = claimed.ToDictionary(entry => entry.Lease.WorkerId);

        Assert.Equal(WorkProfileCaptureMode.Full, byWorkerId[fullWorkerId].Options.ProfilingCaptureMode);
        Assert.True(byWorkerId[fullWorkerId].Options.HasExplicitProfilingCaptureMode);
        Assert.Equal(WorkProfileCaptureMode.Bounded, byWorkerId[boundedWorkerId].Options.ProfilingCaptureMode);
        Assert.True(byWorkerId[boundedWorkerId].Options.HasExplicitProfilingCaptureMode);
    }

    [Fact]
    public async Task WorkflowTransactionRollbackDiscardsWorkflowRunsAndDurableWorkersTogether()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var run = CreateWorkflowRun("workflow-tests", "workflow.sql.transaction.rollback");
        var workerId = WorkerId.New();

        await using (var transaction = await store.BeginWorkflowTransaction(
            new WorkflowPersistenceTransactionRequest("workflow-tests")))
        {
            await store.UpsertWorkflowRun(run, transaction);
            await store.Enqueue(CreateDurableEnqueueRequest(
                WorkSystemId.New(),
                "workflow-tests",
                workerId,
                "sample.dispatch",
                "workflow-transaction-rollback",
                transaction));
        }

        await using var connection = await this.OpenConnection();
        Assert.Equal(0, await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkflowRuns;
"""));
        Assert.Equal(0, await CountRowsForSubject(connection, "workflow-transaction-rollback"));
    }

    [Fact]
    public async Task DurableWorkflowRecoveryFailsWhenTheRegisteredDefinitionShapeChanged()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var workflowDefinitionId = WorkflowDefinitionId.New();
        const string workflowName = "workflow.sql.recovery.definition-changed";
        await using var firstProvider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.alpha"),
                    async (_, _, cancellationToken) =>
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return WorkExecutionResult.Success();
                    },
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        workflowName,
                        id: workflowDefinitionId,
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow
                        .DispatchWork("dispatch", WorkDefinition.Create("sample.alpha"))
                        .Join("join"));
            })
            .BuildServiceProvider();
        var firstRegistry = firstProvider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(firstRegistry.TryGet("workflow-tests", out var firstNamedSystem));
        var firstSystem = firstNamedSystem!;
        await firstSystem.Start();

        var handle = await StartWorkflow(firstSystem, workflowName);
        var runId = RequiredWorkflowRunId(handle);
        await TestEventually.Until(
            () => WorkflowStatus(firstSystem, runId) == WorkflowRunStatus.Running.ToString(),
            "Expected the durable workflow to start before restart.",
            timeout: TimeSpan.FromSeconds(15));
        await using (var persistedRunConnection = await this.OpenConnection())
        {
            await TestEventually.Until(
                async () => await Scalar<int>(persistedRunConnection, $"""
SELECT COUNT(*)
FROM workable.WorkflowRuns
WHERE RunId = '{runId.Value:D}';
""") == 1,
                "Expected the durable workflow run to be persisted before shutdown.",
                timeout: TimeSpan.FromSeconds(15));
            await TestEventually.Until(
                async () => await Scalar<int>(persistedRunConnection, """
SELECT COUNT(*)
FROM workable.WorkEntries
WHERE WorkSystemName = N'workflow-tests'
  AND DefinitionName = N'sample.alpha';
""") == 1,
                "Expected the durable workflow child worker to be persisted before shutdown.",
                timeout: TimeSpan.FromSeconds(15));
        }

        await StopWithTimeout(firstSystem);
        var canceled = await WaitForWorkflowCompletion(handle);
        Assert.Equal(WorkflowRunStatus.Canceled.ToString(), WorkflowCompletionStatus(canceled));

        await using var secondProvider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("workflow-tests", builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(
                    WorkDefinition.Create("sample.alpha"),
                    (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWork(
                    WorkDefinition.Create("sample.beta"),
                    (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    configuration => configuration.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)));
                builder.AddWorkflow(
                    WorkflowDefinition.Create(
                        workflowName,
                        id: workflowDefinitionId,
                        coordination: WorkflowCoordinationConfiguration.Durable),
                    workflow => workflow
                        .DispatchWork("dispatch", WorkDefinition.Create("sample.alpha"))
                        .DispatchWork("archive", WorkDefinition.Create("sample.beta"))
                        .Join("join"));
            })
            .BuildServiceProvider();
        var secondRegistry = secondProvider.GetRequiredService<IWorkSystemRegistry>();
        Assert.True(secondRegistry.TryGet("workflow-tests", out var secondNamedSystem));
        var secondSystem = secondNamedSystem!;
        await secondSystem.Start();

        await TestEventually.Until(
            () => WorkflowStatus(secondSystem, runId) == WorkflowRunStatus.Failed.ToString(),
            "Expected the changed durable workflow definition to reject recovery of the persisted run.",
            timeout: TimeSpan.FromSeconds(15));

        var snapshot = WorkflowSnapshot(secondSystem, runId)
            ?? throw new InvalidOperationException("Expected failed recovered workflow snapshot.");
        var messages = (System.Collections.IEnumerable)(snapshot.GetType().GetProperty("Messages")?.GetValue(snapshot)
            ?? throw new InvalidOperationException("Expected workflow messages."));
        Assert.Contains(
            messages.Cast<object>(),
            message => string.Equals(
                message.GetType().GetProperty("Code")?.GetValue(message)?.ToString(),
                "workable.workflow.definition_mismatch",
                StringComparison.Ordinal));

        await using var connection = await this.OpenConnection();
        Assert.Equal(1, await Scalar<int>(connection, $"""
SELECT COUNT(*)
FROM workable.WorkflowRuns
WHERE RunId = '{runId.Value:D}';
"""));

        await StopWithTimeout(secondSystem);
    }

    [Fact]
    public async Task DirectSqlClientExecutionDoesNotAppearInWorkerProfileWhenSqlServerProfilingIsNotConfigured()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-profiled-direct-command";
        using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName)
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Profiles Microsoft.Data.SqlClient command execution.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await using var connection = new SqlConnection(this.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT @Value;";
                    command.Parameters.AddWithValue("@Value", 42);

                    var value = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
                    return value == 42
                        ? WorkExecutionResult.Success()
                        : WorkExecutionResult.Failure([WorkMessage.Error("sql.value.unexpected", $"Expected 42 but received {value}.")]);
                }))
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var completion = await WaitForCompletion(await system.Queue.Enqueue(workName));

        Assert.True(completion.IsCompletedSuccessfully);
        var worker = completion.Worker ?? throw new InvalidOperationException("Expected worker snapshot.");
        var profile = worker.Profile ?? throw new InvalidOperationException("Expected worker profile.");
        Assert.DoesNotContain(
            Flatten(profile.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DirectSqlClientExecutionAppearsInWorkerProfileWhenSqlServerProfilingIsConfigured()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-profiled-direct-command";
        using var provider = new ServiceCollection()
            .AddWorkableSqlServerProfiling()
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName)
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Profiles Microsoft.Data.SqlClient command execution.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await using var connection = new SqlConnection(this.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT @Value;";
                    command.Parameters.AddWithValue("@Value", 42);

                    var value = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
                    return value == 42
                        ? WorkExecutionResult.Success()
                        : WorkExecutionResult.Failure([WorkMessage.Error("sql.value.unexpected", $"Expected 42 but received {value}.")]);
                }))
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var completion = await WaitForCompletion(await system.Queue.Enqueue(workName));

        Assert.True(completion.IsCompletedSuccessfully);
        var worker = completion.Worker ?? throw new InvalidOperationException("Expected worker snapshot.");
        var profile = worker.Profile ?? throw new InvalidOperationException("Expected worker profile.");
        var sqlNode = Assert.Single(
            Flatten(profile.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
        var contextJson = JsonSerializer.Serialize(sqlNode.Context);

        Assert.Equal("sql.client", sqlNode.Instrumentation);
        Assert.Contains("Microsoft.Data.SqlClient", contextJson, StringComparison.Ordinal);
        Assert.Contains("ExecuteScalar", contextJson, StringComparison.Ordinal);
        Assert.Contains("\"Statement\":\"SELECT @Value;\"", contextJson, StringComparison.Ordinal);
        Assert.Contains("\"ParameterCount\":1", contextJson, StringComparison.Ordinal);
        Assert.Contains("\"Name\":\"@Value\"", contextJson, StringComparison.Ordinal);
        Assert.Contains("\"Value\":42", contextJson, StringComparison.Ordinal);
        Assert.Contains("\"IsRedacted\":false", contextJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedSqlClientExecutionAddsFailureToItsSingleTimingNode()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-profiled-failed-command";
        using var provider = new ServiceCollection()
            .AddWorkableSqlServerProfiling()
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Profiles a failed Microsoft.Data.SqlClient command once.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await using var connection = new SqlConnection(this.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT * FROM workable.__profiling_missing_table;";
                    try
                    {
                        await command.ExecuteScalarAsync(cancellationToken);
                    }
                    catch (SqlException)
                    {
                        return WorkExecutionResult.Success();
                    }

                    return WorkExecutionResult.Failure([
                        WorkMessage.Error("sql.failure.expected", "The deliberately invalid statement unexpectedly succeeded."),
                    ]);
                }))
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var completion = await WaitForCompletion(await system.Queue.Enqueue(workName));

        Assert.True(completion.IsCompletedSuccessfully);
        var profile = completion.Worker?.Profile ?? throw new InvalidOperationException("Expected worker profile.");
        var nodes = Flatten(profile.Root).ToList();
        var sqlNode = Assert.Single(
            nodes,
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
        var contextJson = JsonSerializer.Serialize(sqlNode.Context);

        Assert.DoesNotContain(nodes, node => node.Label == "SQL Error");
        Assert.Contains("\"Outcome\":\"Faulted\"", contextJson, StringComparison.Ordinal);
        Assert.Contains("Microsoft.Data.SqlClient.SqlException", contextJson, StringComparison.Ordinal);
        Assert.Contains("\"MessageTruncated\":false", contextJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlProfilingUsesSharedAutomaticInstrumentationLimitAndReportsOmissions()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-profiled-automatic-limit";
        using var provider = new ServiceCollection()
            .AddWorkableSqlServerProfiling()
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName)
            .AddWorkableSystem(builder =>
            {
                builder.ConfigureProfiling(maximumAutomaticInstrumentationNodes: 1);
                builder.AddWork(
                    WorkDefinition.Create(
                        workName,
                        "Bounds automatic SQL profile nodes.",
                        defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                    async (context, input, cancellationToken) =>
                    {
                        await using var connection = new SqlConnection(this.ConnectionString);
                        await connection.OpenAsync(cancellationToken);
                        for (var value = 1; value <= 2; value++)
                        {
                            await using var command = connection.CreateCommand();
                            command.CommandText = "SELECT @Value;";
                            command.Parameters.AddWithValue("@Value", value);
                            await command.ExecuteScalarAsync(cancellationToken);
                        }

                        return WorkExecutionResult.Success();
                    });
            })
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var completion = await WaitForCompletion(await system.Queue.Enqueue(workName));

        Assert.True(completion.IsCompletedSuccessfully);
        var profile = completion.Worker?.Profile ?? throw new InvalidOperationException("Expected worker profile.");
        Assert.Single(
            Flatten(profile.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
        var summary = Assert.Single(
            Flatten(profile.Root),
            node => node.Label == "Automatic instrumentation truncated");
        Assert.Contains("sql.client", JsonSerializer.Serialize(summary.Context), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlProfilingOmitsBinaryParameterValuesFromWorkerProfile()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-profiled-full-values";
        var description = new string('x', 320);
        var payload = Enumerable.Range(0, 64)
            .Select(static index => (byte)index)
            .ToArray();
        var statement = """
            SELECT
                @Description AS Description,
                DATALENGTH(@Payload) AS PayloadLength;
            """;

        using var provider = new ServiceCollection()
            .AddWorkableSqlServerProfiling()
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName)
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Profiles Microsoft.Data.SqlClient command execution without retaining binary parameter values.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await using var connection = new SqlConnection(this.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = statement;
                    command.Parameters.AddWithValue("@Description", description);
                    command.Parameters.Add("@Payload", SqlDbType.VarBinary, payload.Length).Value = payload;

                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    await reader.ReadAsync(cancellationToken);
                    var payloadLength = reader.GetInt32(reader.GetOrdinal("PayloadLength"));

                    return payloadLength == payload.Length
                        ? WorkExecutionResult.Success()
                        : WorkExecutionResult.Failure([WorkMessage.Error("sql.payload.unexpected", $"Expected {payload.Length} but received {payloadLength}.")]);
                }))
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var completion = await WaitForCompletion(await system.Queue.Enqueue(workName));

        Assert.True(completion.IsCompletedSuccessfully);
        var worker = completion.Worker ?? throw new InvalidOperationException("Expected worker snapshot.");
        var profile = worker.Profile ?? throw new InvalidOperationException("Expected worker profile.");
        var sqlNode = Assert.Single(
            Flatten(profile.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
        var contextJson = JsonSerializer.Serialize(sqlNode.Context);

        Assert.Contains($"\"Statement\":{JsonSerializer.Serialize(statement)}", contextJson, StringComparison.Ordinal);
        Assert.Contains($"\"Value\":{JsonSerializer.Serialize(description)}", contextJson, StringComparison.Ordinal);
        Assert.Contains($"\"Value\":{JsonSerializer.Serialize("<binary omitted>")}", contextJson, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(payload), contextJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlProfilingBoundsLargeStatementsAndOmitsBinaryParameterValues()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-profiled-bounded-values";
        var text = new string('t', 8_000);
        var payload = Enumerable.Range(0, 2_048).Select(static index => (byte)index).ToArray();
        var statement = "SELECT LEN(@Text), DATALENGTH(@Payload); --" + new string('s', 40_000);
        using var provider = new ServiceCollection()
            .AddWorkableSqlServerProfiling()
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Bounds large SQL profile context values.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await using var connection = new SqlConnection(this.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = statement;
                    command.Parameters.AddWithValue("@Text", text);
                    command.Parameters.Add("@Payload", SqlDbType.VarBinary, payload.Length).Value = payload;
                    await command.ExecuteScalarAsync(cancellationToken);
                    return WorkExecutionResult.Success();
                }))
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var completion = await WaitForCompletion(await system.Queue.Enqueue(workName));

        Assert.True(completion.IsCompletedSuccessfully);
        var sqlNode = Assert.Single(
            Flatten(completion.Worker!.Profile!.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(sqlNode.Context));
        var root = json.RootElement;
        var parameters = root.GetProperty("Parameters").EnumerateArray().ToArray();
        var textParameter = Assert.Single(parameters, parameter => parameter.GetProperty("Name").GetString() == "@Text");
        var binaryParameter = Assert.Single(parameters, parameter => parameter.GetProperty("Name").GetString() == "@Payload");

        Assert.True(root.GetProperty("StatementTruncated").GetBoolean());
        Assert.Equal(8_192, root.GetProperty("Statement").GetString()!.Length);
        Assert.True(textParameter.GetProperty("IsTruncated").GetBoolean());
        Assert.Equal(1_024, textParameter.GetProperty("Value").GetString()!.Length);
        Assert.False(binaryParameter.GetProperty("IsTruncated").GetBoolean());
        Assert.Equal("<binary omitted>", binaryParameter.GetProperty("Value").GetString());
    }

    [Fact]
    public async Task SqlProfilingFinalizesOutstandingCommandsBeforePublishingProfileSnapshot()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-profiled-outstanding-command";
        await using var pendingConnection = new SqlConnection(this.ConnectionString);
        await using var pendingCommand = pendingConnection.CreateCommand();
        pendingCommand.CommandText = "WAITFOR DELAY '00:00:01'; SELECT 1;";
        Task<object?>? pendingExecution = null;
        using var provider = new ServiceCollection()
            .AddWorkableSqlServerProfiling()
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Finalizes an outstanding SQL profile timing.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await pendingConnection.OpenAsync(cancellationToken);
                    pendingExecution = pendingCommand.ExecuteScalarAsync(CancellationToken.None);
                    return WorkExecutionResult.Success();
                }))
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var completion = await WaitForCompletion(await system.Queue.Enqueue(workName));
        var sqlNode = Assert.Single(
            Flatten(completion.Worker!.Profile!.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
        var beforeCompletion = JsonSerializer.Serialize(sqlNode.Context);

        Assert.Contains("\"Outcome\":\"Incomplete\"", beforeCompletion, StringComparison.Ordinal);
        await (pendingExecution ?? throw new InvalidOperationException("Expected pending SQL execution."));
        Assert.Equal(beforeCompletion, JsonSerializer.Serialize(sqlNode.Context));
    }

    [Fact]
    public async Task ObviousSecretSqlParametersAreRedactedInWorkerProfile()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-profiled-secret-parameter";
        const string secretValue = "super-secret-value";
        using var provider = new ServiceCollection()
            .AddWorkableSqlServerProfiling()
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName)
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Profiles Microsoft.Data.SqlClient command execution with secret-like parameters redacted.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await using var connection = new SqlConnection(this.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT LEN(@Password);";
                    command.Parameters.AddWithValue("@Password", secretValue);

                    var length = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
                    return length == secretValue.Length
                        ? WorkExecutionResult.Success()
                        : WorkExecutionResult.Failure([WorkMessage.Error("sql.value.unexpected", $"Expected {secretValue.Length} but received {length}.")]);
                }))
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var completion = await WaitForCompletion(await system.Queue.Enqueue(workName));

        Assert.True(completion.IsCompletedSuccessfully);
        var worker = completion.Worker ?? throw new InvalidOperationException("Expected worker snapshot.");
        var profile = worker.Profile ?? throw new InvalidOperationException("Expected worker profile.");
        var sqlNode = Assert.Single(
            Flatten(profile.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
        var contextJson = JsonSerializer.Serialize(sqlNode.Context);

        Assert.Contains("\"Name\":\"@Password\"", contextJson, StringComparison.Ordinal);
        Assert.Contains("\\u003Credacted\\u003E", contextJson, StringComparison.Ordinal);
        Assert.Contains("\"IsRedacted\":true", contextJson, StringComparison.Ordinal);
        Assert.DoesNotContain(secretValue, contextJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectSqlClientExecutionAppearsInWorkerProfileWhenSqlServerProfilingStartsAfterSqlClientHasInitialized()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await using (var connection = await this.OpenConnection())
        {
            Assert.Equal(1, await Scalar<int>(connection, "SELECT 1;"));
        }

        const string workName = "sql-profiled-direct-command-existing-listener";
        using var provider = new ServiceCollection()
            .AddWorkableSqlServerProfiling()
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName)
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Profiles Microsoft.Data.SqlClient command execution after SqlClient already initialized.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await using var connection = new SqlConnection(this.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT @Value;";
                    command.Parameters.AddWithValue("@Value", 42);

                    var value = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
                    return value == 42
                        ? WorkExecutionResult.Success()
                        : WorkExecutionResult.Failure([WorkMessage.Error("sql.value.unexpected", $"Expected 42 but received {value}.")]);
                }))
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        var completion = await WaitForCompletion(await system.Queue.Enqueue(workName));

        Assert.True(completion.IsCompletedSuccessfully);
        var worker = completion.Worker ?? throw new InvalidOperationException("Expected worker snapshot.");
        var profile = worker.Profile ?? throw new InvalidOperationException("Expected worker profile.");
        Assert.Contains(
            Flatten(profile.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SqlProfilingTracksOnlyTheOwningSystemWhenMultipleSystemsAreStarted()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-profiled-direct-command-multi-system";
        using var provider = new ServiceCollection()
            .AddWorkableSqlServerProfiling()
            .AddWorkableSystem("alpha", builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Profiles Microsoft.Data.SqlClient command execution for the owning system only.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await using var connection = new SqlConnection(this.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT @Value;";
                    command.Parameters.AddWithValue("@Value", 42);

                    var value = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
                    return value == 42
                        ? WorkExecutionResult.Success()
                        : WorkExecutionResult.Failure([WorkMessage.Error("sql.value.unexpected", $"Expected 42 but received {value}.")]);
                }))
            .AddWorkableSystem("beta", builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Profiles Microsoft.Data.SqlClient command execution for the owning system only.",
                    defaultOptions: new WorkerOptions(ProfilingEnabled: true)),
                async (context, input, cancellationToken) =>
                {
                    await using var connection = new SqlConnection(this.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT @Value;";
                    command.Parameters.AddWithValue("@Value", 7);

                    var value = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
                    return value == 7
                        ? WorkExecutionResult.Success()
                        : WorkExecutionResult.Failure([WorkMessage.Error("sql.value.unexpected", $"Expected 7 but received {value}.")]);
                }))
            .BuildServiceProvider();

        var registry = provider.GetRequiredService<IWorkSystemRegistry>();
        var systems = registry.Systems.ToDictionary(system => system.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        await using var alpha = systems["alpha"];
        await using var beta = systems["beta"];

        await alpha.Start();
        await beta.Start();

        var alphaCompletion = await WaitForCompletion(await alpha.Queue.Enqueue(workName));
        var betaCompletion = await WaitForCompletion(await beta.Queue.Enqueue(workName));

        Assert.True(alphaCompletion.IsCompletedSuccessfully);
        Assert.True(betaCompletion.IsCompletedSuccessfully);

        var alphaProfile = alphaCompletion.Worker?.Profile ?? throw new InvalidOperationException("Expected alpha worker profile.");
        var betaProfile = betaCompletion.Worker?.Profile ?? throw new InvalidOperationException("Expected beta worker profile.");

        Assert.Single(
            Flatten(alphaProfile.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
        Assert.Single(
            Flatten(betaProfile.Root),
            node => node.MetricType == WorkProfileMetricType.Timing &&
                node.Label.StartsWith("SQL ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DurableQueueRetainsImplicitNonProductionProfilingWhenQueueOptionsOnlyOverrideConfiguration()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-durable-dev-default-profiling";
        using var provider = new ServiceCollection()
            .AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development))
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName)
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(
                    workName,
                    "Uses durable queueing with inherited non-production profiling."),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                configuration => configuration.QueueDurably()))
            .BuildServiceProvider();
        await using var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();

        Assert.True(system.Catalog.TryGet(workName, out var definition));

        var completion = await WaitForCompletion(await system.Queue.Enqueue(
            workName,
            options: new WorkerOptions(definition.Configuration)));

        Assert.True(completion.IsCompletedSuccessfully);
        var worker = completion.Worker ?? throw new InvalidOperationException("Expected worker snapshot.");
        Assert.True(worker.Options.ProfilingEnabled);
        Assert.NotNull(worker.Profile);
    }

    [Fact]
    public async Task DurableIdempotentQueueWritesOneCombinedEntryAndRejectsDuplicate()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var system = this.CreateSystem(
            "sql-durable-idempotent",
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration
                .QueueDurably()
                .CoordinatePersistently().RejectDuplicateSubjects()
                .DoNotStart());
        await system.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "combined"));
        var first = await system.Queue.Enqueue("sql-durable-idempotent", input);
        var duplicate = await system.Queue.Enqueue("sql-durable-idempotent", input);

        await using var connection = await this.OpenConnection();
        var combinedRows = await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkEntries entries
INNER JOIN workable.WorkQueueEntries queue
    ON queue.WorkerId = entries.WorkerId
WHERE entries.SubjectType = N'order'
  AND entries.SubjectValue = N'combined'
  AND entries.HasIdempotencyReservation = 1;
""");

        await system.Stop();

        Assert.True(first.QueueOutcome.IsAccepted);
        Assert.False(duplicate.QueueOutcome.IsAccepted);
        Assert.Equal(1, combinedRows);
        Assert.Contains(duplicate.QueueOutcome.Messages, message => message.Code == "workable.queue_durability.duplicate");
    }

    [Fact]
    public async Task DurableQueueWithoutIdempotencyWritesDurableRowOnly()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var system = this.CreateSystem(
            "sql-durable-without-idempotency",
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration.QueueDurably().DoNotStart());
        await system.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "durable-no-idempotency"));
        var handle = await system.Queue.Enqueue("sql-durable-without-idempotency", input);

        await using var connection = await this.OpenConnection();
        var durableOnlyRows = await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkEntries entries
INNER JOIN workable.WorkQueueEntries queue
    ON queue.WorkerId = entries.WorkerId
WHERE entries.SubjectType = N'order'
  AND entries.SubjectValue = N'durable-no-idempotency'
  AND entries.HasIdempotencyReservation = 0
  AND queue.HasPersistentConcurrency = 0;
""");

        await system.Stop();

        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.Equal(1, durableOnlyRows);
    }

    [Fact]
    public async Task DurableQueueWithPersistentConcurrencyWritesClaimMetadata()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var system = this.CreateSystem(
            "sql-durable-persistent-concurrency-metadata",
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration
                .QueueDurably()
                .LimitConcurrency(
                    maximumCapacity: 1,
                    blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                    limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart)
                .DoNotStart());
        await system.Start();

        var handle = await system.Queue.Enqueue("sql-durable-persistent-concurrency-metadata");

        await using var connection = await this.OpenConnection();
        var durableConcurrencyRows = await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkQueueEntries
WHERE DefinitionName = N'sql-durable-persistent-concurrency-metadata'
  AND HasPersistentConcurrency = 1
  AND ConcurrencyScope = N'PerDefinition'
  AND ConcurrencyMaximumCapacity = 1;
""");

        await system.Stop();

        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.Equal(1, durableConcurrencyRows);
    }

    [Fact]
    public async Task ConcurrentNonTransactionalStoreEnqueuesPersistDurableRows()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const int rowCount = 96;
        const string systemName = "sql-store-batched-enqueue-system";
        const string definitionName = "sql-store-batched-enqueue";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var systemId = WorkSystemId.New();
        var requests = Enumerable.Range(0, rowCount)
            .Select(index => CreateDurableEnqueueRequest(
                systemId,
                systemName,
                WorkerId.New(),
                definitionName,
                $"batched-store-{index}",
                transaction: null,
                enableIdempotency: false))
            .ToArray();

        await Task.WhenAll(requests.Select(request => store.Enqueue(request)));

        await using var connection = await this.OpenConnection();
        var persistedRows = await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkEntries entries
INNER JOIN workable.WorkQueueEntries queue
    ON queue.WorkerId = entries.WorkerId
WHERE entries.WorkSystemName = N'sql-store-batched-enqueue-system'
  AND entries.DefinitionName = N'sql-store-batched-enqueue'
  AND entries.HasIdempotencyReservation = 0;
""");

        Assert.Equal(rowCount, persistedRows);
    }

    [Fact]
    public async Task ConcurrentBatchedStoreEnqueuePreservesDuplicateSubjectRejection()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string systemName = "sql-store-batched-duplicate-system";
        const string definitionName = "sql-store-batched-duplicate";
        const string subjectValue = "batched-store-duplicate";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var systemId = WorkSystemId.New();
        var requests = Enumerable.Range(0, 2)
            .Select(_ => CreateDurableEnqueueRequest(
                systemId,
                systemName,
                WorkerId.New(),
                definitionName,
                subjectValue,
                transaction: null,
                enableIdempotency: true))
            .ToArray();

        var results = await Task.WhenAll(requests.Select(async request =>
        {
            try
            {
                await store.Enqueue(request);
                return (Exception?)null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }));

        await using var connection = await this.OpenConnection();
        var persistedRows = await CountRowsForSubject(connection, subjectValue);

        Assert.Equal(1, results.Count(static exception => exception is null));
        Assert.Single(results.OfType<WorkQueueDurabilityDuplicateException>());
        Assert.Equal(1, persistedRows);
    }

    [Fact]
    public async Task CanceledPendingBatchIsDiscardedWithoutOpeningSqlConnection()
    {
        var store = new WorkableSqlServerQueueDurabilityStore(new WorkableSqlServerQueueDurabilityOptions
        {
            ConnectionString = "Server=invalid.invalid;Initial Catalog=unused;User ID=unused;Password=unused;TrustServerCertificate=true",
            EnqueueBatchSize = 32,
            EnqueueBatchWindow = TimeSpan.FromMinutes(1),
        });
        using var cancellation = new CancellationTokenSource();
        var request = CreateDurableEnqueueRequest(
            WorkSystemId.New(),
            "canceled-batch",
            WorkerId.New(),
            "sample.dispatch",
            "canceled-batch",
            transaction: null);

        var enqueue = store.Enqueue(request, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enqueue);

        var flush = (Task)typeof(WorkableSqlServerQueueDurabilityStore)
            .GetMethod("FlushEnqueueBatch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(store, null)!;
        await flush;
        var emptyFlush = (Task)typeof(WorkableSqlServerQueueDurabilityStore)
            .GetMethod("FlushEnqueueBatch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(store, null)!;
        await emptyFlush;
    }

    [Fact]
    public async Task PersistenceBackedIdempotencyWithoutDurabilityWritesReservationOnly()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = this.CreateSystem(
            "sql-idempotency-only",
            async (_, _, cancellationToken) =>
            {
                await release.Task.WaitAsync(cancellationToken);
                return WorkExecutionResult.Success();
            },
            configuration => configuration.CoordinatePersistently().RejectDuplicateSubjects());
        await system.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "reservation-only"));
        var first = await system.Queue.Enqueue("sql-idempotency-only", input);
        await WaitForWorkerState(system, RequiredWorkerId(first), WorkerState.Running);
        var duplicate = await system.Queue.Enqueue("sql-idempotency-only", input);

        await using var connection = await this.OpenConnection();
        var reservationRows = await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkEntries
WHERE SubjectType = N'order'
  AND SubjectValue = N'reservation-only'
  AND HasIdempotencyReservation = 1;
""");

        release.SetResult();
        await first.WaitForCompletion();
        await WaitForEntryCount(connection, "reservation-only", 0);
        await system.Stop();

        Assert.True(first.QueueOutcome.IsAccepted);
        Assert.False(duplicate.QueueOutcome.IsAccepted);
        Assert.Equal(1, reservationRows);
        Assert.Contains(duplicate.QueueOutcome.Messages, message => message.Code == "workable.idempotency.duplicate_subject");
    }

    [Fact]
    public async Task PersistenceBackedIdempotencyWithoutDurabilityRejectsExistingTransaction()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = this.CreateSystem(
            "sql-idempotency-only-existing-transaction",
            (_, _, _) =>
            {
                ran.TrySetResult();
                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration.CoordinatePersistently().RejectDuplicateSubjects());
        await system.Start();

        await using var connection = await this.OpenConnection();
        await using var transaction = await connection.BeginTransactionAsync();
        var options = WorkerOptions.Default.WithSqlServerQueueDurabilityTransaction(connection, transaction);
        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "idempotency-only-transaction"));

        var handle = await system.Queue.Enqueue("sql-idempotency-only-existing-transaction", input, options);
        await transaction.RollbackAsync();

        var reservationRows = await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkEntries
WHERE SubjectType = N'order'
  AND SubjectValue = N'idempotency-only-transaction';
""");

        await system.Stop();

        Assert.False(handle.QueueOutcome.IsAccepted);
        Assert.Null(handle.WorkerId);
        Assert.False(ran.Task.IsCompleted);
        Assert.Equal(0, reservationRows);
        Assert.Contains(handle.QueueOutcome.Messages, message => message.Code == "workable.idempotency.persistence_transaction_requires_durable_queue");
    }

    [Fact]
    public async Task DurableQueueUsingExistingTransactionStartsPromptlyWhenNotifiedAfterCommit()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = this.CreateSystem(
            "sql-existing-transaction",
            (_, _, _) =>
            {
                ran.TrySetResult();
                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration.QueueDurably().ReturnAfterCompleted());
        await system.Start();

        await using var connection = await this.OpenConnection();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var options = WorkerOptions.Default.WithSqlServerQueueDurabilityTransaction(connection, transaction);
        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "transactional"));

        var handle = await system.Queue.Enqueue("sql-existing-transaction", input, options).WaitAsync(TimeSpan.FromSeconds(5));
        await using (var visibilityConnection = await this.OpenConnection())
        {
            Assert.Equal(0, await CountReadableRowsForSubject(visibilityConnection, "transactional"));
        }

        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.False(ran.Task.IsCompleted);
        Assert.Null(await system.Query.Worker(RequiredWorkerId(handle)));

        await transaction.CommitAsync();
        system.Queue.NotifyDurableWorkAvailable();

        await WaitWithTimeout(ran.Task);
        var completion = await WaitForCompletion(handle);
        await system.Stop();

        Assert.True(ran.Task.IsCompleted);
        Assert.True(completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task DurableQueueCommitsWithCallerBusinessDataInSameTransaction()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string orderId = "business-transaction";
        const string payload = "invoice-ready";
        await using (var setupConnection = await this.OpenConnection())
        {
            await Execute(setupConnection, """
CREATE TABLE dbo.BusinessOrders
(
    OrderId nvarchar(64) NOT NULL CONSTRAINT PK_BusinessOrders PRIMARY KEY,
    Payload nvarchar(64) NOT NULL
);
""");
        }

        var observedPayload = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = this.CreateSystem(
            "sql-business-transaction",
            async (_, _, cancellationToken) =>
            {
                await using var readConnection = new SqlConnection(this.ConnectionString);
                await readConnection.OpenAsync(cancellationToken);
                await using var readCommand = readConnection.CreateCommand();
                readCommand.CommandText = """
SELECT Payload
FROM dbo.BusinessOrders
WHERE OrderId = @OrderId;
""";
                readCommand.Parameters.AddWithValue("@OrderId", orderId);

                var value = await readCommand.ExecuteScalarAsync(cancellationToken);
                if (value is string businessPayload)
                {
                    observedPayload.TrySetResult(businessPayload);
                    return WorkExecutionResult.Success();
                }

                return WorkExecutionResult.Failure(
                    [WorkMessage.Error("business.missing", "Business data was not visible to durable work.")]);
            },
            configuration => configuration.QueueDurably());
        await system.Start();

        await using var connection = await this.OpenConnection();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var businessCommand = connection.CreateCommand())
        {
            businessCommand.Transaction = transaction;
            businessCommand.CommandText = """
INSERT INTO dbo.BusinessOrders (OrderId, Payload)
VALUES (@OrderId, @Payload);
""";
            businessCommand.Parameters.AddWithValue("@OrderId", orderId);
            businessCommand.Parameters.AddWithValue("@Payload", payload);
            await businessCommand.ExecuteNonQueryAsync();
        }

        var options = WorkerOptions.Default.WithSqlServerQueueDurabilityTransaction(connection, transaction);
        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", orderId));

        var handle = await system.Queue.Enqueue("sql-business-transaction", input, options);
        await using (var visibilityConnection = await this.OpenConnection())
        {
            Assert.Equal(0, await CountReadableRowsForSubject(visibilityConnection, orderId));
        }

        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.False(observedPayload.Task.IsCompleted);
        Assert.Null(await system.Query.Worker(RequiredWorkerId(handle)));

        await transaction.CommitAsync();

        var completion = await WaitForCompletion(handle);
        var seenPayload = await WaitWithTimeout(observedPayload.Task);
        await system.Stop();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(payload, seenPayload);
    }

    [Fact]
    public async Task DurableCompletionCommitsBusinessDataAndDeletesQueueRowInSameTransaction()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string orderId = "durable-complete-business";
        const string payload = "packed";
        await using (var setupConnection = await this.OpenConnection())
        {
            await Execute(setupConnection, """
CREATE TABLE dbo.DurableCompletionOrders
(
    OrderId nvarchar(64) NOT NULL CONSTRAINT PK_DurableCompletionOrders PRIMARY KEY,
    Payload nvarchar(64) NOT NULL
);
""");
        }

        var system = this.CreateSystem(
            "sql-durable-complete-business",
            async (context, _, cancellationToken) =>
            {
                await using var connection = await this.OpenConnection();
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
INSERT INTO dbo.DurableCompletionOrders (OrderId, Payload)
VALUES (@OrderId, @Payload);
""";
                AddParameter(command, "@OrderId", orderId);
                AddParameter(command, "@Payload", payload);
                await command.ExecuteNonQueryAsync(cancellationToken);
                await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return WorkExecutionResult.Success();
            },
            configuration => configuration.QueueDurably().CompleteDurably());
        await system.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", orderId));
        var handle = await system.Queue.Enqueue("sql-durable-complete-business", input);
        var completion = await WaitForCompletion(handle);

        await using var verification = await this.OpenConnection();
        await WaitForEntryCount(verification, orderId, 0);
        var businessPayload = await Scalar<string>(verification, $"""
SELECT Payload
FROM dbo.DurableCompletionOrders
WHERE OrderId = N'{Escape(orderId)}';
""");
        await system.Stop();

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(payload, businessPayload);
    }

    [Fact]
    public async Task DurableCompletionRollsBackBusinessDataWhenExecutionFails()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string orderId = "durable-complete-rollback";
        await using (var setupConnection = await this.OpenConnection())
        {
            await Execute(setupConnection, """
CREATE TABLE dbo.DurableCompletionRollbackOrders
(
    OrderId nvarchar(64) NOT NULL CONSTRAINT PK_DurableCompletionRollbackOrders PRIMARY KEY
);
""");
        }

        var system = this.CreateSystem(
            "sql-durable-complete-rollback",
            async (context, _, cancellationToken) =>
            {
                await using var connection = await this.OpenConnection();
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
INSERT INTO dbo.DurableCompletionRollbackOrders (OrderId)
VALUES (@OrderId);
""";
                AddParameter(command, "@OrderId", orderId);
                await command.ExecuteNonQueryAsync(cancellationToken);
                var failure = WorkExecutionResult.Failure(
                    [WorkMessage.Error("business.failed", "Business work failed.")]);
                await Assert.ThrowsAsync<ArgumentException>("result", () =>
                    context.CompleteDurablyWithSqlServerTransaction(connection, transaction, failure, cancellationToken));
                await transaction.RollbackAsync(CancellationToken.None);
                return failure;
            },
            configuration => configuration.QueueDurably().CompleteDurably());
        await system.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", orderId));
        var handle = await system.Queue.Enqueue("sql-durable-complete-rollback", input);
        var completion = await WaitForCompletion(handle);

        await using var verification = await this.OpenConnection();
        await WaitForFailedEntryRetained(verification, orderId);
        var businessRows = await Scalar<int>(verification, $"""
SELECT COUNT(*)
FROM dbo.DurableCompletionRollbackOrders
WHERE OrderId = N'{Escape(orderId)}';
""");
        await system.Stop();

        Assert.Equal(WorkCompletionStatus.Failed, completion.Status);
        Assert.Contains(completion.Messages, message => message.Code == "business.failed");
        Assert.Equal(0, businessRows);
    }

    [Fact]
    public async Task DurableQueueUsingExistingTransactionWithQuotedIdentifierOffDequeuesAfterCommit()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = this.CreateSystem(
            "sql-quoted-identifier-off",
            (_, _, _) =>
            {
                ran.TrySetResult();
                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration.QueueDurably());
        await system.Start();

        await using var connection = await this.OpenConnection();
        await Execute(connection, """
SET QUOTED_IDENTIFIER OFF;
SET ANSI_NULLS OFF;
SET NUMERIC_ROUNDABORT ON;
""");
        var callerOptions = await Scalar<int>(connection, "SELECT @@OPTIONS");
        await using var transaction = await connection.BeginTransactionAsync();
        var options = WorkerOptions.Default.WithSqlServerQueueDurabilityTransaction(connection, transaction);
        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "quoted-identifier-off"));

        var handle = await system.Queue.Enqueue("sql-quoted-identifier-off", input, options);
        await transaction.CommitAsync();
        Assert.Equal(callerOptions, await Scalar<int>(connection, "SELECT @@OPTIONS"));

        var completion = await WaitForCompletion(handle);
        await system.Stop();

        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.True(ran.Task.IsCompleted);
        Assert.True(completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task DurableQueueUsingExistingTransactionRollbackLeavesNoWorkerOrRow()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = this.CreateSystem(
            "sql-existing-transaction-rollback",
            (_, _, _) =>
            {
                ran.TrySetResult();
                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration.QueueDurably().ReturnAfterStarted());
        await system.Start();

        await using var connection = await this.OpenConnection();
        await using var transaction = await connection.BeginTransactionAsync();
        var options = WorkerOptions.Default.WithSqlServerQueueDurabilityTransaction(connection, transaction);
        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "rollback"));

        var handle = await system.Queue.Enqueue("sql-existing-transaction-rollback", input, options).WaitAsync(TimeSpan.FromSeconds(5));
        var workerId = RequiredWorkerId(handle);
        await using (var visibilityConnection = await this.OpenConnection())
        {
            Assert.Equal(0, await CountReadableRowsForSubject(visibilityConnection, "rollback"));
        }

        await transaction.RollbackAsync();

        var claimAttempts = system.Diagnostics.Durability.ClaimAttemptCount;
        system.Queue.NotifyDurableWorkAvailable();
        await TestEventually.Until(
            () => system.Diagnostics.Durability.ClaimAttemptCount > claimAttempts,
            "Expected the explicit durable queue notification to trigger an empty claim after rollback.",
            timeout: TimeSpan.FromSeconds(2));

        var rows = await CountRowsForSubject(connection, "rollback");
        await system.Stop();

        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.False(ran.Task.IsCompleted);
        Assert.Null(await system.Query.Worker(workerId));
        Assert.Equal(0, rows);
    }

    [Fact]
    public async Task DurableQueueReplaysAcrossRestartUsingStableNames()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-restart-durable";
        var firstSystem = this.CreateSystem(
            workName,
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration.QueueDurably());
        await firstSystem.Start();

        await using var connection = await this.OpenConnection();
        await using var transaction = await connection.BeginTransactionAsync();
        var options = WorkerOptions.Default.WithSqlServerQueueDurabilityTransaction(connection, transaction);
        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "restart"));

        var handle = await firstSystem.Queue.Enqueue(workName, input, options);
        var workerId = RequiredWorkerId(handle);
        await firstSystem.Stop();
        await transaction.CommitAsync();

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSystem = this.CreateSystem(
            workName,
            (_, _, _) =>
            {
                ran.TrySetResult();
                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration.QueueDurably());

        await secondSystem.Start();
        await WaitWithTimeout(ran.Task);
        var replayed = await secondSystem.Query.Worker(workerId);
        await secondSystem.Stop();

        Assert.NotNull(replayed);
        Assert.Equal(workName, replayed.DefinitionName);
    }

    [Fact]
    public async Task PersistenceBackedIdempotencyRejectsDuplicateAcrossRestart()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-idempotency-restart";
        var firstSystem = this.CreateSystem(
            workName,
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration
                .CoordinatePersistently().RejectDuplicateSubjects()
                .DoNotStart());
        await firstSystem.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "idempotency-restart"));
        var first = await firstSystem.Queue.Enqueue(workName, input);
        await firstSystem.Stop();

        var secondSystem = this.CreateSystem(
            workName,
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration
                .CoordinatePersistently().RejectDuplicateSubjects()
                .DoNotStart());
        await secondSystem.Start();

        var duplicate = await secondSystem.Queue.Enqueue(workName, input);
        await secondSystem.Stop();

        Assert.True(first.QueueOutcome.IsAccepted);
        Assert.False(duplicate.QueueOutcome.IsAccepted);
        Assert.Contains(duplicate.QueueOutcome.Messages, message => message.Code == "workable.idempotency.duplicate_subject");
    }

    [Fact]
    public async Task DurableIdempotencyIsIsolatedByWorkSystemName()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-shared-work-name";
        var registry = this.CreateRegistry(
            services => services
                .AddWorkableSystem(builder => builder.AddWork(
                    WorkDefinition.Create(workName, "Default system shared durable work."),
                    (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    configuration => configuration
                        .QueueDurably()
                        .CoordinatePersistently().RejectDuplicateSubjects()
                        .DoNotStart()))
                .AddWorkableSystem("background", builder => builder.AddWork(
                    WorkDefinition.Create(workName, "Named system shared durable work."),
                    (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    configuration => configuration
                        .QueueDurably()
                        .CoordinatePersistently().RejectDuplicateSubjects()
                        .DoNotStart())));
        var defaultSystem = registry.Default;
        Assert.True(registry.TryGet("background", out var backgroundSystem));

        await defaultSystem.Start();
        await backgroundSystem.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "shared"));
        var defaultHandle = await defaultSystem.Queue.Enqueue(workName, input);
        var backgroundHandle = await backgroundSystem.Queue.Enqueue(workName, input);
        var defaultDuplicate = await defaultSystem.Queue.Enqueue(workName, input);

        await using var connection = await this.OpenConnection();
        var rows = await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkEntries
WHERE SubjectValue = N'shared';
""");
        var defaultRows = await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkEntries
WHERE WorkSystemName = N'default'
  AND DefinitionName = N'sql-shared-work-name'
  AND SubjectValue = N'shared';
""");
        var backgroundRows = await Scalar<int>(connection, """
SELECT COUNT(*)
FROM workable.WorkEntries
WHERE WorkSystemName = N'background'
  AND DefinitionName = N'sql-shared-work-name'
  AND SubjectValue = N'shared';
""");

        await backgroundSystem.Stop();
        await defaultSystem.Stop();

        Assert.True(defaultHandle.QueueOutcome.IsAccepted);
        Assert.True(backgroundHandle.QueueOutcome.IsAccepted);
        Assert.False(defaultDuplicate.QueueOutcome.IsAccepted);
        Assert.Equal(2, rows);
        Assert.Equal(1, defaultRows);
        Assert.Equal(1, backgroundRows);
    }

    [Fact]
    public async Task DurableQueueDeletesRowAfterCompletion()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var system = this.CreateSystem(
            "sql-final-delete",
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            configuration => configuration.QueueDurably());
        await system.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "final-delete"));
        var handle = await system.Queue.Enqueue("sql-final-delete", input);
        var completion = await WaitForCompletion(handle);

        await using var connection = await this.OpenConnection();
        await WaitForEntryCount(connection, "final-delete", 0);
        await system.Stop();

        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.True(completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task DurableQueueRetainsFailedRowUntilCancelOrComplete()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var system = this.CreateSystem(
            "sql-failed-retention",
            (_, _, _) => Task.FromResult(WorkExecutionResult.Failure(
                [WorkMessage.Error("sql.failed", "Failed durable work.")])),
            configuration => configuration.QueueDurably());
        await system.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "failed-retention"));
        var handle = await system.Queue.Enqueue("sql-failed-retention", input);
        var workerId = RequiredWorkerId(handle);
        var completion = await WaitForCompletion(handle);

        await using var connection = await this.OpenConnection();
        await WaitForFailedEntryRetained(connection, "failed-retention");
        var failed = await system.Query.Worker(workerId);
        Assert.NotNull(failed);
        var cancel = await system.Workers.Execute(new WorkerVersion(workerId, failed.Revision), WorkAction.Cancel);
        await WaitForEntryCount(connection, "failed-retention", 0);
        await system.Stop();

        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.Equal(WorkCompletionStatus.Failed, completion.Status);
        Assert.True(cancel.IsAccepted);
    }

    [Fact]
    public async Task LifecycleSqlRestartRequiresApprovalAndResumesWithSavedProgress()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-reviewed";
        const string subject = "order-review";
        static void Configure(IWorkConfigurationBuilder config)
            => config.QueueDurably().RequireApproval().EnableCheckpoints().EnableSuspensions()
                .LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                    limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
        var first = this.CreateSystem(workName, (context, _, _) =>
        {
            context.Suspend("Verify row 23", 23);
            return Task.FromResult(WorkExecutionResult.Success());
        }, Configure);
        await first.Start();
        var requester = await first.CreateSession(WorkRequestContext.Create(WorkInvocationChannel.InProcess,
            new WorkActor("maker"), description: "Process order", isAuthenticated: true));
        var reviewer = WorkRequestContext.Create(WorkInvocationChannel.InProcess, new WorkActor("approver"), isAuthenticated: true);
        var handle = await requester.Queue.Enqueue(workName, WorkInput.Empty.WithSubject(new WorkSubjectId("order", subject)));
        var id = RequiredWorkerId(handle);
        var pending = await WaitForCompletion(handle);
        Assert.Equal(WorkCompletionStatus.Suspended, pending.Status);
        var session = await first.CreateSession(reviewer);
        Assert.True((await session.Workers.Execute(pending.Worker!.Version,
            new WorkerActionRequest(WorkAction.Approve, "Reviewed order"))).IsAccepted);
        await WaitForWorkerState(first, id, WorkerState.Suspended);
        var suspended = await first.Query.Worker(id);
        Assert.Equal("Verify row 23", suspended!.Suspension!.Details);
        await first.Stop();
        await using var connection = await this.OpenConnection();
        await ExpireLease(connection, subject);

        var second = this.CreateSystem(workName, async (context, _, token) =>
        {
            Assert.Equal(23, await context.Checkpoints.Load<int>(token));
            Assert.Equal("Verified", context.Resolution?.Response);
            return WorkExecutionResult.Success();
        }, Configure);
        await second.Start();
        await WaitForWorkerState(second, id, WorkerState.Suspended);
        var restored = await second.Query.Worker(id);
        Assert.Equal(suspended.Suspension, restored!.Suspension);
        var actor = await second.CreateSession(reviewer);
        Assert.True((await actor.Workers.Execute(restored.Version, new WorkerActionRequest(WorkAction.Resolve, "Verified"))).IsAccepted);
        await WaitForWorkerState(second, id, WorkerState.Completed);
        await WaitForEntryCount(connection, subject, 0);
        var row = Assert.Single(await actor.Workers.ApprovalHistory(id));
        Assert.Equal("maker", row.Requester.Id);
        Assert.Equal("Reviewed order", row.Reason);
        Assert.Equal("Process order", row.Justification);
        await second.Stop();
    }

    [Fact]
    public async Task DurableQueueRestoresRetainedFailureAfterRestartWithoutExecutingIt()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-failed-restart";
        const string subjectValue = "failed-restart";
        var firstSystem = this.CreateSystem(
            workName,
            (_, _, _) => Task.FromResult(WorkExecutionResult.Failure(
                [WorkMessage.Error("sql.failed.restart", "Failed before restart.")])),
            configuration => configuration.QueueDurably());
        await firstSystem.Start();

        var handle = await firstSystem.Queue.Enqueue(
            workName,
            WorkInput.Empty.WithSubject(new WorkSubjectId("order", subjectValue)));
        var workerId = RequiredWorkerId(handle);
        await WaitForCompletion(handle);

        await using var connection = await this.OpenConnection();
        await WaitForFailedEntryRetained(connection, subjectValue);
        await firstSystem.Stop();
        await ExpireLease(connection, subjectValue);

        var unexpectedlyExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSystem = this.CreateSystem(
            workName,
            (_, _, _) =>
            {
                unexpectedlyExecuted.TrySetResult();
                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration.QueueDurably());
        await secondSystem.Start();

        await TestEventually.Until(
            async () => (await secondSystem.Query.Worker(workerId))?.State == WorkerState.Failed,
            "Expected retained failed durable worker to be restored after restart.");
        var restored = Assert.IsType<WorkerSnapshot>(await secondSystem.Query.Worker(workerId));
        var cancel = await secondSystem.Workers.Execute(restored.Version, WorkAction.Cancel);
        await WaitForEntryCount(connection, subjectValue, 0);
        await secondSystem.Stop();

        Assert.False(unexpectedlyExecuted.Task.IsCompleted);
        Assert.Contains(restored.Messages, message => message.Code == "sql.failed.restart");
        Assert.True(cancel.IsAccepted);
    }

    [Fact]
    public async Task DurableQueueAutoCancelsOverdueRetainedFailureAfterRestart()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-failed-restart-auto-cancel";
        const string subjectValue = "failed-restart-auto-cancel";
        var firstSystem = this.CreateSystem(
            workName,
            (_, _, _) => Task.FromResult(WorkExecutionResult.Failure(
                [WorkMessage.Error("sql.failed.auto_cancel", "Failed before restart.")])),
            configuration => configuration
                .QueueDurably()
                .AutoCancelFailedWorkersAfter(TimeSpan.FromMinutes(5)));
        await firstSystem.Start();

        var handle = await firstSystem.Queue.Enqueue(
            workName,
            WorkInput.Empty.WithSubject(new WorkSubjectId("order", subjectValue)));
        var workerId = RequiredWorkerId(handle);
        await WaitForCompletion(handle);

        await using var connection = await this.OpenConnection();
        await WaitForFailedEntryRetained(connection, subjectValue);
        await firstSystem.Stop();
        await ExpireLease(connection, subjectValue);
        await Execute(connection, $"""
UPDATE entries
SET FailedAt = DATEADD(minute, -10, SYSDATETIMEOFFSET())
FROM workable.WorkEntries entries
WHERE entries.SubjectValue = N'{subjectValue}';
""");

        var unexpectedlyExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSystem = this.CreateSystem(
            workName,
            (_, _, _) =>
            {
                unexpectedlyExecuted.TrySetResult();
                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration
                .QueueDurably()
                .AutoCancelFailedWorkersAfter(TimeSpan.FromMinutes(5)));
        await secondSystem.Start();

        await WaitForEntryCount(connection, subjectValue, 0);
        await TestEventually.Until(
            async () => (await secondSystem.Query.Worker(workerId))?.State == WorkerState.Canceled,
            "Expected overdue retained failure to auto-cancel after restart.");
        var canceled = Assert.IsType<WorkerSnapshot>(await secondSystem.Query.Worker(workerId));
        await secondSystem.Stop();

        Assert.False(unexpectedlyExecuted.Task.IsCompleted);
        Assert.Contains(canceled.Messages, message => message.Code == "sql.failed.auto_cancel");
        Assert.Contains(
            canceled.ActionHistory,
            history =>
                history.Kind == WorkerActionHistoryKind.WorkerAction &&
                history.Action == WorkAction.Cancel &&
                history.Status == WorkActionStatus.Accepted &&
                history.RequestContext.Description ==
                    "Workable auto-canceled a failed worker after the configured failed-state delay.");
    }

    [Fact]
    public async Task DurableQueueInterruptedByShutdownReplaysAfterLeaseExpires()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-shutdown-interrupted-replay";
        const string subjectValue = "shutdown-interrupted";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interruptedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSystem = this.CreateSystem(
            workName,
            async (context, _, cancellationToken) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return WorkExecutionResult.Success();
                }
                catch (OperationCanceledException)
                {
                    if (context.IsInterrupted)
                    {
                        interruptedSeen.TrySetResult();
                    }

                    throw;
                }
            },
            configuration => configuration.QueueDurably());
        await firstSystem.Start();

        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", subjectValue));
        var handle = await firstSystem.Queue.Enqueue(workName, input);
        await WaitWithTimeout(started.Task);

        var stop = await firstSystem.Stop();
        var interrupted = Assert.Single(stop.CancellationRequestedWorkers);
        await WaitWithTimeout(interruptedSeen.Task);

        await using (var connection = await this.OpenConnection())
        {
            await WaitForEntryCount(connection, subjectValue, 1);
            await ExpireLease(connection, subjectValue);
        }

        var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSystem = this.CreateSystem(
            workName,
            (_, _, _) =>
            {
                replayed.TrySetResult();
                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration.QueueDurably());
        await secondSystem.Start();
        await WaitWithTimeout(replayed.Task);

        await using (var verification = await this.OpenConnection())
        {
            await WaitForEntryCount(verification, subjectValue, 0);
        }

        await secondSystem.Stop();

        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.Equal(WorkerState.Interrupted, interrupted.State);
    }

    [Fact]
    public async Task ExpiredDurableLeaseIsClaimedAgainAfterRestart()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-expired-lease";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var workerId = WorkerId.New();
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                workerId,
                workName,
                "expired-lease",
                DateTimeOffset.UtcNow.AddMinutes(-5),
                leaseId: "dead-lease",
                leaseExpiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        }

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = this.CreateSystem(
            workName,
            (_, _, _) =>
            {
                ran.TrySetResult();
                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration.QueueDurably());

        await system.Start();
        await WaitWithTimeout(ran.Task);
        var replayed = await system.Query.Worker(workerId);
        await system.Stop();

        Assert.NotNull(replayed);
        Assert.Equal(workName, replayed.DefinitionName);
    }

    [Fact]
    public async Task CompetingDurableConsumersClaimReadyRowsWithoutOverlap()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-competing-consumers";
        const int batchSize = 150;
        const int rowCount = batchSize * 2;
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            for (var index = 0; index < rowCount; index++)
            {
                await InsertDurableRow(
                    connection,
                    WorkerId.New(),
                    workName,
                    $"competing-{index}",
                    DateTimeOffset.UtcNow.AddMilliseconds(index));
            }
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var first = ClaimReady(store, "consumer-one", batchSize);
        var second = ClaimReady(store, "consumer-two", batchSize);
        var claimed = await Task.WhenAll(first, second);
        var retryOwner = claimed[0].Count <= claimed[1].Count ? "consumer-one" : "consumer-two";
        var retry = await ClaimReady(store, retryOwner, batchSize);
        var firstWorkerIds = claimed[0]
            .Concat(retryOwner == "consumer-one" ? retry : [])
            .Select(entry => entry.Lease.WorkerId)
            .ToHashSet();
        var secondWorkerIds = claimed[1]
            .Concat(retryOwner == "consumer-two" ? retry : [])
            .Select(entry => entry.Lease.WorkerId)
            .ToHashSet();

        Assert.Equal(rowCount, firstWorkerIds.Count + secondWorkerIds.Count);
        Assert.Empty(firstWorkerIds.Intersect(secondWorkerIds));
        Assert.NotEmpty(firstWorkerIds);
        Assert.NotEmpty(secondWorkerIds);
    }

    [Fact]
    public async Task ConcurrentReadyClaimAndFinalCleanupDoNotDeadlock()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const int rowCount = 1_000;
        const int roundCount = 10;
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var systemId = WorkSystemId.New();
        for (var round = 0; round < roundCount; round++)
        {
            var workName = $"sql-concurrent-claim-cleanup-{round}";
            var enqueue = Task.WhenAll(Enumerable.Range(0, rowCount)
                .Select(index => store.Enqueue(CreateNonConcurrentDurableEnqueueRequest(
                    systemId,
                    WorkerId.New(),
                    workName,
                    $"claim-cleanup-{round}-{index}"))));
            var claimAndCleanup = Task.Run(async () =>
            {
                var claimedWorkerIds = new HashSet<WorkerId>();
                var cleanupTasks = new List<Task>();
                while (claimedWorkerIds.Count < rowCount)
                {
                    var claimed = await ClaimReady(store, "claim-cleanup-consumer", rowCount);
                    if (claimed.Count == 0)
                    {
                        await Task.Delay(1);
                        continue;
                    }

                    claimedWorkerIds.UnionWith(claimed.Select(entry => entry.Lease.WorkerId));
                    cleanupTasks.Add(store.DeleteFinal(claimed
                        .Select(entry => new WorkQueueDurabilityCleanupRequest(entry.Lease.WorkerId, entry.Lease))
                        .ToArray()));
                }

                await Task.WhenAll(cleanupTasks);
                return claimedWorkerIds;
            });
            await Task.WhenAll(enqueue, claimAndCleanup).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(rowCount, (await claimAndCleanup).Count);
        }
    }

    [Fact]
    public async Task PersistenceBackedConcurrencyLimitsDurableClaimsAcrossConsumers()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-persistent-concurrency";
        var firstWorkerId = WorkerId.New();
        var secondWorkerId = WorkerId.New();
        var configuration = DurablePersistenceConcurrencyConfiguration();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                firstWorkerId,
                workName,
                "persistent-concurrency-first",
                DateTimeOffset.UtcNow,
                input: DurableConcurrencyInput("persistent-concurrency-first"),
                configuration: configuration);
            await InsertDurableRow(
                connection,
                secondWorkerId,
                workName,
                "persistent-concurrency-second",
                DateTimeOffset.UtcNow.AddMilliseconds(1),
                input: DurableConcurrencyInput("persistent-concurrency-second"),
                configuration: configuration);
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var firstClaim = await ClaimReady(store, "consumer-one", batchSize: 10);
        var secondClaim = await ClaimReady(store, "consumer-two", batchSize: 10);
        await store.DeleteFinal([new WorkQueueDurabilityCleanupRequest(firstClaim.Single().Lease.WorkerId, firstClaim.Single().Lease)]);
        var claimAfterCompletion = await ClaimReady(store, "consumer-two", batchSize: 10);

        await using var verification = await this.OpenConnection();
        var executingBuckets = await Scalar<int>(verification, """
SELECT COUNT(*)
FROM workable.WorkQueueEntries
WHERE ConcurrencyBucket = N'Executing';
""");

        Assert.Equal(firstWorkerId, firstClaim.Single().Lease.WorkerId);
        Assert.Empty(secondClaim);
        Assert.Equal(secondWorkerId, claimAfterCompletion.Single().Lease.WorkerId);
        Assert.Equal(1, executingBuckets);
    }

    [Fact]
    public async Task PersistenceBackedConcurrencyWithoutIdempotencyLimitsDurableClaims()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-persistent-concurrency-no-idempotency";
        var firstWorkerId = WorkerId.New();
        var secondWorkerId = WorkerId.New();
        var configuration = DurablePersistenceConcurrencyConfiguration(enableIdempotency: false);
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                firstWorkerId,
                workName,
                "persistent-concurrency-no-idempotency-first",
                DateTimeOffset.UtcNow,
                hasIdempotencyReservation: false,
                input: DurableConcurrencyInput("persistent-concurrency-no-idempotency-first"),
                configuration: configuration);
            await InsertDurableRow(
                connection,
                secondWorkerId,
                workName,
                "persistent-concurrency-no-idempotency-second",
                DateTimeOffset.UtcNow.AddMilliseconds(1),
                hasIdempotencyReservation: false,
                input: DurableConcurrencyInput("persistent-concurrency-no-idempotency-second"),
                configuration: configuration);
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var firstClaim = await ClaimReady(store, "consumer-one", batchSize: 10);
        var secondClaim = await ClaimReady(store, "consumer-two", batchSize: 10);

        Assert.Equal(firstWorkerId, firstClaim.Single().Lease.WorkerId);
        Assert.Empty(secondClaim);
    }

    [Fact]
    public async Task PersistenceBackedConcurrencyAllowsConfiguredCapacity()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-persistent-concurrency-capacity";
        var firstWorkerId = WorkerId.New();
        var secondWorkerId = WorkerId.New();
        var thirdWorkerId = WorkerId.New();
        var configuration = DurablePersistenceConcurrencyConfiguration(maximumCapacity: 2, enableIdempotency: false);
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                firstWorkerId,
                workName,
                "persistent-concurrency-capacity-first",
                DateTimeOffset.UtcNow,
                hasIdempotencyReservation: false,
                input: DurableConcurrencyInput("persistent-concurrency-capacity-first"),
                configuration: configuration);
            await InsertDurableRow(
                connection,
                secondWorkerId,
                workName,
                "persistent-concurrency-capacity-second",
                DateTimeOffset.UtcNow.AddMilliseconds(1),
                hasIdempotencyReservation: false,
                input: DurableConcurrencyInput("persistent-concurrency-capacity-second"),
                configuration: configuration);
            await InsertDurableRow(
                connection,
                thirdWorkerId,
                workName,
                "persistent-concurrency-capacity-third",
                DateTimeOffset.UtcNow.AddMilliseconds(2),
                hasIdempotencyReservation: false,
                input: DurableConcurrencyInput("persistent-concurrency-capacity-third"),
                configuration: configuration);
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var firstClaim = await ClaimReady(store, "consumer-one", batchSize: 10);
        var blockedClaim = await ClaimReady(store, "consumer-two", batchSize: 10);
        await store.DeleteFinal([new WorkQueueDurabilityCleanupRequest(firstClaim[0].Lease.WorkerId, firstClaim[0].Lease)]);
        var claimAfterCompletion = await ClaimReady(store, "consumer-two", batchSize: 10);

        Assert.Equal([firstWorkerId, secondWorkerId], firstClaim.Select(entry => entry.Lease.WorkerId));
        Assert.Empty(blockedClaim);
        Assert.Equal(thirdWorkerId, claimAfterCompletion.Single().Lease.WorkerId);
    }

    [Fact]
    public async Task PersistenceBackedConcurrencyPerDefinitionLimitsOnlyMatchingDefinition()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string firstWorkName = "sql-persistent-concurrency-definition-a";
        const string secondWorkName = "sql-persistent-concurrency-definition-b";
        var firstWorkerId = WorkerId.New();
        var blockedWorkerId = WorkerId.New();
        var otherDefinitionWorkerId = WorkerId.New();
        var configuration = DurablePersistenceConcurrencyConfiguration(
            scope: WorkConcurrencyScope.PerDefinition,
            enableIdempotency: false);
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                firstWorkerId,
                firstWorkName,
                "persistent-concurrency-definition-first",
                DateTimeOffset.UtcNow,
                hasIdempotencyReservation: false,
                configuration: configuration);
            await InsertDurableRow(
                connection,
                blockedWorkerId,
                firstWorkName,
                "persistent-concurrency-definition-blocked",
                DateTimeOffset.UtcNow.AddMilliseconds(1),
                hasIdempotencyReservation: false,
                configuration: configuration);
            await InsertDurableRow(
                connection,
                otherDefinitionWorkerId,
                secondWorkName,
                "persistent-concurrency-definition-other",
                DateTimeOffset.UtcNow.AddMilliseconds(2),
                hasIdempotencyReservation: false,
                configuration: configuration);
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var claimed = await ClaimReady(store, "consumer", batchSize: 10);

        Assert.Equal([firstWorkerId, otherDefinitionWorkerId], claimed.Select(entry => entry.Lease.WorkerId));
        Assert.DoesNotContain(claimed, entry => entry.Lease.WorkerId == blockedWorkerId);
    }

    [Fact]
    public async Task PersistenceBackedConcurrencyPerSubjectLimitsOnlyMatchingSubject()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-persistent-concurrency-subject";
        var firstWorkerId = WorkerId.New();
        var blockedWorkerId = WorkerId.New();
        var otherSubjectWorkerId = WorkerId.New();
        var configuration = DurablePersistenceConcurrencyConfiguration(
            scope: WorkConcurrencyScope.PerSubject,
            enableIdempotency: false);
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                firstWorkerId,
                workName,
                "persistent-concurrency-subject-shared",
                DateTimeOffset.UtcNow,
                hasIdempotencyReservation: false,
                configuration: configuration);
            await InsertDurableRow(
                connection,
                blockedWorkerId,
                workName,
                "persistent-concurrency-subject-shared",
                DateTimeOffset.UtcNow.AddMilliseconds(1),
                hasIdempotencyReservation: false,
                configuration: configuration);
            await InsertDurableRow(
                connection,
                otherSubjectWorkerId,
                workName,
                "persistent-concurrency-subject-other",
                DateTimeOffset.UtcNow.AddMilliseconds(2),
                hasIdempotencyReservation: false,
                configuration: configuration);
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var claimed = await ClaimReady(store, "consumer", batchSize: 10);

        Assert.Equal([firstWorkerId, otherSubjectWorkerId], claimed.Select(entry => entry.Lease.WorkerId));
        Assert.DoesNotContain(claimed, entry => entry.Lease.WorkerId == blockedWorkerId);
    }

    [Fact]
    public async Task PersistenceBackedConcurrencySerializesConcurrentClaimers()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-persistent-concurrency-race";
        const int rowCount = 12;
        var configuration = DurablePersistenceConcurrencyConfiguration(enableIdempotency: false);
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            for (var index = 0; index < rowCount; index++)
            {
                await InsertDurableRow(
                    connection,
                    WorkerId.New(),
                    workName,
                    $"persistent-concurrency-race-{index}",
                    DateTimeOffset.UtcNow.AddMilliseconds(index),
                    hasIdempotencyReservation: false,
                    input: DurableConcurrencyInput($"persistent-concurrency-race-{index}"),
                    configuration: configuration);
            }
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var claims = await Task.WhenAll(
            ClaimReady(store, "consumer-one", batchSize: 10),
            ClaimReady(store, "consumer-two", batchSize: 10),
            ClaimReady(store, "consumer-three", batchSize: 10));
        var claimed = claims.SelectMany(entries => entries).ToList();

        Assert.Single(claimed);
    }

    [Fact]
    public async Task RetainingFailedPersistenceBackedConcurrencyRowReleasesCapacity()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-persistent-concurrency-retain-failed";
        var firstWorkerId = WorkerId.New();
        var secondWorkerId = WorkerId.New();
        var configuration = DurablePersistenceConcurrencyConfiguration(enableIdempotency: false);
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                firstWorkerId,
                workName,
                "persistent-concurrency-retain-first",
                DateTimeOffset.UtcNow,
                hasIdempotencyReservation: false,
                input: DurableConcurrencyInput("persistent-concurrency-retain-first"),
                configuration: configuration);
            await InsertDurableRow(
                connection,
                secondWorkerId,
                workName,
                "persistent-concurrency-retain-second",
                DateTimeOffset.UtcNow.AddMilliseconds(1),
                hasIdempotencyReservation: false,
                input: DurableConcurrencyInput("persistent-concurrency-retain-second"),
                configuration: configuration);
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var firstClaim = await ClaimReady(store, "consumer-one", batchSize: 10);
        await store.RetainFailed([new WorkQueueDurabilityCleanupRequest(firstClaim.Single().Lease.WorkerId, firstClaim.Single().Lease)]);
        var claimAfterRetain = await ClaimReady(store, "consumer-two", batchSize: 10);

        await using var verification = await this.OpenConnection();
        var retainedRows = await Scalar<int>(verification, $"""
SELECT COUNT(*)
FROM workable.WorkEntries entries
INNER JOIN workable.WorkQueueEntries queue
    ON queue.WorkerId = entries.WorkerId
WHERE entries.WorkerId = '{firstWorkerId.Value}'
  AND entries.FailedAt IS NOT NULL
  AND queue.Disposition = N'Failed'
  AND queue.ConcurrencyBucket IS NULL;
""");

        Assert.Equal(firstWorkerId, firstClaim.Single().Lease.WorkerId);
        Assert.Equal(secondWorkerId, claimAfterRetain.Single().Lease.WorkerId);
        Assert.Equal(1, retainedRows);
    }

    [Fact]
    public async Task RowsWithoutQueueEntriesAreNotClaimed()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                WorkerId.New(),
                "sql-not-queue-payload",
                "not-queue-payload",
                DateTimeOffset.UtcNow.AddMinutes(-5),
                includeQueueEntry: false,
                leaseExpiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var claimed = await ClaimReady(store, "consumer", batchSize: 10);

        Assert.Empty(claimed);
    }

    [Fact]
    public async Task DurableRowBeingCompletedInTransactionCannotBeClaimed()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string leaseId = "complete-lease";
        var workerId = WorkerId.New();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                workerId,
                "sql-completing-transaction",
                "completing-transaction",
                DateTimeOffset.UtcNow.AddMinutes(-5),
                leaseId: leaseId,
                leaseExpiresAt: DateTimeOffset.UtcNow.AddMinutes(1));
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        await using var completionConnection = await this.OpenConnection();
        await using var completionTransaction = await completionConnection.BeginTransactionAsync();
        await store.DeleteFinal(
            [new WorkQueueDurabilityCleanupRequest(
                workerId,
                new WorkQueueDurabilityLease(workerId, "completing-owner", leaseId))],
            new WorkableSqlServerQueueDurabilityTransaction(completionConnection, completionTransaction));

        // Verify the delete holds the row independently of the still-live lease.
        await using var observer = await this.OpenConnection();
        Assert.Equal(0, await Scalar<int>(observer,
            "SELECT COUNT(*) FROM workable.WorkQueueEntries WITH (READPAST, READCOMMITTEDLOCK);"));
        var claimedWhileCompleting = await ClaimReady(store, "consumer", batchSize: 10);
        await completionTransaction.CommitAsync();

        await using var verification = await this.OpenConnection();
        await WaitForEntryCount(verification, "completing-transaction", 0);

        Assert.Empty(claimedWhileCompleting);
    }

    [Fact]
    public async Task DurableCompletionRollbackLeavesDurableRowClaimable()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string leaseId = "rollback-lease";
        var workerId = WorkerId.New();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await InsertDurableRow(
                connection,
                workerId,
                "sql-completion-rollback",
                "completion-rollback",
                DateTimeOffset.UtcNow.AddMinutes(-5),
                leaseId: leaseId,
                leaseExpiresAt: DateTimeOffset.UtcNow.AddMinutes(1));
        }

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        await using var completionConnection = await this.OpenConnection();
        await using var completionTransaction = await completionConnection.BeginTransactionAsync();
        await store.DeleteFinal(
            [new WorkQueueDurabilityCleanupRequest(
                workerId,
                new WorkQueueDurabilityLease(workerId, "rollback-owner", leaseId))],
            new WorkableSqlServerQueueDurabilityTransaction(completionConnection, completionTransaction));
        await completionTransaction.RollbackAsync();

        Assert.Empty(await ClaimReady(store, "consumer", batchSize: 10));
        await ExpireLease(completionConnection, "completion-rollback");
        var claimedAfterRollback = await ClaimReady(store, "consumer", batchSize: 10);

        Assert.Equal(workerId, claimedAfterRollback.Single().Lease.WorkerId);
    }

    [Fact]
    public async Task RenewingLostDurableLeaseThrows()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-lost-lease-renew";
        var workerId = WorkerId.New();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var connection = await this.OpenConnection();
        await InsertDurableRow(
            connection,
            workerId,
            workName,
            "lost-lease-renew",
            DateTimeOffset.UtcNow,
            leaseId: "current-lease",
            leaseExpiresAt: DateTimeOffset.UtcNow.AddMinutes(1));

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        var exception = await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() =>
            store.RenewLeases(
                [new WorkQueueDurabilityLease(workerId, "old-owner", "stale-lease")],
                TimeSpan.FromMinutes(1)));

        Assert.Equal(workerId, Assert.Single(exception.Leases).WorkerId);
    }

    [Fact]
    public async Task RenewingDurableLeasesUsesSetBasedPartialLossDetection()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-batch-lease-renew";
        var firstWorkerId = WorkerId.New();
        var secondWorkerId = WorkerId.New();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var connection = await this.OpenConnection();
        var originalExpiry = DateTimeOffset.UtcNow.AddSeconds(5);
        await InsertDurableRow(
            connection,
            firstWorkerId,
            workName,
            "batch-renew-kept",
            DateTimeOffset.UtcNow,
            leaseId: "kept-lease",
            leaseExpiresAt: originalExpiry);
        await InsertDurableRow(
            connection,
            secondWorkerId,
            workName,
            "batch-renew-lost",
            DateTimeOffset.UtcNow.AddMilliseconds(1),
            leaseId: "current-lease",
            leaseExpiresAt: originalExpiry);

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var keptLease = new WorkQueueDurabilityLease(firstWorkerId, "owner", "kept-lease");
        var staleLease = new WorkQueueDurabilityLease(secondWorkerId, "owner", "stale-lease");

        var exception = await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() =>
            store.RenewLeases([keptLease, staleLease], TimeSpan.FromMinutes(1)));
        var keptExpiry = await ReadLeaseExpiry(connection, firstWorkerId);
        var lostExpiry = await ReadLeaseExpiry(connection, secondWorkerId);

        Assert.Equal(secondWorkerId, Assert.Single(exception.Leases).WorkerId);
        Assert.True(keptExpiry > originalExpiry);
        Assert.Equal(originalExpiry.ToUnixTimeSeconds(), lostExpiry.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task StaleDurableLeaseCannotDeleteCurrentRow()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-stale-delete";
        var workerId = WorkerId.New();
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var connection = await this.OpenConnection();
        await InsertDurableRow(
            connection,
            workerId,
            workName,
            "stale-delete",
            DateTimeOffset.UtcNow,
            leaseId: "current-lease",
            leaseExpiresAt: DateTimeOffset.UtcNow.AddMinutes(1));

        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();

        await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() =>
            store.DeleteFinal([new WorkQueueDurabilityCleanupRequest(
                workerId,
                new WorkQueueDurabilityLease(workerId, "old-owner", "stale-lease"))]));

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = """
SELECT COUNT(*)
FROM workable.WorkEntries
        WHERE WorkerId = @WorkerId;
""";
        countCommand.Parameters.AddWithValue("@WorkerId", workerId.Value);
        var rows = Convert.ToInt32(await countCommand.ExecuteScalarAsync());

        Assert.Equal(1, rows);
    }

    [Fact]
    public async Task StartupReplayDequeuesDurableRowsInBatch()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-startup-batch";
        const int batchSize = 25;
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            for (var index = 0; index < batchSize; index++)
            {
                await InsertDurableRow(
                    connection,
                    WorkerId.New(),
                    workName,
                    $"startup-batch-{index}",
                    DateTimeOffset.UtcNow.AddMilliseconds(index));
            }
        }

        var remaining = batchSize;
        var allRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = this.CreateSystem(
            workName,
            (_, _, _) =>
            {
                if (Interlocked.Decrement(ref remaining) == 0)
                {
                    allRan.TrySetResult();
                }

                return Task.FromResult(WorkExecutionResult.Success());
            },
            configuration => configuration.QueueDurably());

        await StartWithTimeout(system);
        await WaitWithTimeout(allRan.Task);
        await system.Stop();

        Assert.Equal(0, remaining);
    }

    [Fact]
    public async Task StartupReplayQueuesDurableRowsInCreatedOrderBeforeStartingDeferredWork()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string workName = "sql-startup-order";
        var firstSystem = this.CreateSystem(
            workName,
            (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
            DurableOrderedConfiguration);
        await firstSystem.Start();

        await using var connection = await this.OpenConnection();
        await using var transaction = await connection.BeginTransactionAsync();
        var options = WorkerOptions.Default.WithSqlServerQueueDurabilityTransaction(connection, transaction);

        await firstSystem.Queue.Enqueue(workName, OrderedInput("first"), options);
        await firstSystem.Queue.Enqueue(workName, OrderedInput("second"), options);
        await SetCreatedAt(connection, transaction, "first", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await SetCreatedAt(connection, transaction, "second", new DateTimeOffset(2026, 1, 1, 0, 0, 1, TimeSpan.Zero));
        await firstSystem.Stop();
        await transaction.CommitAsync();

        var executionOrder = new List<string>();
        var orderSync = new Lock();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSystem = this.CreateSystem(
            workName,
            (_, input, _) =>
            {
                lock (orderSync)
                {
                    var subjectId = input?.SubjectId;
                    executionOrder.Add(subjectId is null ? string.Empty : subjectId.Value.Value);
                    if (executionOrder.Count == 2)
                    {
                        bothStarted.TrySetResult();
                    }
                }

                return Task.FromResult(WorkExecutionResult.Success());
            },
            DurableOrderedConfiguration);

        await secondSystem.Start();
        await WaitWithTimeout(bothStarted.Task);
        await secondSystem.Stop();

        Assert.Equal(["first", "second"], executionOrder);
    }

    [Fact]
    public async Task PersistsQueriesAndExpiresExecutionDiagnostics()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        var services = new ServiceCollection()
            .AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development))
            .AddWorkableSqlServerPersistence(this.ConnectionString, SchemaName, persistenceScope: "diagnostic-tests")
            .AddWorkableSqlServerProfiling()
            .AddWorkableHttpClientProfiling()
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create("sql-diagnostics", "Persists logs and profiles in SQL Server."),
                (context, _, _) =>
                {
                    var logger = context.Services.GetRequiredService<ILogger<WorkableSqlServerPersistenceTests>>();
                    logger.LogInformation("sql diagnostic {ExecuteCount}", 2);
                    logger.LogWarning("sql diagnostic complete");
                    context.Profile.AddInfo("SQL execute count", new { Count = 2 });
                    return Task.FromResult(WorkExecutionResult.Success());
                },
                configuration =>
                {
                    configuration.ConfigureLogging(level: LogLevel.Warning, maximumBufferedEntries: 1);
                    configuration.PersistExecutionDiagnostics(TimeSpan.FromHours(1), LogLevel.Information);
                }));
        await using var provider = services.BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        var repository = provider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        await system.Start();

        var completion = await (await system.Queue.Enqueue("sql-diagnostics")).WaitForCompletion();
        await StopWithTimeout(system);
        var query = await repository.Query(new WorkExecutionDiagnosticCriteria(
            system.Id,
            MinimumLogLevel: LogLevel.Warning,
            Take: 10));
        var summary = Assert.Single(query.Items);
        var artifact = await repository.Get(new WorkExecutionDiagnosticGetRequest(
            system.Id,
            completion.Worker!.Id,
            completion.Worker.LastIteration!.Sequence));
        var limitedArtifact = await repository.Get(new WorkExecutionDiagnosticGetRequest(
            system.Id,
            completion.Worker.Id,
            completion.Worker.LastIteration.Sequence,
            MaximumLogCount: 1));

        Assert.Equal(2, summary.PersistedLogCount);
        Assert.Equal(0, summary.DroppedLogCount);
        Assert.False(summary.ProfileDropped);
        Assert.True(summary.InstrumentationAvailability.SqlClientProfilingAvailable);
        Assert.True(summary.InstrumentationAvailability.HttpClientProfilingAvailable);
        Assert.NotNull(artifact);
        Assert.Equal(2, artifact.Logs.Count);
        Assert.False(artifact.LogsTruncated);
        Assert.NotNull(limitedArtifact);
        Assert.Single(limitedArtifact.Logs);
        Assert.True(limitedArtifact.LogsTruncated);
        Assert.NotNull(artifact.Profile);
        Assert.Contains(summary.Instrumentation, item => item.Instrumentation == WorkProfileInstrumentation.Application);
        Assert.Contains("\"ExecuteCount\":2", artifact.Logs[0].PropertiesJson, StringComparison.Ordinal);
        Assert.Empty((await repository.Query(new WorkExecutionDiagnosticCriteria(
            system.Id,
            MinimumLogLevel: LogLevel.Critical))).Items);

        var activeDiagnosticId = Guid.NewGuid();
        await repository.BeginIteration(new WorkExecutionDiagnosticIterationStart(
            activeDiagnosticId,
            system.Id,
            system.Name,
            WorkerId.New(),
            99,
            WorkDefinitionId.New(),
            "sql-diagnostics-active",
            DateTimeOffset.UtcNow.AddDays(-2),
            TimeSpan.FromHours(1),
            LogLevel.Information,
            null,
            new WorkExecutionDiagnosticInstrumentationAvailability(false, false),
            WorkExecutionDiagnosticCaptureSource.SystemConfiguration));
        var protectedActive = await repository.DeleteExpired(new WorkExecutionDiagnosticsExpirationRequest(
            system.Id,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddDays(1))
        {
            ActiveDiagnosticIds = new HashSet<Guid> { activeDiagnosticId },
        });
        var orphanedDeleted = await repository.DeleteExpired(new WorkExecutionDiagnosticsExpirationRequest(
            system.Id,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddDays(1)));

        Assert.Equal(0, protectedActive);
        Assert.Equal(1, orphanedDeleted);

        var deleted = await repository.DeleteExpired(new WorkExecutionDiagnosticsExpirationRequest(
            system.Id,
            DateTimeOffset.UtcNow.AddHours(2),
            DateTimeOffset.UtcNow.AddHours(-1)));

        Assert.Equal(1, deleted);
        Assert.Empty((await repository.Query(new WorkExecutionDiagnosticCriteria(system.Id))).Items);
    }

    [Fact]
    public async Task ExpirationCleansThePersistenceScopeAndProtectsActiveDiagnosticsAcrossSystems()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string persistenceScope = "diagnostic-global-expiry";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var retiredContext = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "retired-diagnostic-system");
        var expiredCompletedId = Guid.Empty;
        var abandonedId = Guid.NewGuid();
        var expiredRuleId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var retiredProvider = this.CreateDiagnosticsProvider(persistenceScope, autoDeploySchema: false))
        {
            var retiredRepository = retiredProvider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
            await retiredRepository.Initialize(retiredContext);
            expiredCompletedId = (await PersistDiagnostic(
                retiredRepository,
                retiredContext,
                "retired.completed",
                now.AddHours(-2),
                LogLevel.Information)).DiagnosticId;
            await retiredRepository.BeginIteration(CreateDiagnosticStart(
                abandonedId,
                retiredContext,
                WorkerId.New(),
                2,
                "retired.abandoned",
                now.AddHours(-2)));
            await retiredRepository.UpsertCaptureRule(new WorkExecutionDiagnosticCaptureRule(
                expiredRuleId,
                retiredContext.WorkSystemId,
                retiredContext.WorkSystemName,
                null,
                LogLevel.Information,
                null,
                TimeSpan.FromHours(1),
                now.AddMinutes(-10),
                now.AddMinutes(-1),
                new WorkActor("expiry-test")), 5);
        }

        await using var provider = this.CreateDiagnosticsProvider(persistenceScope, autoDeploySchema: false);
        var repository = provider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var currentContext = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "current-diagnostic-system");
        var activeContext = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "active-diagnostic-system");
        await repository.Initialize(currentContext);
        await repository.Initialize(activeContext);
        var activeId = Guid.NewGuid();
        await repository.BeginIteration(CreateDiagnosticStart(
            activeId,
            activeContext,
            WorkerId.New(),
            1,
            "active.work",
            now.AddHours(-2)));

        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, $"""
UPDATE workable.WorkIterationDiagnostics
SET UpdatedAt = CASE
    WHEN DiagnosticId = '{abandonedId:D}' THEN DATEADD(day, -2, SYSDATETIMEOFFSET())
    ELSE DATEADD(hour, -2, SYSDATETIMEOFFSET())
END
WHERE DiagnosticId IN ('{abandonedId:D}', '{activeId:D}');
""");
        }

        var deleted = await repository.DeleteExpired(new WorkExecutionDiagnosticsExpirationRequest(
            currentContext.WorkSystemId,
            now,
            now.AddDays(-1)));
        Assert.Equal(2, deleted);
        Assert.Empty(await repository.ListCaptureRules(currentContext));

        await using var verification = await this.OpenConnection();
        Assert.Equal(0, await Scalar<int>(verification, $"""
SELECT COUNT(*) FROM workable.WorkIterationDiagnostics
WHERE DiagnosticId IN ('{expiredCompletedId:D}', '{abandonedId:D}');
"""));
        Assert.Equal(1, await Scalar<int>(verification, $"""
SELECT COUNT(*) FROM workable.WorkIterationDiagnostics WHERE DiagnosticId = '{activeId:D}';
"""));
        Assert.Equal(0, await Scalar<int>(verification, $"""
SELECT COUNT(*) FROM workable.WorkDiagnosticCaptureRules WHERE RuleId = '{expiredRuleId:D}';
"""));
    }

    [Fact]
    public async Task ExpirationDoesNotDeleteActiveDiagnosticsOwnedByAnotherRepositoryInstance()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        const string persistenceScope = "diagnostic-cross-instance-expiry";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var cleanupProvider = this.CreateDiagnosticsProvider(persistenceScope, autoDeploySchema: false);
        await using var activeProvider = this.CreateDiagnosticsProvider(persistenceScope, autoDeploySchema: false);
        var cleanupRepository = cleanupProvider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var activeRepository = activeProvider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var cleanupContext = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "cleanup-diagnostic-system");
        var activeContext = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "active-cross-instance-system");
        await cleanupRepository.Initialize(cleanupContext);
        await activeRepository.Initialize(activeContext);

        var now = DateTimeOffset.UtcNow;
        var diagnosticId = Guid.NewGuid();
        var workerId = WorkerId.New();
        await activeRepository.BeginIteration(CreateDiagnosticStart(
            diagnosticId,
            activeContext,
            workerId,
            1,
            "active.cross-instance",
            now.AddHours(-2)));
        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, $"""
UPDATE workable.WorkIterationDiagnostics
SET UpdatedAt = DATEADD(hour, -2, SYSDATETIMEOFFSET())
WHERE DiagnosticId = '{diagnosticId:D}';
""");
        }

        var deleted = await cleanupRepository.DeleteExpired(new WorkExecutionDiagnosticsExpirationRequest(
            cleanupContext.WorkSystemId,
            now,
            now.AddDays(-1)));
        await activeRepository.CompleteIteration(new WorkExecutionDiagnosticIterationCompletion(
            diagnosticId,
            WorkCompletionStatus.Completed,
            1,
            now,
            TimeSpan.FromHours(2),
            null,
            false,
            0,
            0,
            []));
        var artifact = await activeRepository.Get(new WorkExecutionDiagnosticGetRequest(
            activeContext.WorkSystemId,
            workerId,
            1));

        Assert.Equal(0, deleted);
        Assert.NotNull(artifact);
        Assert.Equal(WorkCompletionStatus.Completed, artifact.Summary.Status);
    }

    [Fact]
    public async Task PersistsUpdatesExpiresAndDeletesExecutionDiagnosticCaptureRules()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await using var provider = this.CreateDiagnosticsProvider("diagnostic-rule-crud");
        var repository = provider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var context = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "diagnostic-rule-system");
        await repository.Initialize(context);
        var now = DateTimeOffset.UtcNow;
        var ruleId = Guid.NewGuid();
        var actor = new WorkActor("diagnostic-user", "Diagnostic User", "diagnostic@example.test");

        await repository.UpsertCaptureRule(new WorkExecutionDiagnosticCaptureRule(
            ruleId,
            context.WorkSystemId,
            context.WorkSystemName,
            "orders.rebuild",
            LogLevel.Information,
            WorkProfileCaptureMode.Bounded,
            TimeSpan.FromHours(2),
            now,
            now.AddMinutes(15),
            actor), 1);
        await repository.UpsertCaptureRule(new WorkExecutionDiagnosticCaptureRule(
            ruleId,
            context.WorkSystemId,
            context.WorkSystemName,
            "orders.rebuild",
            LogLevel.Warning,
            WorkProfileCaptureMode.Full,
            TimeSpan.FromHours(3),
            now,
            now.AddMinutes(30),
            actor), 1);

        var persisted = Assert.Single(await repository.ListCaptureRules(context));
        Assert.Equal(ruleId, persisted.Id);
        Assert.Equal(LogLevel.Warning, persisted.MinimumLogLevel);
        Assert.Equal(WorkProfileCaptureMode.Full, persisted.ProfileCaptureMode);
        Assert.Equal(TimeSpan.FromHours(3), persisted.ArtifactRetention);
        Assert.Equal(actor, persisted.CreatedBy);
        var replacementId = Guid.NewGuid();
        await repository.UpsertCaptureRule(new WorkExecutionDiagnosticCaptureRule(
            replacementId,
            context.WorkSystemId,
            context.WorkSystemName,
            "ORDERS.REBUILD",
            LogLevel.Error,
            null,
            TimeSpan.FromHours(1),
            now,
            now.AddMinutes(20),
            actor), 1);
        persisted = Assert.Single(await repository.ListCaptureRules(context));
        Assert.Equal(replacementId, persisted.Id);
        Assert.False(await repository.DeleteCaptureRule(
            new WorkExecutionDiagnosticCaptureRuleDeleteRequest(context.WorkSystemId, ruleId)));
        Assert.True(await repository.DeleteCaptureRule(
            new WorkExecutionDiagnosticCaptureRuleDeleteRequest(context.WorkSystemId, replacementId)));
        Assert.False(await repository.DeleteCaptureRule(
            new WorkExecutionDiagnosticCaptureRuleDeleteRequest(context.WorkSystemId, ruleId)));

        var expiredRule = new WorkExecutionDiagnosticCaptureRule(
            Guid.NewGuid(),
            context.WorkSystemId,
            context.WorkSystemName,
            null,
            LogLevel.Debug,
            null,
            TimeSpan.FromHours(1),
            now.AddMinutes(-10),
            now.AddMinutes(-1),
            actor);
        await repository.UpsertCaptureRule(expiredRule, 1);

        Assert.Empty(await repository.ListCaptureRules(context));
        await using var connection = await this.OpenConnection();
        Assert.Equal(0, await Scalar<int>(connection, $"""
SELECT COUNT(*)
FROM workable.WorkDiagnosticCaptureRules
WHERE RuleId = '{expiredRule.Id:D}';
"""));
    }

    [Fact]
    public async Task CaptureRuleRepositoryRejectsANonPositiveActiveRuleLimitBeforeConnecting()
    {
        var repository = new WorkableSqlServerExecutionDiagnosticsRepository(
            new WorkableSqlServerPersistenceOptions
            {
                ConnectionString = "Server=unused.invalid;Initial Catalog=unused;Integrated Security=true;TrustServerCertificate=true",
            });
        var now = DateTimeOffset.UtcNow;
        var rule = new WorkExecutionDiagnosticCaptureRule(
            Guid.NewGuid(),
            WorkSystemId.New(),
            "validation",
            null,
            LogLevel.Information,
            null,
            TimeSpan.FromMinutes(5),
            now,
            now.AddMinutes(1),
            new WorkActor("validator"));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repository.UpsertCaptureRule(rule, maximumActiveRules: 0));
    }

    [Fact]
    public async Task ConcurrentCaptureRuleWritesEnforceTheDatabaseMaximum()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var firstProvider = this.CreateDiagnosticsProvider("diagnostic-rule-limit", autoDeploySchema: false);
        await using var secondProvider = this.CreateDiagnosticsProvider("diagnostic-rule-limit", autoDeploySchema: false);
        var firstRepository = firstProvider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var secondRepository = secondProvider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var context = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "diagnostic-rule-limit-system");
        await Task.WhenAll(firstRepository.Initialize(context), secondRepository.Initialize(context));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0;
        var now = DateTimeOffset.UtcNow;

        async Task<Exception?> TryCreate(
            IWorkExecutionDiagnosticsRepository repository,
            string definitionName)
        {
            if (Interlocked.Increment(ref ready) == 2)
            {
                gate.TrySetResult();
            }

            await gate.Task;
            try
            {
                await repository.UpsertCaptureRule(new WorkExecutionDiagnosticCaptureRule(
                    Guid.NewGuid(),
                    context.WorkSystemId,
                    context.WorkSystemName,
                    definitionName,
                    LogLevel.Information,
                    null,
                    TimeSpan.FromHours(1),
                    now,
                    now.AddMinutes(10),
                    new WorkActor(definitionName)), 1);
                return null;
            }
            catch (SqlException exception)
            {
                return exception;
            }
        }

        var outcomes = await Task.WhenAll(
            Task.Run(() => TryCreate(firstRepository, "rule.one")),
            Task.Run(() => TryCreate(secondRepository, "rule.two")));

        Assert.Single(outcomes, outcome => outcome is null);
        var rejected = Assert.IsType<SqlException>(Assert.Single(outcomes, outcome => outcome is not null));
        Assert.Equal(50010, rejected.Number);
        Assert.Single(await firstRepository.ListCaptureRules(context));
    }

    [Fact]
    public async Task ConcurrentCaptureRuleWritesAtomicallyReplaceTheSameScope()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var firstProvider = this.CreateDiagnosticsProvider("diagnostic-rule-replace", autoDeploySchema: false);
        await using var secondProvider = this.CreateDiagnosticsProvider("diagnostic-rule-replace", autoDeploySchema: false);
        var firstRepository = firstProvider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var secondRepository = secondProvider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var context = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "diagnostic-rule-replace-system");
        await Task.WhenAll(firstRepository.Initialize(context), secondRepository.Initialize(context));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0;

        async Task Replace(IWorkExecutionDiagnosticsRepository repository, string actorId)
        {
            if (Interlocked.Increment(ref ready) == 2)
            {
                gate.TrySetResult();
            }

            await gate.Task;
            var now = DateTimeOffset.UtcNow;
            await repository.UpsertCaptureRule(new WorkExecutionDiagnosticCaptureRule(
                Guid.NewGuid(),
                context.WorkSystemId,
                context.WorkSystemName,
                "Orders.Run",
                LogLevel.Information,
                null,
                TimeSpan.FromHours(1),
                now,
                now.AddMinutes(10),
                new WorkActor(actorId)), 1);
        }

        await Task.WhenAll(
            Task.Run(() => Replace(firstRepository, "first")),
            Task.Run(() => Replace(secondRepository, "second")));

        var persisted = Assert.Single(await firstRepository.ListCaptureRules(context));
        Assert.Equal("Orders.Run", persisted.DefinitionName);
        Assert.Contains(persisted.CreatedBy.Id, new[] { "first", "second" });
    }

    [Fact]
    public async Task ExecutionDiagnosticsAreIsolatedByPersistenceScopeAndWorkSystemName()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var firstProvider = this.CreateDiagnosticsProvider("diagnostic-scope-a", autoDeploySchema: false);
        await using var secondProvider = this.CreateDiagnosticsProvider("diagnostic-scope-b", autoDeploySchema: false);
        var firstRepository = firstProvider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var secondRepository = secondProvider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var firstContext = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "shared-diagnostic-system");
        var secondContext = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "shared-diagnostic-system");
        var otherSystemContext = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "other-diagnostic-system");
        await firstRepository.Initialize(firstContext);
        await firstRepository.Initialize(otherSystemContext);
        await secondRepository.Initialize(secondContext);
        var persisted = await PersistDiagnostic(
            firstRepository,
            firstContext,
            "isolated.diagnostic",
            DateTimeOffset.UtcNow,
            LogLevel.Warning);
        var rule = new WorkExecutionDiagnosticCaptureRule(
            Guid.NewGuid(),
            firstContext.WorkSystemId,
            firstContext.WorkSystemName,
            null,
            LogLevel.Warning,
            null,
            TimeSpan.FromHours(1),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(10),
            new WorkActor("scope-user"));
        await firstRepository.UpsertCaptureRule(rule, 5);

        Assert.Empty((await secondRepository.Query(
            new WorkExecutionDiagnosticCriteria(secondContext.WorkSystemId))).Items);
        Assert.Null(await secondRepository.Get(new WorkExecutionDiagnosticGetRequest(
            secondContext.WorkSystemId,
            persisted.WorkerId,
            persisted.Sequence)));
        Assert.Empty(await secondRepository.ListCaptureRules(secondContext));
        Assert.Empty((await firstRepository.Query(
            new WorkExecutionDiagnosticCriteria(otherSystemContext.WorkSystemId))).Items);
        Assert.Empty(await firstRepository.ListCaptureRules(otherSystemContext));
        Assert.Single((await firstRepository.Query(
            new WorkExecutionDiagnosticCriteria(firstContext.WorkSystemId))).Items);
        Assert.Single(await firstRepository.ListCaptureRules(firstContext));
    }

    [Fact]
    public async Task ExecutionDiagnosticQueriesApplyAllFiltersAndStableOrdering()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await using var provider = this.CreateDiagnosticsProvider("diagnostic-query-filters");
        var repository = provider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var context = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "diagnostic-query-system");
        await repository.Initialize(context);
        var now = DateTimeOffset.UtcNow;
        var oldest = await PersistDiagnostic(
            repository,
            context,
            "alpha.work",
            now.AddMinutes(-3),
            LogLevel.Information,
            sequence: 1);
        var middle = await PersistDiagnostic(
            repository,
            context,
            "beta.work",
            now.AddMinutes(-2),
            LogLevel.Warning,
            sequence: 2);
        var newest = await PersistDiagnostic(
            repository,
            context,
            "alpha.work",
            now.AddMinutes(-1),
            LogLevel.Critical,
            sequence: 3);

        var ordered = (await repository.Query(new WorkExecutionDiagnosticCriteria(
            context.WorkSystemId,
            Take: 2))).Items;
        var definitions = (await repository.Query(new WorkExecutionDiagnosticCriteria(
            context.WorkSystemId,
            DefinitionName: "alpha.work"))).Items;
        var worker = (await repository.Query(new WorkExecutionDiagnosticCriteria(
            context.WorkSystemId,
            WorkerId: middle.WorkerId))).Items;
        var completedWindow = (await repository.Query(new WorkExecutionDiagnosticCriteria(
            context.WorkSystemId,
            CompletedAfter: now.AddMinutes(-2.5),
            CompletedBefore: now.AddMinutes(-0.5)))).Items;
        var severe = (await repository.Query(new WorkExecutionDiagnosticCriteria(
            context.WorkSystemId,
            MinimumLogLevel: LogLevel.Error))).Items;

        Assert.Equal([newest.DiagnosticId, middle.DiagnosticId], ordered.Select(item => item.DiagnosticId));
        Assert.Equal([newest.DiagnosticId, oldest.DiagnosticId], definitions.Select(item => item.DiagnosticId));
        Assert.Equal(middle.DiagnosticId, Assert.Single(worker).DiagnosticId);
        Assert.Equal([newest.DiagnosticId, middle.DiagnosticId], completedWindow.Select(item => item.DiagnosticId));
        Assert.Equal(newest.DiagnosticId, Assert.Single(severe).DiagnosticId);
    }

    [Fact]
    public async Task ExecutionDiagnosticWritesAreIdempotentAndExpirationCascades()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await using var provider = this.CreateDiagnosticsProvider("diagnostic-idempotency");
        var repository = provider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();
        var context = new WorkExecutionDiagnosticsInitializationContext(
            WorkSystemId.New(),
            "diagnostic-idempotency-system");
        await repository.Initialize(context);
        var diagnosticId = Guid.NewGuid();
        var workerId = WorkerId.New();
        var completedAt = DateTimeOffset.UtcNow;
        var start = CreateDiagnosticStart(
            diagnosticId,
            context,
            workerId,
            7,
            "idempotent.work",
            completedAt.AddSeconds(-1));
        var log = new WorkExecutionDiagnosticLogRecord(
            diagnosticId,
            0,
            completedAt,
            LogLevel.Warning,
            "idempotent.category",
            new EventId(27, "IdempotentLog"),
            "write once",
            "{\"attempt\":1}",
            null,
            null,
            null,
            null,
            null);
        var completion = new WorkExecutionDiagnosticIterationCompletion(
            diagnosticId,
            WorkCompletionStatus.Completed,
            1,
            completedAt,
            TimeSpan.FromSeconds(1),
            null,
            false,
            1,
            0,
            [new WorkExecutionInstrumentationSummary("sql-client", 2, 2, 8, 5)]);

        await repository.BeginIteration(start);
        await repository.BeginIteration(start);
        await repository.AppendLogs([log]);
        await repository.AppendLogs([log]);
        await repository.CompleteIteration(completion);
        await repository.CompleteIteration(completion);

        var artifact = await repository.Get(new WorkExecutionDiagnosticGetRequest(
            context.WorkSystemId,
            workerId,
            7));
        Assert.NotNull(artifact);
        Assert.Single(artifact.Logs);
        Assert.Single(artifact.Summary.Instrumentation);

        Assert.Equal(1, await repository.DeleteExpired(new WorkExecutionDiagnosticsExpirationRequest(
            context.WorkSystemId,
            completedAt.AddHours(2),
            completedAt.AddHours(-1))));
        Assert.Null(await repository.Get(new WorkExecutionDiagnosticGetRequest(
            context.WorkSystemId,
            workerId,
            7)));
        await using var connection = await this.OpenConnection();
        Assert.Equal(0, await Scalar<int>(connection, $"""
SELECT
    (SELECT COUNT(*) FROM workable.WorkIterationDiagnostics WHERE DiagnosticId = '{diagnosticId:D}') +
    (SELECT COUNT(*) FROM workable.WorkIterationDiagnosticLogs WHERE DiagnosticId = '{diagnosticId:D}') +
    (SELECT COUNT(*) FROM workable.WorkIterationInstrumentation WHERE DiagnosticId = '{diagnosticId:D}');
"""));
    }

    [Fact]
    public async Task ExecutionDiagnosticsAutoDeployDisabledRejectsAnIncompleteSchema()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, "DROP TABLE workable.WorkIterationInstrumentation;");
        }

        await using var provider = this.CreateDiagnosticsProvider(
            "diagnostic-incomplete-schema",
            autoDeploySchema: false);
        var repository = provider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();

        var exception = await Assert.ThrowsAsync<WorkableSqlServerSchemaDeploymentException>(() =>
            repository.Initialize(new WorkExecutionDiagnosticsInitializationContext(
                WorkSystemId.New(),
                "diagnostic-incomplete-schema-system")));

        Assert.Contains("could not validate schema", exception.Message);
        var validation = Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.Contains("WorkIterationInstrumentation", validation.Message);
    }

    [Fact]
    public async Task ExecutionDiagnosticsValidationRejectsMissingColumnsIndexesAndOldVersions()
    {
        if (this.SkipIfUnavailable())
        {
            return;
        }

        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using (var connection = await this.OpenConnection())
        {
            await Execute(connection, """
ALTER TABLE workable.WorkDiagnosticCaptureRules DROP COLUMN CreatedByJson;
DROP INDEX IX_WorkableWorkIterationDiagnostics_ExpirationByScope
    ON workable.WorkIterationDiagnostics;
UPDATE workable.SchemaVersion
SET Version = 5
WHERE Component = N'ExecutionDiagnostics';
""");
        }

        await using var provider = this.CreateDiagnosticsProvider(
            "diagnostic-invalid-schema-shape",
            autoDeploySchema: false);
        var repository = provider.GetRequiredService<IWorkExecutionDiagnosticsRepository>();

        var exception = await Assert.ThrowsAsync<WorkableSqlServerSchemaDeploymentException>(() =>
            repository.Initialize(new WorkExecutionDiagnosticsInitializationContext(
                WorkSystemId.New(),
                "diagnostic-invalid-schema-shape-system")));

        var validation = Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.Contains("WorkDiagnosticCaptureRules.CreatedByJson", validation.Message);
        Assert.Contains("IX_WorkableWorkIterationDiagnostics_ExpirationByScope", validation.Message);
        Assert.Contains("schema version 7 (installed: 5)", validation.Message);
    }

    private ServiceProvider CreateDiagnosticsProvider(string persistenceScope, bool autoDeploySchema = true)
        => new ServiceCollection()
            .AddWorkableSqlServerPersistence(
                this.ConnectionString,
                SchemaName,
                persistenceScope,
                autoDeploySchema)
            .BuildServiceProvider();

    private static WorkExecutionDiagnosticIterationStart CreateDiagnosticStart(
        Guid diagnosticId,
        WorkExecutionDiagnosticsInitializationContext context,
        WorkerId workerId,
        long sequence,
        string definitionName,
        DateTimeOffset startedAt)
        => new(
            diagnosticId,
            context.WorkSystemId,
            context.WorkSystemName,
            workerId,
            sequence,
            WorkDefinitionId.New(),
            definitionName,
            startedAt,
            TimeSpan.FromHours(1),
            LogLevel.Information,
            WorkProfileCaptureMode.Bounded,
            new WorkExecutionDiagnosticInstrumentationAvailability(true, true),
            WorkExecutionDiagnosticCaptureSource.WorkConfiguration);

    private static async Task<(Guid DiagnosticId, WorkerId WorkerId, long Sequence)> PersistDiagnostic(
        IWorkExecutionDiagnosticsRepository repository,
        WorkExecutionDiagnosticsInitializationContext context,
        string definitionName,
        DateTimeOffset completedAt,
        LogLevel logLevel,
        long sequence = 1)
    {
        var diagnosticId = Guid.NewGuid();
        var workerId = WorkerId.New();
        await repository.BeginIteration(CreateDiagnosticStart(
            diagnosticId,
            context,
            workerId,
            sequence,
            definitionName,
            completedAt.AddSeconds(-1)));
        await repository.AppendLogs(
        [
            new WorkExecutionDiagnosticLogRecord(
                diagnosticId,
                0,
                completedAt,
                logLevel,
                "integration.category",
                new EventId((int)sequence, "IntegrationLog"),
                $"{definitionName} completed",
                null,
                null,
                null,
                null,
                null,
                null),
        ]);
        await repository.CompleteIteration(new WorkExecutionDiagnosticIterationCompletion(
            diagnosticId,
            WorkCompletionStatus.Completed,
            1,
            completedAt,
            TimeSpan.FromSeconds(1),
            null,
            false,
            1,
            0,
            []));
        return (diagnosticId, workerId, sequence);
    }

    private IWorkSystem CreateSystem(
        string name,
        Func<IWorkExecutionContext, WorkInput?, CancellationToken, Task<WorkExecutionResult>> execute,
        Action<IWorkConfigurationBuilder> configure,
        bool autoDeploySchema = true)
    {
        var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName,
                autoDeploySchema)
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create(name, $"SQL Server integration test for {name}."),
                execute,
                configure))
            .BuildServiceProvider();

        return provider.GetRequiredService<IWorkSystemRegistry>().Default;
    }

    private IWorkSystemRegistry CreateRegistry(Func<IServiceCollection, IServiceCollection> configure)
    {
        var services = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(
                this.ConnectionString,
                SchemaName);

        return configure(services)
            .BuildServiceProvider()
            .GetRequiredService<IWorkSystemRegistry>();
    }

    private bool SkipIfUnavailable()
        => false;

    private async Task<SqlConnection> OpenConnection()
    {
        var connection = new SqlConnection(this.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task Execute(SqlConnection connection, string commandText)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task Execute(
        SqlConnection connection,
        string commandText,
        params SqlParameter[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SetCreatedAt(
        SqlConnection connection,
        DbTransaction transaction,
        string subjectValue,
        DateTimeOffset createdAt)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = (SqlTransaction)transaction;
        command.CommandText = """
UPDATE workable.WorkEntries
SET CreatedAt = @CreatedAt
WHERE SubjectValue = @SubjectValue;

UPDATE queue
SET CreatedAt = @CreatedAt
FROM workable.WorkQueueEntries queue
INNER JOIN workable.WorkEntries entries
    ON entries.WorkerId = queue.WorkerId
WHERE entries.SubjectValue = @SubjectValue;
""";
        AddParameter(command, "@CreatedAt", createdAt);
        AddParameter(command, "@SubjectValue", subjectValue);
        await command.ExecuteNonQueryAsync();
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static async Task<IReadOnlyList<WorkQueueDurabilityEntry>> ClaimReady(
        IWorkPersistenceStore store,
        string ownerId,
        int batchSize,
        string? workSystemName = null)
    {
        var entries = new List<WorkQueueDurabilityEntry>();
        await foreach (var entry in store.ClaimReady(
            new WorkQueueDurabilityClaimRequest(
                WorkSystemName: workSystemName,
                OwnerId: ownerId,
                BatchSize: batchSize,
                LeaseDuration: TimeSpan.FromMinutes(1))))
        {
            entries.Add(entry);
        }

        return entries;
    }

    private static async Task<IReadOnlyList<WorkQueueDurabilityFailedEntry>> ClaimFailed(
        IWorkPersistenceStore store,
        string ownerId,
        int batchSize,
        string? workSystemName = null)
    {
        var entries = new List<WorkQueueDurabilityFailedEntry>();
        await foreach (var entry in store.ClaimFailed(
            new WorkQueueDurabilityClaimRequest(
                WorkSystemName: workSystemName,
                OwnerId: ownerId,
                BatchSize: batchSize,
                LeaseDuration: TimeSpan.FromMinutes(1))))
        {
            entries.Add(entry);
        }

        return entries;
    }

    private static async Task InsertDurableRow(
        SqlConnection connection,
        WorkerId workerId,
        string definitionName,
        string subjectValue,
        DateTimeOffset createdAt,
        bool includeQueueEntry = true,
        bool hasIdempotencyReservation = true,
        string? leaseId = null,
        DateTimeOffset? leaseExpiresAt = null,
        WorkInput? input = null,
        WorkConfiguration? configuration = null)
    {
        var rowInput = input ?? WorkInput.Empty.WithSubject(new WorkSubjectId("order", subjectValue));
        var rowConfiguration = configuration ?? WorkConfiguration.Default with
        {
            Coordination = WorkCoordinationConfiguration.Default with
            {
                IsEnabled = true,
                Storage = WorkCoordinationStorage.Persistent,
                Durability = new WorkQueueDurabilityConfiguration
                {
                    IsEnabled = true,
                },
                Idempotency = WorkIdempotencyConfiguration.Default with
                {
                    IsEnabled = true,
                },
            },
        };

        await using var command = connection.CreateCommand();
        command.CommandText = """
INSERT INTO workable.WorkEntries
(
    WorkerId,
    WorkSystemName,
    DefinitionName,
    HasIdempotencyReservation,
    SubjectType,
    SubjectValue,
    InputJson,
    OptionsJson,
    ConfigurationJson,
    OriginJson,
    CreatedAt
)
VALUES
(
    @WorkerId,
    @WorkSystemName,
    @DefinitionName,
    @HasIdempotencyReservation,
    @SubjectType,
    @SubjectValue,
    @InputJson,
    @OptionsJson,
    @ConfigurationJson,
    @OriginJson,
    @CreatedAt
);

IF @IncludeQueueEntry = 1
BEGIN
    INSERT INTO workable.WorkQueueEntries
    (
        WorkerId,
        WorkSystemName,
        DefinitionName,
        HasPersistentConcurrency,
        ConcurrencyScope,
        ConcurrencyMaximumCapacity,
        SubjectType,
        SubjectValue,
        ConcurrencyType,
        ConcurrencyValue,
        CreatedAt,
        LeaseId,
        LeaseExpiresAt,
        ConcurrencyBucket
    )
    VALUES
    (
        @WorkerId,
        @WorkSystemName,
        @DefinitionName,
        @HasPersistentConcurrency,
        @ConcurrencyScope,
        @ConcurrencyMaximumCapacity,
        @SubjectType,
        @SubjectValue,
        @ConcurrencyType,
        @ConcurrencyValue,
        @CreatedAt,
        @LeaseId,
        @LeaseExpiresAt,
        CASE
            WHEN @HasPersistentConcurrency = 1 AND @LeaseId IS NOT NULL THEN N'Executing'
            ELSE NULL
        END
    );
END;
""";
        var hasPersistentConcurrency = rowConfiguration.Coordination.IsPersistentConcurrencyEnabled;
        var subjectId = rowInput.SubjectId;
        command.Parameters.AddWithValue("@WorkerId", workerId.Value);
        command.Parameters.AddWithValue("@WorkSystemName", "default");
        command.Parameters.AddWithValue("@DefinitionName", definitionName);
        command.Parameters.AddWithValue("@IncludeQueueEntry", includeQueueEntry);
        command.Parameters.AddWithValue("@HasIdempotencyReservation", hasIdempotencyReservation);
        command.Parameters.AddWithValue("@HasPersistentConcurrency", hasPersistentConcurrency);
        command.Parameters.AddWithValue(
            "@ConcurrencyScope",
            hasPersistentConcurrency ? rowConfiguration.Coordination.Concurrency.Scope.ToString() : DBNull.Value);
        command.Parameters.AddWithValue(
            "@ConcurrencyMaximumCapacity",
            hasPersistentConcurrency ? rowConfiguration.Coordination.Concurrency.MaximumCapacity : DBNull.Value);
        command.Parameters.AddWithValue("@SubjectType", (object?)subjectId?.Type ?? DBNull.Value);
        command.Parameters.AddWithValue("@SubjectValue", (subjectId is { } subject ? subject.Value : null) ?? subjectValue);
        var concurrencyKey = rowInput.ConcurrencyKey;
        command.Parameters.AddWithValue("@ConcurrencyType", concurrencyKey is null ? DBNull.Value : concurrencyKey.Value.Type);
        command.Parameters.AddWithValue("@ConcurrencyValue", concurrencyKey is null ? DBNull.Value : concurrencyKey.Value.Value);
        command.Parameters.AddWithValue(
            "@InputJson",
            JsonSerializer.Serialize(
                rowInput,
                DurableJsonOptions));
        command.Parameters.AddWithValue("@OptionsJson", JsonSerializer.Serialize(WorkerOptions.Default, DurableJsonOptions));
        command.Parameters.AddWithValue(
            "@ConfigurationJson",
            JsonSerializer.Serialize(rowConfiguration, DurableJsonOptions));
        command.Parameters.AddWithValue(
            "@OriginJson",
            JsonSerializer.Serialize(
                WorkOrigin.Create(WorkInvocationChannel.InProcess),
                DurableJsonOptions));
        command.Parameters.AddWithValue("@CreatedAt", createdAt);
        command.Parameters.AddWithValue("@LeaseId", (object?)leaseId ?? DBNull.Value);
        command.Parameters.AddWithValue("@LeaseExpiresAt", (object?)leaseExpiresAt ?? DBNull.Value);

        await command.ExecuteNonQueryAsync();
    }

    private static void DurableOrderedConfiguration(IWorkConfigurationBuilder configuration)
        => configuration
            .QueueDurably()
            .LimitConcurrency(
                maximumCapacity: 1,
                scope: WorkConcurrencyScope.PerConcurrencyKey,
                blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);

    private static WorkConfiguration DurablePersistenceConcurrencyConfiguration(
        int maximumCapacity = 1,
        WorkConcurrencyScope scope = WorkConcurrencyScope.PerConcurrencyKey,
        bool enableIdempotency = true)
        => WorkConfiguration.Default with
        {
            Coordination = WorkCoordinationConfiguration.Default with
            {
                IsEnabled = true,
                Storage = WorkCoordinationStorage.Persistent,
                Durability = new WorkQueueDurabilityConfiguration
                {
                    IsEnabled = true,
                },
                Idempotency = WorkIdempotencyConfiguration.Default with
                {
                    IsEnabled = enableIdempotency,
                },
                Concurrency = WorkConcurrencyConfiguration.Default with
                {
                    IsEnabled = true,
                    MaximumCapacity = maximumCapacity,
                    Scope = scope,
                    BlockingMode = WorkConcurrencyBlockingMode.WhileExecuting,
                    LimitReachedBehavior = WorkConcurrencyLimitReachedBehavior.DeferStart,
                },
            },
        };

    private static WorkInput DurableConcurrencyInput(string subjectValue)
        => WorkInput.Empty
            .WithSubject(new WorkSubjectId("order", subjectValue))
            .WithConcurrencyKey(new WorkConcurrencyKey("persistent-concurrency", "shared"));

    private static WorkInput OrderedInput(string value)
        => WorkInput.Empty
            .WithSubject(new WorkSubjectId("order", value))
            .WithConcurrencyKey(new WorkConcurrencyKey("startup-order", "shared"));

    private static async Task StartWithTimeout(IWorkSystem system)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await system.Start(timeout.Token);
    }

    private static async Task StopWithTimeout(IWorkSystem system)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await system.Stop(cancellationToken: timeout.Token);
    }

    private static async Task<WorkCompletion> WaitForCompletion(IWorkerHandle handle)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await handle.WaitForCompletion(timeout.Token);
    }

    private static async Task WaitWithTimeout(Task task)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await task.WaitAsync(timeout.Token);
    }

    private static async Task<T> WaitWithTimeout<T>(Task<T> task)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await task.WaitAsync(timeout.Token);
    }

    private static async Task<T> Scalar<T>(SqlConnection connection, string commandText)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        var value = await command.ExecuteScalarAsync();
        if (value is null or DBNull)
        {
            throw new InvalidOperationException("Expected SQL scalar query to return a value.");
        }

        return (T)Convert.ChangeType(value, typeof(T));
    }

    private static async Task<T?> Scalar<T>(
        SqlConnection connection,
        string commandText,
        params SqlParameter[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.Parameters.AddRange(parameters);
        var value = await command.ExecuteScalarAsync();
        if (value is null or DBNull)
        {
            return default;
        }

        return (T?)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    private static Task<int> CountRowsForSubject(SqlConnection connection, string subjectValue)
        => Scalar<int>(connection, $"""
SELECT COUNT(*)
FROM workable.WorkEntries
WHERE SubjectValue = N'{Escape(subjectValue)}';
""");

    private static Task<int> CountReadableRowsForSubject(SqlConnection connection, string subjectValue)
        => Scalar<int>(connection, $"""
SELECT COUNT(*)
FROM workable.WorkEntries WITH (READPAST)
WHERE SubjectValue = N'{Escape(subjectValue)}';
""");

    private static async Task<DateTimeOffset> ReadLeaseExpiry(SqlConnection connection, WorkerId workerId)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
SELECT LeaseExpiresAt
FROM workable.WorkQueueEntries
WHERE WorkerId = @WorkerId;
""";
        command.Parameters.AddWithValue("@WorkerId", workerId.Value);
        var value = await command.ExecuteScalarAsync();
        return value is DateTimeOffset dateTimeOffset
            ? dateTimeOffset
            : throw new InvalidOperationException("Expected durable row to have a lease expiry.");
    }

    private static async Task WaitForEntryCount(SqlConnection connection, string subjectValue, int expected)
        => await TestEventually.Until(
            async () => await CountRowsForSubject(connection, subjectValue) == expected,
            $"Expected SQL Server work entry count for subject '{subjectValue}' to become {expected}.");

    private static async Task<object> StartWorkflow(IWorkSystem system, string workflowName)
    {
        var runtime = system.GetType()
            .GetProperty("WorkflowRuntime", BindingFlags.Instance | BindingFlags.NonPublic)?
            .GetValue(system)
            ?? throw new InvalidOperationException("Expected workflow runtime property.");
        var startTask = (Task)(runtime.GetType()
            .GetMethod(
                "Start",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: [typeof(string), typeof(WorkRequestContext), typeof(CancellationToken)],
                modifiers: null)?
            .Invoke(
                runtime,
                [workflowName, WorkRequestContext.Create(WorkInvocationChannel.InProcess), CancellationToken.None])
            ?? throw new InvalidOperationException("Expected workflow start task."));
        await startTask;
        return startTask.GetType().GetProperty("Result")?.GetValue(startTask)
            ?? throw new InvalidOperationException("Expected workflow start handle.");
    }

    private static async Task<object> ExecuteWorkflowAction(
        IWorkSystem system,
        WorkflowRunId runId,
        string actionName)
    {
        var runtime = system.GetType()
            .GetProperty("WorkflowRuntime", BindingFlags.Instance | BindingFlags.NonPublic)?
            .GetValue(system)
            ?? throw new InvalidOperationException("Expected workflow runtime property.");
        var executeMethod = runtime.GetType()
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(method =>
            {
                if (!string.Equals(method.Name, "Execute", StringComparison.Ordinal))
                {
                    return false;
                }

                var parameters = method.GetParameters();
                return parameters.Length == 4 &&
                    parameters[0].ParameterType == typeof(WorkflowRunId) &&
                    parameters[2].ParameterType == typeof(WorkRequestContext) &&
                    parameters[3].ParameterType == typeof(CancellationToken);
            });
        var actionParameterType = executeMethod.GetParameters()[1].ParameterType;
        var action = Enum.Parse(actionParameterType, actionName, ignoreCase: false);
        var task = (Task)executeMethod.Invoke(
            runtime,
            [runId, action, WorkRequestContext.Create(WorkInvocationChannel.InProcess), CancellationToken.None])!;
        await task.WaitAsync(CancellationToken.None);
        return task.GetType().GetProperty("Result")?.GetValue(task)
            ?? throw new InvalidOperationException("Expected workflow action outcome.");
    }

    private static async Task<object> WaitForWorkflowCompletion(object handle)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var waitTask = (Task)handle.GetType()
            .GetMethod("WaitForCompletion", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?
            .Invoke(handle, [timeout.Token])!;
        await waitTask.WaitAsync(timeout.Token);
        return waitTask.GetType().GetProperty("Result")?.GetValue(waitTask)
            ?? throw new InvalidOperationException("Expected workflow completion result.");
    }

    private static bool IsWorkflowAccepted(object handle)
    {
        var startOutcome = handle.GetType().GetProperty("StartOutcome")?.GetValue(handle)
            ?? throw new InvalidOperationException("Expected workflow start outcome.");
        return (bool)(startOutcome.GetType().GetProperty("IsAccepted")?.GetValue(startOutcome) ?? false);
    }

    private static bool WorkflowActionAccepted(object outcome)
        => (bool)(outcome.GetType().GetProperty("IsAccepted")?.GetValue(outcome) ?? false);

    private static WorkflowRunId RequiredWorkflowRunId(object handle)
        => handle.GetType().GetProperty("RunId")?.GetValue(handle) is WorkflowRunId runId
            ? runId
            : throw new InvalidOperationException("Expected workflow run id.");

    private static string? WorkflowCompletionStatus(object completion)
        => completion.GetType().GetProperty("Status")?.GetValue(completion)?.ToString();

    private static string? WorkflowStatus(IWorkSystem system, WorkflowRunId runId)
    {
        var snapshot = WorkflowSnapshot(system, runId);
        return snapshot?.GetType().GetProperty("Status")?.GetValue(snapshot)?.ToString();
    }

    private static IReadOnlyList<WorkerId> WorkflowStepWorkerIds(
        IWorkSystem system,
        WorkflowRunId runId,
        string stepName)
    {
        var snapshot = WorkflowSnapshot(system, runId)
            ?? throw new InvalidOperationException("Expected workflow snapshot.");
        var steps = (System.Collections.IEnumerable)(snapshot.GetType().GetProperty("Steps")?.GetValue(snapshot)
            ?? throw new InvalidOperationException("Expected workflow steps."));
        var step = steps.Cast<object>().Single(candidate => string.Equals(
            candidate.GetType().GetProperty("Name")?.GetValue(candidate)?.ToString(),
            stepName,
            StringComparison.Ordinal));
        var workerIds = (System.Collections.IEnumerable)(step.GetType().GetProperty("WorkerIds")?.GetValue(step)
            ?? throw new InvalidOperationException("Expected workflow step worker ids."));
        return [.. workerIds.Cast<WorkerId>()];
    }

    private static object? WorkflowSnapshot(IWorkSystem system, WorkflowRunId runId)
    {
        var runtime = system.GetType()
            .GetProperty("WorkflowRuntime", BindingFlags.Instance | BindingFlags.NonPublic)?
            .GetValue(system)
            ?? throw new InvalidOperationException("Expected workflow runtime property.");
        return runtime.GetType()
            .GetMethod("Get", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?
            .Invoke(runtime, [runId]);
    }

    private static WorkflowRunPersistenceRecord CreateWorkflowRun(
        string systemName,
        string definitionName)
    {
        var workerId = WorkerId.New();
        var definition = WorkflowDefinition.Create(definitionName);
        return new WorkflowRunPersistenceRecord(
            systemName,
            WorkflowRunId.New(),
            definition.Version,
            definitionName,
            WorkInput.FromValue(new WorkflowSqlInput("sql-input")),
            WorkRequestContext.Create(
                WorkInvocationChannel.InProcess,
                new WorkActor("workflow-sql-user", "Workflow SQL User"),
                isAuthenticated: true),
            WorkflowRunStatus.Running,
            [
                new WorkflowStepPersistenceRecord(
                    "dispatch",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Completed,
                    [workerId],
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    []),
            ],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null,
            [],
            [
                new WorkflowChildReceipt(
                    workerId,
                    "dispatch",
                    definitionName,
                    WorkerState.Completed,
                    DateTimeOffset.UtcNow,
                    [WorkMessage.Info("workflow.child.completed", "Child completed.")],
                    WorkOutput.Empty),
            ],
            "sql-test-workflow-fingerprint",
            "Stop",
            WorkRequestContext.Create(
                WorkInvocationChannel.HttpApi,
                new WorkActor("workflow-cancel-user", "Workflow Cancel User"),
                description: "Cancel for deployment",
                isAuthenticated: true));
    }

    private sealed record WorkflowSqlInput(string Value);

    private sealed class ForeignDurabilityTransaction : IWorkQueueDurabilityTransaction;

    private static T InvokeDurabilityHelper<T>(string methodName, object? argument)
        => (T)typeof(WorkableSqlServerQueueDurabilityStore)
            .GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [argument])!;

    private static SqlException CreateSqlException(int number, byte errorClass)
    {
        var errorConstructor = typeof(SqlError)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .OrderByDescending(constructor => constructor.GetParameters().Length)
            .First();
        var errorArguments = errorConstructor.GetParameters()
            .Select(parameter => parameter.Name switch
            {
                "infoNumber" or "number" => (object?)number,
                "errorState" or "state" => (byte)1,
                "errorClass" or "class" => errorClass,
                "server" => "coverage-server",
                "errorMessage" or "message" => "coverage failure",
                "procedure" => "coverage-procedure",
                "lineNumber" => 1,
                "win32ErrorCode" => Activator.CreateInstance(parameter.ParameterType),
                "exception" => null,
                _ => parameter.HasDefaultValue
                    ? parameter.DefaultValue
                    : parameter.ParameterType.IsValueType
                        ? Activator.CreateInstance(parameter.ParameterType)
                        : null,
            })
            .ToArray();
        var error = (SqlError)errorConstructor.Invoke(errorArguments);
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection)
            .GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(errors, [error]);
        var create = typeof(SqlException)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(method => method.Name == "CreateException")
            .First(method => method.GetParameters() is var parameters &&
                parameters.Length >= 2 &&
                parameters[0].ParameterType == typeof(SqlErrorCollection) &&
                parameters[1].ParameterType == typeof(string));
        var createArguments = create.GetParameters()
            .Select((parameter, index) => index switch
            {
                0 => (object?)errors,
                1 => "coverage",
                _ => parameter.HasDefaultValue
                    ? parameter.DefaultValue
                    : parameter.ParameterType.IsValueType
                        ? Activator.CreateInstance(parameter.ParameterType)
                        : null,
            })
            .ToArray();
        return (SqlException)create.Invoke(null, createArguments)!;
    }

    private static Task<T> InvokeSchemaScalar<T>(SqlConnection connection, string commandText)
        => (Task<T>)typeof(WorkableSqlServerSchema)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "Scalar" && method.IsGenericMethodDefinition)
            .MakeGenericMethod(typeof(T))
            .Invoke(
                null,
                [connection, commandText, SchemaName, CancellationToken.None, null, null])!;

    private static object? InvokeGenericDurabilityHelper(string methodName, Type typeArgument, object? argument)
        => typeof(WorkableSqlServerQueueDurabilityStore)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == methodName && method.IsGenericMethodDefinition)
            .MakeGenericMethod(typeArgument)
            .Invoke(null, [argument]);

    private static string SerializePrivatePayload(string methodName, object argument)
    {
        var payload = typeof(WorkableSqlServerQueueDurabilityStore)
            .GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [argument])!;
        return JsonSerializer.Serialize(payload, payload.GetType(), DurableJsonOptions);
    }

    private static object? InvokeGenericDurabilityReader(
        string methodName,
        Type typeArgument,
        DbDataReader reader,
        int ordinal)
        => typeof(WorkableSqlServerQueueDurabilityStore)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == methodName && method.IsGenericMethodDefinition)
            .MakeGenericMethod(typeArgument)
            .Invoke(null, [reader, ordinal]);

    private static object? InvokeDurabilityReader(string methodName, DbDataReader reader, int ordinal)
        => typeof(WorkableSqlServerQueueDurabilityStore)
            .GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [reader, ordinal]);

    private static DataTableReader CreateStringReader(object value)
    {
        using var table = new DataTable();
        table.Columns.Add("Payload", typeof(string));
        table.Rows.Add(value);
        return table.CreateDataReader();
    }

    private static WorkQueueDurabilityEnqueueRequest CreateDurableEnqueueRequest(
        WorkSystemId systemId,
        string systemName,
        WorkerId workerId,
        string definitionName,
        string subjectValue,
        IWorkQueueDurabilityTransaction? transaction,
        bool enableIdempotency = true,
        WorkerOptions? options = null)
        => new(
            systemId,
            systemName,
            workerId,
            WorkDefinition.Create(definitionName),
            WorkInput.Empty.WithSubject(new WorkSubjectId("order", subjectValue)),
            options ?? WorkerOptions.Default,
            DurablePersistenceConcurrencyConfiguration(enableIdempotency: enableIdempotency),
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            DateTimeOffset.UtcNow,
            enableIdempotency ? new WorkQueueDurabilityIdempotency(new WorkSubjectId("order", subjectValue)) : null,
            transaction);

    private static WorkQueueDurabilityEnqueueRequest CreateNonConcurrentDurableEnqueueRequest(
        WorkSystemId systemId,
        WorkerId workerId,
        string definitionName,
        string subjectValue)
        => new(
            systemId,
            "default",
            workerId,
            WorkDefinition.Create(definitionName),
            WorkInput.Empty.WithSubject(new WorkSubjectId("order", subjectValue)),
            WorkerOptions.Default,
            WorkConfiguration.Default with
            {
                Coordination = WorkCoordinationConfiguration.Default with
                {
                    IsEnabled = true,
                    Storage = WorkCoordinationStorage.Persistent,
                    Durability = new WorkQueueDurabilityConfiguration
                    {
                        IsEnabled = true,
                    },
                },
            },
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            DateTimeOffset.UtcNow,
            Idempotency: null,
            Transaction: null);

    private static async Task WaitForFailedEntryRetained(SqlConnection connection, string subjectValue)
        => await TestEventually.Until(
            async () => await CountFailedRetainedRowsForSubject(connection, subjectValue) == 1,
            $"Expected failed SQL Server work entry for subject '{subjectValue}' to be retained.");

    private static IEnumerable<WorkProfileSnapshotNode> Flatten(WorkProfileSnapshotNode node)
    {
        yield return node;
        foreach (var child in node.Children)
        {
            foreach (var descendant in Flatten(child))
            {
                yield return descendant;
            }
        }
    }

    private static async Task ExpireLease(SqlConnection connection, string subjectValue)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
UPDATE queue
SET LeaseExpiresAt = DATEADD(second, -1, SYSDATETIMEOFFSET())
FROM workable.WorkQueueEntries queue
INNER JOIN workable.WorkEntries entries
    ON entries.WorkerId = queue.WorkerId
WHERE entries.SubjectValue = N'{Escape(subjectValue)}';
""";
        await command.ExecuteNonQueryAsync();
    }

    private static WorkerId RequiredWorkerId(IWorkerHandle handle)
        => handle.WorkerId ?? throw new InvalidOperationException("Expected worker id.");

    private static async Task WaitForWorkerState(IWorkSystem system, WorkerId workerId, WorkerState state)
        => await TestEventually.Until(
            async () => (await system.Query.Worker(workerId))?.State == state,
            $"Expected worker '{workerId.Value:D}' to reach state '{state}'.");

    private static async Task<WorkScheduleOccurrence> WaitForSqlOccurrence(
        IWorkScheduler scheduler,
        WorkScheduleId scheduleId)
    {
        WorkScheduleOccurrence? occurrence = null;
        await TestEventually.Until(
            async () =>
            {
                occurrence = (await scheduler.ListOccurrences(scheduleId)).Occurrences.FirstOrDefault();
                return occurrence is not null;
            },
            $"Expected SQL schedule '{scheduleId}' to retain an occurrence.",
            timeout: TimeSpan.FromSeconds(10));
        return occurrence!;
    }

    private static WorkSchedulePersistenceRecord CreateSqlScheduleRecord(
        WorkScheduleId scheduleId,
        string definitionName,
        WorkScheduleTiming timing,
        DateTimeOffset createdAt)
    {
        var context = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("sql-schedule-test"),
            isAuthenticated: true);
        return new(
            new WorkScheduleSnapshot(
                scheduleId,
                WorkSystemName: null,
                definitionName,
                timing,
                Input: null,
                WorkerOptions: null,
                WorkScheduleStatus.Active,
                createdAt,
                context.Actor,
                timing.FirstRunAt,
                LastRunAt: null,
                CanceledAt: null,
                CanceledBy: null),
            context,
            WorkScheduleExecutionGrant.Unrestricted);
    }

    private async Task<(long OccurrenceCount, long PayloadSizeBytes)> ReadOccurrenceUsage(
        string persistenceScope,
        string workSystemName)
    {
        await using var connection = await this.OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = """
SELECT OccurrenceCount, PayloadSizeBytes
FROM workable.WorkScheduleOccurrenceUsage
WHERE PersistenceScope = @PersistenceScope
  AND WorkSystemName = @WorkSystemName;
""";
        command.Parameters.AddWithValue("@PersistenceScope", persistenceScope);
        command.Parameters.AddWithValue("@WorkSystemName", workSystemName);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "Expected the work-system occurrence usage row to exist.");
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static WorkScheduleStoreCreateRequest CreateStoreRequest(
        WorkSchedulePersistenceRecord record,
        int maximumActiveSchedules = WorkSystemSchedulingConfiguration.DefaultMaximumActiveSchedules,
        int maximumActiveSchedulesPerDefinition = WorkSystemSchedulingConfiguration.DefaultMaximumActiveSchedulesPerDefinition,
        int maximumActiveSchedulesPerActor = WorkSystemSchedulingConfiguration.DefaultMaximumActiveSchedulesPerActor,
        long payloadSizeBytes = 100,
        long maximumSchedulePayloadBytes = WorkSystemSchedulingConfiguration.DefaultMaximumSchedulePayloadBytes,
        int maximumRetainedSchedules = WorkSystemSchedulingConfiguration.DefaultMaximumRetainedSchedules,
        int maximumRetainedSchedulesPerActor = WorkSystemSchedulingConfiguration.DefaultMaximumRetainedSchedulesPerActor,
        long maximumRetainedPayloadBytes = WorkSystemSchedulingConfiguration.DefaultMaximumRetainedPayloadBytes,
        long maximumRetainedPayloadBytesPerActor = WorkSystemSchedulingConfiguration.DefaultMaximumRetainedPayloadBytesPerActor,
        long cancellationPayloadReserveBytes = 0)
        => new(
            record,
            payloadSizeBytes,
            maximumSchedulePayloadBytes,
            maximumActiveSchedules,
            maximumActiveSchedulesPerDefinition,
            maximumActiveSchedulesPerActor,
            maximumRetainedSchedules,
            maximumRetainedSchedulesPerActor,
            maximumRetainedPayloadBytes,
            maximumRetainedPayloadBytesPerActor,
            cancellationPayloadReserveBytes);

    private static WorkScheduleOccurrence CreateSqlOccurrence(
        WorkScheduleId scheduleId,
        WorkScheduleClaim claim,
        DateTimeOffset attemptedAt,
        WorkerId workerId)
        => new(
            Guid.NewGuid(),
            scheduleId,
            claim.ScheduledAt,
            attemptedAt,
            WorkScheduleOccurrenceStatus.Accepted,
            WorkQueueStatus.Accepted,
            workerId,
            [],
            attemptedAt + TimeSpan.FromDays(1));

    private static ServiceProvider CreateScheduledSqlHost(IWorkScheduleStore store, Action execute)
        => new ServiceCollection()
            .AddSingleton<IWorkScheduleStore>(store)
            .AddWorkableSystem(builder => builder
                .RequireAuthorization(false)
                .EnableScheduling()
                .AddWork(
                    WorkDefinition.Create("sql.schedule.multi-host"),
                    (_, _, _) =>
                    {
                        execute();
                        return Task.FromResult(WorkExecutionResult.Success());
                    }))
            .BuildServiceProvider();

    private static Task<int> CountFailedRetainedRowsForSubject(SqlConnection connection, string subjectValue)
        => Scalar<int>(connection, $"""
SELECT COUNT(*)
FROM workable.WorkEntries entries
INNER JOIN workable.WorkQueueEntries queue
    ON queue.WorkerId = entries.WorkerId
WHERE entries.SubjectValue = N'{Escape(subjectValue)}'
  AND entries.FailedAt IS NOT NULL
  AND queue.Disposition = N'Failed';
""");

    private static string Quote(string identifier)
        => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

    private static string Escape(string value)
        => value.Replace("'", "''", StringComparison.Ordinal);

    private sealed class FirstClaimCoordinator(int participantCount)
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public int Arrivals => Volatile.Read(ref this.arrivals);

        public async Task Arrive(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref this.arrivals) == participantCount)
            {
                this.ready.TrySetResult();
            }

            await this.ready.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class CoordinatedScheduleStore(
        IWorkScheduleStore inner,
        FirstClaimCoordinator coordinator) : IWorkScheduleStore
    {
        private int participated;
        private int claimCalls;

        public int ClaimCalls => Volatile.Read(ref this.claimCalls);

        public Task Initialize(WorkScheduleStoreInitializationContext context, CancellationToken cancellationToken = default)
            => inner.Initialize(context, cancellationToken);

        public Task<WorkScheduleStoreCreationStatus> Create(
            WorkScheduleStoreCreateRequest request,
            CancellationToken cancellationToken = default)
            => inner.Create(request, cancellationToken);

        public Task<WorkSchedulePersistenceRecord?> Get(
            WorkScheduleStoreReadRequest request,
            CancellationToken cancellationToken = default)
            => inner.Get(request, cancellationToken);

        public Task<IReadOnlyList<WorkScheduleSummary>> List(
            WorkScheduleStoreListRequest request,
            CancellationToken cancellationToken = default)
            => inner.List(request, cancellationToken);

        public Task<WorkSchedulePersistenceRecord?> Cancel(
            WorkScheduleStoreCancelRequest request,
            CancellationToken cancellationToken = default)
            => inner.Cancel(request, cancellationToken);

        public async Task<IReadOnlyList<WorkScheduleClaim>> ClaimDue(
            WorkScheduleClaimRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.claimCalls);
            if (Interlocked.CompareExchange(ref this.participated, 1, 0) == 0)
            {
                await coordinator.Arrive(cancellationToken);
            }

            return await inner.ClaimDue(request, cancellationToken);
        }

        public async Task<IReadOnlyList<WorkScheduleClaim>> ClaimDueAndObserveHost(
            WorkScheduleClaimRequest request,
            WorkScheduleHostObservation observation,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.claimCalls);
            if (Interlocked.CompareExchange(ref this.participated, 1, 0) == 0)
            {
                await coordinator.Arrive(cancellationToken);
            }

            return await inner.ClaimDueAndObserveHost(request, observation, cancellationToken);
        }

        public Task EndHost(WorkScheduleHostEnd hostEnd, CancellationToken cancellationToken = default)
            => inner.EndHost(hostEnd, cancellationToken);

        public Task<IReadOnlySet<DateTimeOffset>> FindAvailableTimes(
            WorkScheduleHostAvailabilityRequest request,
            CancellationToken cancellationToken = default)
            => inner.FindAvailableTimes(request, cancellationToken);

        public Task CompleteClaim(WorkScheduleClaimCompletion completion, CancellationToken cancellationToken = default)
            => inner.CompleteClaim(completion, cancellationToken);

        public Task<bool> BeginDispatch(WorkScheduleDispatchStart dispatch, CancellationToken cancellationToken = default)
            => inner.BeginDispatch(dispatch, cancellationToken);

        public Task ReleaseClaim(WorkScheduleClaimRelease release, CancellationToken cancellationToken = default)
            => inner.ReleaseClaim(release, cancellationToken);

        public Task<IReadOnlyList<WorkScheduleOccurrence>> ListOccurrences(
            WorkScheduleOccurrenceReadRequest request,
            CancellationToken cancellationToken = default)
            => inner.ListOccurrences(request, cancellationToken);

        public Task<int> DeleteExpiredOccurrences(
            WorkScheduleOccurrenceExpirationRequest request,
            CancellationToken cancellationToken = default)
            => inner.DeleteExpiredOccurrences(request, cancellationToken);

        public Task<int> DeleteExpiredSchedules(
            WorkScheduleExpirationRequest request,
            CancellationToken cancellationToken = default)
            => inner.DeleteExpiredSchedules(request, cancellationToken);
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "Workable.SqlServer.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ApprovalHistoryProjectsOnlyTheStoredDecision(bool forever, bool fail)
    {
        var retention = forever ? WorkApprovalRetention.Forever : WorkApprovalRetention.For(TimeSpan.FromMinutes(15));
        var history = new WorkApprovalHistoryOptions
        {
            Retention = retention,
            Project = payload => fail
                ? throw new InvalidOperationException("private-exception")
                : new WorkApprovalDetails(null, "safe", "verified", null, "{}"),
        };
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(new WorkableSqlServerQueueDurabilityOptions
            {
                ConnectionString = this.ConnectionString,
                ApprovalHistory = history,
            })
            .AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("dispatch"),
                (context, input, _) =>
                {
                    Assert.Equal("private-subject", input!.SubjectId!.Value.Value);
                    Assert.Equal("private-reason", context.Resolution!.Response);
                    context.Suspend("pending", checkpoint: 12);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, config => config.QueueDurably().RequireApproval().EnableCheckpoints().EnableSuspensions()))
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var maker = await system.CreateSession(WorkRequestContext.Create(WorkInvocationChannel.InProcess,
            new WorkActor("maker", "private-name"), description: "private-request", isAuthenticated: true));
        var reviewer = await system.CreateSession(WorkRequestContext.Create(WorkInvocationChannel.InProcess,
            new WorkActor("reviewer", Email: "private-email"), isAuthenticated: true));
        var handle = await maker.Queue.Enqueue("dispatch", WorkInput.Empty.WithSubject(new WorkSubjectId("type", "private-subject")));
        var pending = (await WaitForCompletion(handle)).Worker!;
        Assert.True((await reviewer.Workers.Execute(pending.Version,
            new WorkerActionRequest(WorkAction.Approve, "private-reason"))).IsAccepted);
        await WaitForWorkerState(system, pending.Id, WorkerState.Suspended);
        var current = (await system.Query.Worker(pending.Id))!;
        Assert.Equal("pending", current.Suspension!.Details);
        Assert.NotNull(current.CheckpointAt);
        var audit = Assert.Single(await reviewer.Workers.ApprovalHistory(pending.Id));
        Assert.Equal(audit.DecidedAt + retention.Duration, audit.RetainUntil);
        Assert.Equal(fail, audit.ProjectionFailed);
        Assert.Equal(fail ? null : "{}", audit.InputJson);
        Assert.Equal(fail ? "[omitted]" : "verified", audit.Request.Details);
        Assert.Equal(pending.Suspension!.Id, audit.Request.Id);
        Assert.Equal("maker", audit.Requester.Id);
        Assert.Equal("reviewer", audit.Reviewer.Id);
        Assert.Equal("Approve", audit.Decision);
        await using var connection = await this.OpenConnection();
        Assert.DoesNotContain("private-", await Scalar<string>(connection, "SELECT DecisionJson FROM workable.WorkApprovalHistory;"));
        var store = (IWorkLifecycleStore)provider.GetRequiredService<IWorkPersistenceStore>();
        // Move only the synthetic retention deadline, independently of live progress and worker cleanup.
        if (!forever)
        {
            await Execute(connection, "UPDATE workable.WorkApprovalHistory SET RetainUntil = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
            Assert.Empty(await reviewer.Workers.ApprovalHistory(pending.Id));
        }

        Assert.Equal(0, await store.DeleteExpiredApprovals("another", default));
        Assert.Equal(forever ? 0 : 1, await store.DeleteExpiredApprovals(null, default));
        Assert.Equal(forever ? 1 : 0, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkApprovalHistory;"));
        Assert.Equal(1, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkRecovery;"));
        Assert.Equal(current.Suspension, (await system.Query.Worker(pending.Id))!.Suspension);
        await system.Stop();
    }

    [Fact]
    public async Task ApprovalHistoryUpgradeKeepsLegacyDecisionsAndRuntimeReclaimsOnlyExpiredRows()
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var connection = await this.OpenConnection();
        await Execute(connection, """
            DROP INDEX IX_WorkApprovalHistory_Retention ON workable.WorkApprovalHistory;
            ALTER TABLE workable.WorkApprovalHistory DROP COLUMN RetainUntil;
            UPDATE workable.SchemaVersion SET Version = 5 WHERE Component = 'QueueDurability';
            INSERT workable.WorkApprovalHistory(RequestId, WorkSystemName, WorkerId, DecidedAt, DecisionJson)
            VALUES (NEWID(), 'default', NEWID(), '2000-01-01', N'{}');
            """);
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        Assert.Equal(1, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkApprovalHistory WHERE RetainUntil IS NULL;"));
        await Execute(connection, """
            INSERT workable.WorkApprovalHistory(RequestId, WorkSystemName, WorkerId, DecidedAt, DecisionJson, RetainUntil)
            SELECT TOP (501) NEWID(), 'default', NEWID(), '2000-01-01', N'{}', '2000-01-02'
            FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            """);
        var system = this.CreateSystem("test", (_, _, _) => throw new InvalidOperationException(), config => config.QueueDurably());
        await system.Start();
        await TestEventually.Until(async () => await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkApprovalHistory;") == 1,
            "Expected background retention to remove both expired batches.");
        Assert.Equal(1, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkApprovalHistory WHERE RetainUntil IS NULL;"));
        await system.Stop();
    }

    [Theory]
    [InlineData(WorkerState.Canceled, false)]
    [InlineData(WorkerState.Canceled, true)]
    [InlineData(WorkerState.Retrying, false)]
    [InlineData(WorkerState.Retrying, true)]
    [InlineData(WorkerState.Running, true)]
    [InlineData(WorkerState.Waiting, true)]
    public async Task SqlBoundaryWriteReconcilesUnderTheOriginalLease(WorkerState target, bool afterCommit)
    {
        var expiry = target == WorkerState.Canceled;
        var recurring = target == WorkerState.Waiting;
        var calls = 0;
        var services = new ServiceCollection().AddWorkableSqlServerDurableQueue(new WorkableSqlServerQueueDurabilityOptions
        {
            ConnectionString = this.ConnectionString,
            ApprovalHistory = new() { Project = _ => null },
        });
        var sqlFactory = services.Last(d => d.ServiceType == typeof(IWorkPersistenceStore)).ImplementationFactory!;
        services.AddSingleton<IWorkPersistenceStore>(sp =>
            new FaultingSqlLifecycleStore((IWorkPersistenceStore)sqlFactory(sp), target, afterCommit));
        await using var provider = services.AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("boundary"),
            (context, _, _) =>
            {
                var attempt = Interlocked.Increment(ref calls);
                if (recurring && attempt == 2)
                {
                    context.Fail("stop", "Stop recurring");
                }
                else if (!recurring && attempt == 1)
                {
                    context.Fail("retry", "Transient", transient: true);
                }
                return Task.FromResult(WorkExecutionResult.Success());
            }, config =>
            {
                config.QueueDurably();
                if (expiry)
                {
                    config.RequireApproval(TimeSpan.FromMilliseconds(500));
                }
                else if (recurring)
                {
                    config.UseRecurrence(WorkRecurrenceConfiguration.Every(TimeSpan.FromMilliseconds(250)) with { ContinueAfterFailure = false });
                }
                else
                {
                    config.RetryTransientFailures(1, TimeSpan.FromMilliseconds(250), TimeSpan.Zero);
                }
            })).BuildServiceProvider();

        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        var store = Assert.IsType<FaultingSqlLifecycleStore>(provider.GetRequiredService<IWorkPersistenceStore>());
        await system.Start();
        try
        {
            var handle = await system.Queue.Enqueue("boundary", WorkInput.Empty);
            var id = RequiredWorkerId(handle);
            if (expiry)
            {
                await WaitForWorkerState(system, id, WorkerState.Canceled);
                var decision = Assert.Single(await system.Workers.ApprovalHistory(id));
                Assert.Equal("Expired", decision.Decision);
                Assert.Null(decision.InputJson);
                Assert.Equal("[omitted]", decision.Request.Details);
                Assert.Equal(0, calls);
            }
            else
            {
                Assert.Equal(recurring ? WorkCompletionStatus.Failed : WorkCompletionStatus.Completed,
                    (await WaitForCompletion(handle)).Status);
                Assert.Equal(2, calls);
            }

            Assert.Equal(afterCommit ? 1 : 2, store.SaveAttempts);
            Assert.True(store.ReadBack);
            if (!recurring)
            {
                await using var connection = await this.OpenConnection();
                await TestEventually.Until(async () => await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkRecovery;") == 0,
                    "Expected the terminal worker to release its durable state.");
                Assert.Equal(expiry ? 1 : 0, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkApprovalHistory;"));
            }
        }
        finally
        {
            await system.Stop();
        }
    }

    // Faults bracket the actual SQL transaction. Fencing, reads, audit and cleanup all use real SQL.
    private sealed class FaultingSqlLifecycleStore(IWorkPersistenceStore sql, WorkerState target, bool afterCommit)
        : ITransactionalWorkflowReceiptStore, IWorkLifecycleStore, IWorkflowClaimStore, IUnusedWorkReservationStore
    {
        public Func<IReadOnlyList<WorkflowChildClaim>, Task>? BeforeValidation { get; set; }
        public Func<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>, Task>? AfterValidation { get; set; }

        public async Task<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>> ReadWorkflowClaims(
            string systemName, IReadOnlyList<WorkflowChildClaim> claims, CancellationToken token)
        {
            if (this.BeforeValidation is { } before) await before(claims);
            var rows = await ((IWorkflowClaimStore)sql).ReadWorkflowClaims(systemName, claims, token);
            if (this.AfterValidation is { } after) await after(rows);
            return rows;
        }

        public Task ReleaseUnusedReservation(WorkQueueDurabilityLease lease, CancellationToken token)
            => ((IUnusedWorkReservationStore)sql).ReleaseUnusedReservation(lease, token);

        public Task StageWorkflowChildReceipt(WorkflowRunPersistenceRecord run, IWorkflowPersistenceTransaction transaction, CancellationToken token)
            => ((ITransactionalWorkflowReceiptStore)sql).StageWorkflowChildReceipt(run, transaction, token);

        private readonly IWorkLifecycleStore lifecycle = (IWorkLifecycleStore)sql;
        public Func<Task>? BeforeCommit { get; set; }
        public Func<Task>? AfterCommit { get; set; }
        public Func<Task>? BeforeRetention { get; set; }
        public Func<WorkflowRunPersistenceRecord, bool, Task>? WorkflowWriteBoundary { get; set; }
        public Task InitializeWorkflows(WorkflowPersistenceInitializationContext context, CancellationToken token)
            => sql.InitializeWorkflows(context, token);
        public Func<bool, Task>? DispatchCommitBoundary { get; set; }
        public Func<Task>? BeforeDispatch { get; set; }
        public async Task<IWorkflowPersistenceTransaction> BeginWorkflowTransaction(WorkflowPersistenceTransactionRequest request, CancellationToken token)
        {
            if (this.BeforeDispatch is not null) await this.BeforeDispatch();
            var transaction = await sql.BeginWorkflowTransaction(request, token);
            return this.DispatchCommitBoundary is null ? transaction : new ObservedTransaction(transaction, this.DispatchCommitBoundary);
        }
        public bool RejectReceiptReadback { get; set; }
        public Action<WorkflowPersistenceReadRequest>? BeforeWorkflowRead { get; set; }
        public Func<WorkflowRunPersistenceRecord, Task>? OnRestore { get; set; }
        public Func<WorkflowRunPersistenceRecord, Task>? AfterScopedRead { get; set; }
        public Func<Task>? BeforeClaimReady { get; set; }
        public Action? AfterEmptyReadyClaim { get; set; }
        public Action<WorkApprovalRecord, bool>? ApprovalSaveBoundary { get; set; }
        public Func<Task>? BeforeApproval { get; set; }

        public IAsyncEnumerable<WorkflowRunPersistenceRecord> ListWorkflowRuns(WorkflowPersistenceReadRequest request, CancellationToken token)
        {
            if (this.RejectReceiptReadback && request.RunId.HasValue && request.Transaction is null)
                throw new TimeoutException("The child could not read its committed receipt.");
            this.BeforeWorkflowRead?.Invoke(request);
            var rows = sql.ListWorkflowRuns(request.Transaction is ObservedTransaction observed ? request with { Transaction = observed.Inner } : request, token);
            if (request.RunId.HasValue && this.AfterScopedRead is { } after) return ObserveRestore(rows, after);
            return request.RunId is null && this.OnRestore is { } onRestore ? ObserveRestore(rows, onRestore) : rows;
        }

        private static async IAsyncEnumerable<WorkflowRunPersistenceRecord> ObserveRestore(
            IAsyncEnumerable<WorkflowRunPersistenceRecord> rows, Func<WorkflowRunPersistenceRecord, Task> onRestore)
        {
            await foreach (var row in rows)
            {
                await onRestore(row);
                yield return row;
            }
        }
        public async Task UpsertWorkflowRun(WorkflowRunPersistenceRecord run, CancellationToken token)
        {
            if (this.WorkflowWriteBoundary is not null) await this.WorkflowWriteBoundary(run, false);
            await sql.UpsertWorkflowRun(run, token);
            if (this.WorkflowWriteBoundary is not null) await this.WorkflowWriteBoundary(run, true);
        }
        public Task UpsertWorkflowRun(WorkflowRunPersistenceRecord run, IWorkflowPersistenceTransaction transaction, CancellationToken token)
            => sql.UpsertWorkflowRun(run, transaction is ObservedTransaction observed ? observed.Inner : transaction, token);
        public Func<WorkflowRunId, Task>? BeforePurge { get; set; }
        public async Task DeleteWorkflowRun(WorkflowPersistenceDeleteRequest request, CancellationToken token)
        {
            if (this.BeforePurge is { } capture) await capture(request.RunId);
            await sql.DeleteWorkflowRun(request, token);
        }
        public Task DeleteWorkflowRun(WorkflowPersistenceDeleteRequest request, IWorkflowPersistenceTransaction transaction, CancellationToken token)
            => sql.DeleteWorkflowRun(request, transaction, token);
        public Task<bool> DurableWorkerExists(WorkerId id, CancellationToken token)
            => sql.DurableWorkerExists(id, token);
        public Task<IReadOnlySet<WorkerId>> DurableWorkersExist(IReadOnlyCollection<WorkerId> ids, CancellationToken token)
            => sql.DurableWorkersExist(ids, token);
        public bool SupportsFailedWorkerRecovery => sql.SupportsFailedWorkerRecovery;
        public bool OrderClaimsByName { get; set; }
        public IAsyncEnumerable<WorkQueueDurabilityFailedEntry> ClaimFailed(WorkQueueDurabilityClaimRequest request, CancellationToken token)
        {
            var failed = sql.ClaimFailed(request, token);
            return this.OrderClaimsByName ? OrderBatch(failed, e => e.DefinitionName) : failed;
        }

        // Preserve the provider's actual lease batch. Make record ordering deterministic.
        private static async IAsyncEnumerable<T> OrderBatch<T>(IAsyncEnumerable<T> batch, Func<T, string> name)
        {
            var entries = new List<T>();
            await foreach (var item in batch) entries.Add(item);
            foreach (var entry in entries.OrderBy(name, StringComparer.Ordinal)) yield return entry;
        }
        public async Task RetainFailed(IReadOnlyList<WorkQueueDurabilityFailureRequest> workers, CancellationToken token)
        {
            if (this.BeforeRetention is not null)
            {
                await this.BeforeRetention();
            }
            await sql.RetainFailed(workers, token);
        }
        // In the handoff test only the second host may compete for the replacement lease.
        public bool YieldToSecondHost { get; set; }
        public volatile bool YieldNextClaim;
        public bool ClaimOne { get; set; }
        public int SaveAttempts { get; private set; }
        public bool ReadBack { get; private set; }

        public async Task Save(WorkQueueDurabilityLease lease, WorkRecovery next, WorkApprovalRecord? audit, CancellationToken token)
        {
            var fail = next.State == target && ++this.SaveAttempts == 1;
            if (fail && !afterCommit)
            {
                if (this.BeforeCommit is not null)
                {
                    await this.BeforeCommit();
                }
                throw new TimeoutException("Before SQL save");
            }

            if (audit?.Decision == "Approve" && this.BeforeApproval is { } before) await before();
            if (audit is not null) this.ApprovalSaveBoundary?.Invoke(audit, false);
            try
            {
                await this.lifecycle.Save(lease, next, audit, token);
            }
            finally
            {
                if (audit is not null) this.ApprovalSaveBoundary?.Invoke(audit, true);
            }
            if (fail)
            {
                if (this.AfterCommit is not null)
                {
                    await this.AfterCommit();
                }
                throw new TimeoutException("After SQL commit");
            }
        }

        public Task<WorkRecovery?> Load(WorkQueueDurabilityLease lease, CancellationToken token)
        {
            this.ReadBack |= this.SaveAttempts > 0;
            return this.lifecycle.Load(lease, token);
        }

        public Task<bool> TryReserveExecution(WorkQueueDurabilityLease lease, CancellationToken token)
            => this.lifecycle.TryReserveExecution(lease, token);
        public Task<IReadOnlyList<WorkApprovalRecord>> ApprovalHistory(string? name, WorkerId id, CancellationToken token)
            => this.lifecycle.ApprovalHistory(name, id, token);
        public Task<int> DeleteExpiredApprovals(string? name, CancellationToken token)
            => this.lifecycle.DeleteExpiredApprovals(name, token);
        public Task Initialize(WorkQueueDurabilityInitializationContext context, CancellationToken token)
            => sql.Initialize(context, token);
        public Task Enqueue(WorkQueueDurabilityEnqueueRequest request, CancellationToken token)
        {
            if (request.Transaction is ObservedTransaction observed)
            {
                observed.Dispatching |= request.WorkflowProvenance?.StepName == "send";
                request = request with { Transaction = observed.Inner };
            }
            return sql.Enqueue(request, token);
        }
        public Task ReserveIdempotency(WorkIdempotencyPersistenceRequest request, CancellationToken token)
            => sql.ReserveIdempotency(request, token);
        public async IAsyncEnumerable<WorkQueueDurabilityEntry> ClaimReady(WorkQueueDurabilityClaimRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            if (this.YieldNextClaim)
            {
                yield break;
            }

            if (this.BeforeClaimReady is { } beforeClaim) await beforeClaim();
            if (this.ClaimOne) request = request with { BatchSize = 1 };
            var batch = sql.ClaimReady(request, token);
            if (this.OrderClaimsByName) batch = OrderBatch(batch, e => e.DefinitionName);
            var empty = true;
            await foreach (var entry in batch)
            {
                empty = false;
                this.YieldNextClaim = this.YieldToSecondHost;
                yield return entry;
            }
            if (empty) this.AfterEmptyReadyClaim?.Invoke();
        }
        public Task RenewLeases(IReadOnlyList<WorkQueueDurabilityLease> leases, TimeSpan duration, CancellationToken token)
            => sql.RenewLeases(leases, duration, token);
        public Task RetainFailed(IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers, CancellationToken token)
            => sql.RetainFailed(workers, token);
        public Func<Task>? BeforeFinalDelete { get; set; }
        public async Task DeleteFinal(IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers, CancellationToken token)
        {
            if (this.BeforeFinalDelete is { } before) await before();
            await sql.DeleteFinal(workers, token);
        }
        public Task DeleteFinal(IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers, IWorkQueueDurabilityTransaction transaction, CancellationToken token)
            => sql.DeleteFinal(workers, transaction, token);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SqlLifecycleWriteAuditSerializesOpposingReviewersAcrossLostAcknowledgment(bool approve, bool handoff)
    {
        const string subject = "review-race";
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var services = new ServiceCollection().AddWorkableSqlServerDurableQueue(new WorkableSqlServerQueueDurabilityOptions
        {
            ConnectionString = this.ConnectionString,
            ApprovalHistory = new() { Project = _ => null },
        });
        var sqlFactory = services.Last(d => d.ServiceType == typeof(IWorkPersistenceStore)).ImplementationFactory!;
        services.AddSingleton<IWorkPersistenceStore>(sp =>
            new FaultingSqlLifecycleStore((IWorkPersistenceStore)sqlFactory(sp), approve ? WorkerState.Queued : WorkerState.Canceled, true));
        static void Configure(IWorkConfigurationBuilder config) => config.QueueDurably().RequireApproval()
            .LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
        Task<WorkExecutionResult> Execute(IWorkExecutionContext context, WorkInput? input, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            Assert.Equal("release", context.Resolution?.Response);
            return Task.FromResult(WorkExecutionResult.Success());
        }
        await using var provider = services.AddWorkableSystem(b => b.AddWork(WorkDefinition.Create("review"), Execute, Configure))
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        var store = Assert.IsType<FaultingSqlLifecycleStore>(provider.GetRequiredService<IWorkPersistenceStore>());
        store.YieldToSecondHost = handoff;
        store.AfterCommit = async () =>
        {
            commit.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        static WorkRequestContext Actor(string name) => WorkRequestContext.Create(WorkInvocationChannel.InProcess,
            new WorkActor(name), isAuthenticated: true);
        await system.Start();
        try
        {
            var maker = await system.CreateSession(Actor("maker"));
            var reviewer = await system.CreateSession(Actor("reviewer"));
            var other = await system.CreateSession(Actor("other"));
            var handle = await maker.Queue.Enqueue("review", WorkInput.Empty.WithSubject(new WorkSubjectId("order", subject)));
            var pending = (await WaitForCompletion(handle)).Worker!;
            var winner = reviewer.Workers.Execute(pending.Version,
                new WorkerActionRequest(approve ? WorkAction.Approve : WorkAction.Reject, "release"));
            await commit.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var competing = other.Workers.Execute(pending.Version,
                new WorkerActionRequest(approve ? WorkAction.Reject : WorkAction.Approve, "competing"));
            Assert.False(competing.IsCompleted);
            Assert.Equal(0, calls);
            await using var connection = await this.OpenConnection();
            Assert.Equal(1, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkApprovalHistory;"));
            if (handoff)
            {
                // Transfer ownership while the first reviewer is still waiting for the SQL acknowledgment.
                var second = this.CreateSystem("review", Execute, Configure);
                await ExpireLease(connection, subject);
                await second.Start();
                try
                {
                    await WaitForWorkerState(second, pending.Id, WorkerState.Completed);
                    release.TrySetResult();
                    await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => winner);
                    await WaitForWorkerState(system, pending.Id, WorkerState.Interrupted);
                }
                finally
                {
                    await second.Stop();
                }
            }
            else
            {
                release.TrySetResult();
                Assert.True((await winner).IsAccepted);
                await WaitForWorkerState(system, pending.Id, approve ? WorkerState.Completed : WorkerState.Canceled);
            }

            Assert.False((await competing).IsAccepted);
            await WaitForEntryCount(connection, subject, 0);
            var audit = Assert.Single(await reviewer.Workers.ApprovalHistory(pending.Id));
            Assert.Equal(approve ? "Approve" : "Reject", audit.Decision);
            Assert.Equal("reviewer", audit.Reviewer.Id);
            Assert.Equal(pending.Suspension!.Id, audit.Request.Id);
            Assert.Equal(audit.DecidedAt.AddDays(1), audit.RetainUntil);
            Assert.Equal("[omitted]", audit.Request.Details);
            Assert.Null(audit.Reason);
            Assert.Null(audit.InputJson);
            Assert.Equal(approve ? 1 : 0, calls);
            Assert.True(store.ReadBack);
            Assert.Equal(1, store.SaveAttempts);
        }
        finally
        {
            release.TrySetResult();
            await system.Stop();
        }
    }
}
