using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Workable.SqlServer;

internal sealed partial class WorkableSqlServerQueueDurabilityStore
{
    private string Schema => WorkableSqlServerSchema.QuoteIdentifier(this.options.SchemaName);

    public async Task<WorkRecovery?> Load(WorkQueueDurabilityLease lease, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(this.options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT r.RecoveryJson FROM {this.queueTable} q
            LEFT JOIN {this.Schema}.WorkRecovery r ON r.WorkerId = q.WorkerId
            WHERE q.WorkerId = @id AND q.LeaseId = @lease AND q.LeaseExpiresAt > SYSDATETIMEOFFSET()
            """;
        Add(command, "@id", lease.WorkerId.Value);
        Add(command, "@lease", lease.LeaseId);
        return await command.ExecuteScalarAsync(cancellationToken) switch
        {
            null => throw new WorkQueueDurabilityLeaseLostException(lease),
            DBNull => null,
            var value => JsonSerializer.Deserialize<WorkRecovery>((string)value, JsonOptions)
                ?? throw new InvalidDataException("Missing worker recovery state."),
        };
    }

    public async Task Save(WorkQueueDurabilityLease lease, WorkRecovery next, WorkApprovalRecord? audit, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(this.options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @system nvarchar(256);
            SELECT @system = WorkSystemName FROM {this.queueTable} WITH (UPDLOCK, HOLDLOCK)
            WHERE WorkerId = @id AND LeaseId = @lease AND LeaseExpiresAt > SYSDATETIMEOFFSET();
            IF @system IS NULL OR COALESCE((SELECT Generation FROM {this.Schema}.WorkRecovery WHERE WorkerId = @id), 0) <> @generation - 1
            BEGIN
                ROLLBACK;
                SELECT 0;
                RETURN;
            END;
            -- A remote parent can cancel while an authorized reviewer is deciding.
            -- Order the decision and the parent update in the same queue-then-run
            -- lock order used by transactional completion. Withdrawal remains legal.
            IF @review = 1
            BEGIN
                DECLARE @run uniqueidentifier;
                SELECT @run = CONVERT(uniqueidentifier, JSON_VALUE(WorkflowProvenanceJson, '$.runId.value'))
                FROM {this.entriesTable} WHERE WorkerId = @id;
                IF @run IS NOT NULL AND EXISTS (
                    SELECT 1 FROM {this.workflowRunsTable} WITH (HOLDLOCK, FORCESEEK)
                    WHERE RunId = @run AND PersistenceScope = @system
                      AND (Status = N'Canceled' OR PendingControlAction = N'Cancel'))
                BEGIN
                    ROLLBACK;
                    SELECT @run;
                    RETURN;
                END;
            END;
            IF @generation = 1
                INSERT INTO {this.Schema}.WorkRecovery (WorkerId, Generation, RecoveryJson) VALUES (@id, @generation, @json);
            ELSE
                UPDATE {this.Schema}.WorkRecovery SET Generation = @generation, RecoveryJson = @json WHERE WorkerId = @id;
            IF @decision IS NOT NULL
                INSERT INTO {this.Schema}.WorkApprovalHistory (RequestId, WorkSystemName, WorkerId, DecidedAt, DecisionJson, RetainUntil)
                VALUES (@request, @system, @id, @decidedAt, @decision, @retainUntil);
            IF @held = 1
                UPDATE {this.queueTable} SET ConcurrencyBucket = NULL WHERE WorkerId = @id AND HasPersistentConcurrency = 1;
            IF @running = 1
                UPDATE {this.queueTable} SET Disposition = N'Ready' WHERE WorkerId = @id AND Disposition = N'Failed';
            COMMIT;
            SELECT 1;
            """;
        Add(command, "@id", lease.WorkerId.Value);
        Add(command, "@lease", lease.LeaseId);
        Add(command, "@generation", next.Generation);
        Add(command, "@json", JsonSerializer.Serialize(next, JsonOptions));
        Add(command, "@held", next.State is WorkerState.Paused or WorkerState.Suspended);
        Add(command, "@running", next.State == WorkerState.Running);
        Add(command, "@review", audit is { Decision: not "Withdrawn" } ||
            next is { State: WorkerState.Queued, Resolution: not null });
        Add(command, "@request", audit?.Request.Id);
        Add(command, "@decidedAt", audit?.DecidedAt);
        Add(command, "@retainUntil", audit?.RetainUntil);
        Add(command, "@decision", audit is null ? null : JsonSerializer.Serialize(audit, JsonOptions));
        var outcome = await command.WithDmlOptions().ExecuteScalarAsync(cancellationToken);
        if (outcome is Guid run)
            throw new WorkflowPersistenceConflictException(new WorkflowRunId(run)) { CanceledChild = lease.WorkerId };
        if (outcome is not 1)
        {
            throw new WorkQueueDurabilityLeaseLostException(lease);
        }
    }

    public async Task<IReadOnlyList<WorkApprovalRecord>> ApprovalHistory(string? systemName, WorkerId workerId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(this.options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT DecisionJson FROM {this.Schema}.WorkApprovalHistory
            WHERE WorkSystemName = @system AND WorkerId = @id
              AND (RetainUntil IS NULL OR RetainUntil > SYSDATETIMEOFFSET())
            ORDER BY DecidedAt, RequestId
            """;
        Add(command, "@id", workerId.Value);
        Add(command, "@system", NormalizeWorkSystemName(systemName));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var history = new List<WorkApprovalRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            history.Add(JsonSerializer.Deserialize<WorkApprovalRecord>(reader.GetString(0), JsonOptions)!);
        }

        return history;
    }

    public async Task<int> DeleteExpiredApprovals(string? systemName, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(this.options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DELETE TOP (500) FROM {this.Schema}.WorkApprovalHistory
            WHERE WorkSystemName = @system AND RetainUntil <= SYSDATETIMEOFFSET();
            SELECT @@ROWCOUNT;
            """;
        Add(command, "@system", NormalizeWorkSystemName(systemName));
        return (int)(await command.WithDmlOptions().ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task ReleaseUnusedReservation(WorkQueueDurabilityLease lease, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(this.options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // A late rejection must never release a replacement owner's reservation.
        // Keep the lease and recovery payload intact until the normal handoff.
        command.CommandText = $"""
            UPDATE {this.queueTable}
            SET ConcurrencyBucket = NULL
            WHERE WorkerId = @id AND LeaseId = @lease AND LeaseExpiresAt > SYSDATETIMEOFFSET()
                AND Disposition = N'Ready' AND HasPersistentConcurrency = 1 AND ConcurrencyBucket = N'Executing';
            """;
        Add(command, "@id", lease.WorkerId.Value);
        Add(command, "@lease", lease.LeaseId);
        await command.WithDmlOptions().ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TryReserveExecution(WorkQueueDurabilityLease lease, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(this.options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SET XACT_ABORT ON;
            DECLARE @resource nvarchar(512), @result int;
            SELECT @resource = CONCAT(N'WorkableQueueClaim:', WorkSystemName)
            FROM {this.queueTable} WHERE WorkerId = @id;
            IF @resource IS NULL BEGIN SELECT -1; RETURN; END;
            BEGIN TRANSACTION;
            EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 10000;
            IF @result < 0 THROW 51000, 'Unable to reserve execution capacity.', 1;
            DECLARE @now datetimeoffset = SYSDATETIMEOFFSET();
            SELECT @result = CASE WHEN q.ConcurrencyBucket = N'Executing' OR q.HasPersistentConcurrency = 0
                OR q.ConcurrencyMaximumCapacity > (
                    SELECT COUNT(*) FROM {this.queueTable} active WITH (UPDLOCK, HOLDLOCK)
                    WHERE active.WorkSystemName = q.WorkSystemName AND active.DefinitionName = q.DefinitionName
                    AND active.ConcurrencyBucket = N'Executing' AND active.LeaseExpiresAt > @now
                    AND (q.ConcurrencyScope = 'PerDefinition'
                        OR (q.ConcurrencyScope = 'PerSubject' AND active.SubjectType = q.SubjectType AND active.SubjectValue = q.SubjectValue)
                        OR (q.ConcurrencyScope = 'PerConcurrencyKey' AND active.ConcurrencyType = q.ConcurrencyType AND active.ConcurrencyValue = q.ConcurrencyValue))
                ) THEN 1 ELSE 0 END
            FROM {this.queueTable} q WITH (UPDLOCK, HOLDLOCK)
            WHERE q.WorkerId = @id AND q.LeaseId = @lease AND q.LeaseExpiresAt > @now;
            IF @@ROWCOUNT = 0 SET @result = -1;
            IF @result = 1
                UPDATE {this.queueTable} SET ConcurrencyBucket = N'Executing' WHERE WorkerId = @id AND HasPersistentConcurrency = 1;
            COMMIT;
            SELECT @result;
            """;
        Add(command, "@id", lease.WorkerId.Value);
        Add(command, "@lease", lease.LeaseId);
        return await command.WithDmlOptions().ExecuteScalarAsync(cancellationToken) switch
        {
            1 => true,
            0 => false,
            _ => throw new WorkQueueDurabilityLeaseLostException(lease),
        };
    }
}
