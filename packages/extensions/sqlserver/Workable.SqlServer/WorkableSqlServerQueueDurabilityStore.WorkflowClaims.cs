using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Workable.SqlServer;

internal sealed partial class WorkableSqlServerQueueDurabilityStore
{
    private sealed record OwnedChild(Guid WorkerId, long RemainingMilliseconds);

    public async Task<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>> ReadWorkflowClaims(
        string systemName, IReadOnlyList<WorkflowChildClaim> claims, CancellationToken token)
    {
        await using var connection = new SqlConnection(this.options.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        // Match the queue-then-parent order of transactional child completion.
        // Seek only the submitted workers so an uncommitted sibling dispatch
        // cannot block a check while waiting for the same parent.
        command.CommandText = $"""
            DECLARE @requested TABLE (RunId uniqueidentifier, WorkerId uniqueidentifier, LeaseId nvarchar(64),
                PRIMARY KEY (RunId, WorkerId));
            INSERT @requested SELECT RunId, WorkerId, LeaseId FROM OPENJSON(@claims)
                WITH (RunId uniqueidentifier, WorkerId uniqueidentifier, LeaseId nvarchar(64));

            DECLARE @owned TABLE (RunId uniqueidentifier, WorkerId uniqueidentifier, LeaseExpiresAt datetimeoffset,
                PRIMARY KEY (RunId, WorkerId));
            BEGIN TRY
                BEGIN TRANSACTION;
                INSERT @owned SELECT c.RunId, q.WorkerId, q.LeaseExpiresAt
                    FROM @requested c
                    JOIN {this.queueTable} q WITH (HOLDLOCK, FORCESEEK, INDEX(PK_WorkableWorkQueueEntries))
                      ON q.WorkerId = c.WorkerId AND q.LeaseId = c.LeaseId
                    WHERE q.WorkSystemName = @system AND q.LeaseExpiresAt > SYSDATETIMEOFFSET();

                SELECT {WorkflowColumns},
                    (SELECT o.WorkerId, DATEDIFF_BIG(millisecond, SYSDATETIMEOFFSET(), o.LeaseExpiresAt) AS RemainingMilliseconds
                     FROM @owned o WHERE o.RunId = r.RunId FOR JSON PATH)
                FROM {this.workflowRunsTable} r WITH (FORCESEEK)
                WHERE r.PersistenceScope = @system AND r.RunId IN (SELECT RunId FROM @owned);
                COMMIT TRANSACTION;
            END TRY
            BEGIN CATCH
                IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                THROW;
            END CATCH;
            """;
        Add(command, "@system", systemName);
        Add(command, "@claims", JsonSerializer.Serialize(claims.Select(c => new
        {
            RunId = c.RunId.Value, WorkerId = c.Lease.WorkerId.Value, c.Lease.LeaseId,
        })));
        var result = new Dictionary<WorkerId, WorkflowClaimObservation>();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        await using var reader = await command.WithDmlOptions().ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var run = ReadRunRecord(reader);
            foreach (var child in JsonSerializer.Deserialize<OwnedChild[]>(reader.GetString(18))!)
                result.Add(new WorkerId(child.WorkerId), new(run, start, child.RemainingMilliseconds));
        }
        // Consume the transaction outcome before granting any starts.
        await reader.NextResultAsync(token);
        return result;
    }
}
