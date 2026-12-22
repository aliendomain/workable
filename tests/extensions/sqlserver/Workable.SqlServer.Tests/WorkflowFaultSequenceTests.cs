using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)] // skipped child with a sibling still blocking the local join
    public async Task GeneratedWorkflowFaultsSurviveHandoff(int seed)
    {
        var sequence = new WorkflowFaultSequence(seed, durable: true, reviews: true);
        ServiceProvider Host() => new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("graphs", sequence.Register)
            .BuildServiceProvider();

        await using var first = Host();
        await using var second = Host();
        await using var db = await this.OpenConnection();
        await sequence.Run(first, async remaining =>
        {
            Assert.Equal(remaining, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
            return second;
        });

        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
        var system = second.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkflowRuns;"));
        await system.Stop();
    }
}
