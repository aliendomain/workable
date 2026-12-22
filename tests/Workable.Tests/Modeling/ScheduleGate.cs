using System.Reflection;

namespace Workable.Tests.Modeling;

internal static class WorkflowShutdownProbe
{
    public static async Task WaitForDrain(IWorkSystem original, Task stop)
    {
        // Wait for shutdown to reach the drain, without timing a negative assertion.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var operations = original.GetType().GetProperty("WorkerOperations", flags)!.GetValue(original)!;
        var drain = operations.GetType().GetField("workflowFinalizationsDrained", flags)!;
        await TestEventually.Until(() => stop.IsCompleted || drain.GetValue(operations) is not null);
        Assert.False(stop.IsCompleted);
        Assert.Equal(WorkSystemState.Stopping, original.State);
    }
}

internal sealed class ScheduleGate
{
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Entered => this.entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    public void Release() => this.release.TrySetResult();

    public Task Hold(CancellationToken token = default)
    {
        this.entered.TrySetResult();
        return this.release.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
    }
}
