using Microsoft.Extensions.DependencyInjection;

namespace Workable.Tests.Modeling;

[Trait("Category", "Workflows")]
public sealed class WorkflowFaultSequenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedWorkflowFaultsPreserveBranchProgress(bool durable)
    {
        var first = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_FIRST_SEED") ?? "0");
        var count = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_SEEDS") ?? "18");
        Assert.True(first >= 0 && count > 0);
        for (var i = 0; i < count; i++)
        {
            var sequence = new WorkflowFaultSequence(checked(first + i), durable);
            var services = new ServiceCollection();
            if (durable)
            {
                services.AddSingleton<IWorkPersistenceStore>(new WorkflowRuntimeShould.TestWorkflowPersistenceStore());
            }
            await using var host = services.AddWorkableSystem("graphs", sequence.Register).BuildServiceProvider();
            await sequence.Run(host);
        }
    }
}
