using Xunit.Sdk;
using static Workable.Tests.Modeling.Command;

namespace Workable.Tests.Modeling;

[Trait("Category", "WorkerLifecycle")]
public sealed class WorkerModelTests
{
    private const int DefaultSeeds = 100;
    private const int DefaultSteps = 50;

    [Fact]
    public void DefaultCorpusVisitsEachApplicableStateAndCommandPair()
    {
        var visited = new HashSet<(WorkerState? State, Command Command)>();
        for (var seed = 0; seed < DefaultSeeds; seed++)
        {
            var model = new WorkerModel();
            foreach (var command in WorkerSequences.Generate(seed, DefaultSteps))
            {
                visited.Add((model.State, command));
                model = model.Step(command).Next;
            }
        }

        WorkerState?[] states =
        [
            null, WorkerState.Queued, WorkerState.Running, WorkerState.Pausing, WorkerState.Paused,
            WorkerState.Canceling, WorkerState.Canceled, WorkerState.Failed, WorkerState.Completed,
        ];
        foreach (var state in states)
        {
            // The initial queued version has no earlier revision. A missing ID represents a purge.
            var model = new WorkerModel(state, Revision: state == WorkerState.Queued ? 0 : 1, Purged: state is null);
            foreach (var command in Enum.GetValues<Command>().Where(model.CanIssue)
                .Except([QueueRecurring, QueueRetryOnly]))
            {
                Assert.Contains((state, command), visited);
            }
        }
    }

    [Theory]
    [InlineData(WorkerState.Retrying)]
    [InlineData(WorkerState.Waiting)]
    public void DefaultTimedCorpusCompetesWithBothDelays(WorkerState delay)
    {
        var commands = new HashSet<Command>();
        for (var seed = 0; seed < DefaultSeeds; seed++)
        {
            var model = new WorkerModel();
            foreach (var command in WorkerSequences.GenerateTimed(seed, DefaultSteps))
            {
                if (model.State == delay)
                {
                    commands.Add(command);
                }
                model = model.Step(command).Next;
            }
        }
        Command[] required =
        [
            AdvanceOne, ReachDeadline, PassDeadline, Push, Pause, Cancel, ChangeInterval,
            ChangeBudget, DisableRecurrence, StaleReconfigure, StaleCancel,
        ];
        Assert.Empty(required.Except(commands));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedSequencesMatchRuntime(bool timed)
    {
        var first = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_FIRST_SEED") ?? "0");
        var count = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_SEEDS") ?? DefaultSeeds.ToString());
        var steps = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_STEPS") ?? DefaultSteps.ToString());
        Assert.True(first >= 0 && count > 0 && steps > 0);
        for (var offset = 0; offset < count; offset++)
        {
            var seed = checked(first + offset);
            await Verify(timed ? WorkerSequences.GenerateTimed(seed, steps) : WorkerSequences.Generate(seed, steps), seed);
        }
    }

    [Fact]
    public async Task RetryBackoffCapsAndExhaustionCountsOncePerOccurrence()
        => await Verify([QueueRecurring, Transient, AdvanceOne, ReachDeadline, Transient, Push, Transient, PassDeadline,
            Transient, ReachDeadline, Fail, Start, Succeed, DisableRecurrence]);

    [Fact]
    public async Task DisablingRecurrenceLeavesRetryBackoffIntact()
        => await Verify([QueueRecurring, Transient, DisableRecurrence, AdvanceOne, Push, Succeed, AdvanceOne]);

    [Fact]
    public async Task OnlyExhaustedFailuresCountAndSuccessResetsTheCircuit()
        => await Verify([QueueRecurring, Fail, Push, Transient, Push, Succeed, ReachDeadline, Fail, Push, Fail]);

    [Fact]
    public async Task StaleSettingsCannotMoveAnArmedDeadline()
        => await Verify([QueueRecurring, Succeed, AdvanceOne, ChangeInterval, StaleReconfigure, ReachDeadline,
            Succeed, AdvanceOne, Push, Transient, ChangeBudget, StaleReconfigure, PassDeadline, Succeed]);

    [Fact]
    public async Task BudgetAndIntervalChangesApplyToTheNextOccurrence()
        => await Verify([QueueRecurring, Transient, ChangeBudget, ChangeInterval, ReachDeadline, Transient, Push,
            Succeed, ReachDeadline, Transient, Push, Succeed, ReachDeadline, Fail, Push, Fail]);

    [Fact]
    public async Task PauseDuringRetryAndResumeStartsFresh()
        => await Verify([QueueRetryOnly, Transient, Pause, AdvanceOne, Start, AdvanceOne, Transient, ReachDeadline, Succeed]);

    [Fact]
    public async Task LateFailureAfterPauseCannotOpenCircuit()
        => await Verify([QueueRecurring, Fail, ReachDeadline, Pause, Fail]);

    [Fact]
    public async Task LateSuccessAfterPauseCannotScheduleRecurrence()
        => await Verify([QueueRecurring, Pause, Succeed]);

    [Fact]
    public async Task LateTransientAfterCancelCannotScheduleRetry()
        => await Verify([QueueRetryOnly, Cancel, Transient]);

    [Fact]
    public async Task RestartAfterFailureThenPauseAndResume()
        => await Verify([QueueManual, Start, Fail, StaleCancel, Start, Pause, Cancel, Fail, Start, Succeed, Purge, Start]);

    [Fact]
    public async Task CancellationHoldsThroughLateSuccess()
        => await Verify([QueueAutomatic, Cancel, Purge, Start, Succeed, StaleStart, Purge, Cancel]);

    [Fact]
    public async Task ShrinkingPreservesRequiredSetupAndRemovesUnrelatedActions()
    {
        var result = await WorkerSequences.Shrink(
            [QueueManual, Purge, Start, Push, Pause, Cancel, ObserveCancellation, Start, Succeed],
            candidate =>
            {
                var model = new WorkerModel();
                foreach (var command in candidate)
                {
                    if (command == ObserveCancellation)
                    {
                        return Task.FromResult(model.State == WorkerState.Pausing);
                    }
                    model = model.Step(command).Next;
                }
                return Task.FromResult(false);
            });
        Assert.Equal([QueueManual, Start, Pause, ObserveCancellation], result);
    }

    private static async Task Verify(Command[] commands, int? seed = null)
    {
        var failure = await WorkerModelRunner.Replay(commands);
        if (failure is null)
        {
            return;
        }

        var prefix = commands[..(failure.Step + 1)];
        var reduced = failure.Error is TimeoutException ? prefix : await WorkerSequences.Shrink(prefix, async candidate =>
            await WorkerModelRunner.Replay(candidate) is { } other && failure.Matches(other));
        throw new XunitException(
            $"Seed {seed?.ToString() ?? "fixed"}, step {failure.Step + 1}, {failure.Check}\n" +
            $"Expected {failure.Expected}\n" +
            $"Original [{string.Join(", ", prefix)}]\n" +
            $"Reduced [{string.Join(", ", reduced)}]\n{failure.Error}");
    }
}
