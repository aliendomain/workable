using Workable;

namespace Workable.Tests;

[Trait("Category", "WorkerLifecycle")]
public sealed class WorkerStateMachineTests
{
    private static readonly WorkAction[] SupportedActions =
    [
        WorkAction.Start,
        WorkAction.Pause,
        WorkAction.Cancel,
        WorkAction.Push,
        WorkAction.Purge,
        WorkAction.Approve,
        WorkAction.Reject,
        WorkAction.Resolve,
    ];

    public static TheoryData<WorkerState, WorkAction, WorkActionStatus, WorkerState?, bool, bool> ActionTransitions()
    {
        var data = new TheoryData<WorkerState, WorkAction, WorkActionStatus, WorkerState?, bool, bool>();
        foreach (var state in Enum.GetValues<WorkerState>())
        {
            AddExpectedTransitions(data, state);
        }

        return data;
    }

    [Fact]
    public void ActionTransitionRulesCoverEveryWorkerAction()
    {
        Assert.Equal(
            Enum.GetValues<WorkAction>().Order(),
            SupportedActions.Order());
    }

    [Theory]
    [MemberData(nameof(ActionTransitions))]
    public void ActionTransitionRulesAreExhaustive(
        WorkerState state,
        WorkAction action,
        WorkActionStatus expectedStatus,
        WorkerState? expectedNextState,
        bool expectedCancellation,
        bool expectedRemoval)
    {
        var transition = WorkerStateMachine.Apply(state, action);

        Assert.Equal(expectedStatus, transition.Status);
        Assert.Equal(expectedNextState, transition.NextState);
        Assert.Equal(expectedCancellation, transition.CancelsExecution);
        Assert.Equal(expectedRemoval, transition.RemovesWorker);
    }

    // Rows give the outcome for success, failure, cancellation and interruption respectively.
    // A null result denotes an invalid completion that leaves the source state unchanged.
    public static TheoryData<WorkerState, WorkerState?, WorkerState?, WorkerState?, WorkerState?> Completions => new()
    {
        { WorkerState.Queued, null, null, null, null },
        { WorkerState.Running, WorkerState.Completed, WorkerState.Failed, WorkerState.Canceled, WorkerState.Interrupted },
        { WorkerState.Waiting, null, null, WorkerState.Canceled, WorkerState.Interrupted },
        { WorkerState.Retrying, null, null, WorkerState.Canceled, WorkerState.Interrupted },
        { WorkerState.Pausing, WorkerState.Paused, WorkerState.Paused, WorkerState.Paused, WorkerState.Paused },
        { WorkerState.Paused, null, null, WorkerState.Paused, WorkerState.Paused },
        { WorkerState.Interrupting, WorkerState.Interrupted, WorkerState.Interrupted, null, WorkerState.Interrupted },
        { WorkerState.Interrupted, WorkerState.Interrupted, WorkerState.Interrupted, WorkerState.Interrupted, WorkerState.Interrupted },
        { WorkerState.Canceling, WorkerState.Canceled, WorkerState.Canceled, WorkerState.Canceled, null },
        { WorkerState.Canceled, WorkerState.Canceled, WorkerState.Canceled, WorkerState.Canceled, WorkerState.Canceled },
        { WorkerState.Completed, WorkerState.Completed, WorkerState.Completed, WorkerState.Completed, WorkerState.Completed },
        { WorkerState.Failed, WorkerState.Failed, WorkerState.Failed, WorkerState.Failed, WorkerState.Failed },
        { WorkerState.Suspended, WorkerState.Suspended, WorkerState.Suspended, WorkerState.Suspended, WorkerState.Suspended },
    };

    [Fact]
    public void EverySourceStateHasOneIndependentCompletionRule()
        => Assert.Equal(Enum.GetValues<WorkerState>(), Completions.Select(row => (WorkerState)row[0]).Order());

    [Theory]
    [MemberData(nameof(Completions))]
    public void CompletionAndClassificationRulesAreExplicit(
        WorkerState state, WorkerState? success, WorkerState? failure, WorkerState? cancellation, WorkerState? interruption)
    {
        Assert.Equal(ExpectedFinal(state), WorkerStateMachine.IsFinal(state));
        Assert.Equal(ExpectedTransitioning(state), WorkerStateMachine.IsTransitioning(state));
        Assert.Equal(Expected(success), WorkerStateMachine.Complete(state, false));
        Assert.Equal(Expected(failure), WorkerStateMachine.Complete(state, true));
        Assert.Equal(Expected(cancellation), WorkerStateMachine.CompleteCancellation(state));
        Assert.Equal(Expected(interruption), WorkerStateMachine.CompleteInterruption(state));

        WorkerCompletionTransition Expected(WorkerState? target) => new(target ?? state, target switch
        {
            null => WorkCompletionStatus.Invalid,
            WorkerState.Completed => WorkCompletionStatus.Completed,
            WorkerState.Failed => WorkCompletionStatus.Failed,
            WorkerState.Canceled => WorkCompletionStatus.Canceled,
            WorkerState.Interrupted => WorkCompletionStatus.Interrupted,
            WorkerState.Paused => WorkCompletionStatus.Paused,
            WorkerState.Suspended => WorkCompletionStatus.Suspended,
            _ => throw new InvalidOperationException($"Missing completion status for {target}"),
        });
    }

    private static bool ExpectedFinal(WorkerState state)
        => state is WorkerState.Canceled or WorkerState.Completed;

    private static bool ExpectedTransitioning(WorkerState state)
        => state is WorkerState.Pausing or WorkerState.Interrupting or WorkerState.Canceling;

    private static void AddExpectedTransitions(TheoryData<WorkerState, WorkAction, WorkActionStatus, WorkerState?, bool, bool> data, WorkerState state)
    {
        foreach (var action in SupportedActions)
        {
            AddExpectedTransition(data, state, action);
        }
    }

    private static void AddExpectedTransition(
        TheoryData<WorkerState, WorkAction, WorkActionStatus, WorkerState?, bool, bool> data,
        WorkerState state,
        WorkAction action)
    {
        switch (action)
        {
            case WorkAction.Start:
                Add(data, state, action, StartStatus(state), StartNextState(state));
                break;
            case WorkAction.Pause:
                Add(data, state, action, PauseStatus(state), PauseNextState(state), state == WorkerState.Running);
                break;
            case WorkAction.Cancel:
                Add(data, state, action, CancelStatus(state), CancelNextState(state), state == WorkerState.Running);
                break;
            case WorkAction.Push:
                Add(data, state, action, PushStatus(state), PushNextState(state));
                break;
            // Only the durable decision path may release a suspension.
            case WorkAction.Approve:
            case WorkAction.Reject:
            case WorkAction.Resolve:
                Add(data, state, action, ConflictOr(state, false), nextState: null);
                break;
            case WorkAction.Purge:
                Add(data, state, action, PurgeStatus(state), nextState: null, removesWorker: ExpectedFinal(state));
                break;
            default:
                throw new InvalidOperationException($"Worker action '{action}' is not covered by transition tests.");
        }
    }

    private static void Add(
        TheoryData<WorkerState, WorkAction, WorkActionStatus, WorkerState?, bool, bool> data,
        WorkerState state,
        WorkAction action,
        WorkActionStatus status,
        WorkerState? nextState,
        bool cancelsExecution = false,
        bool removesWorker = false)
        => data.Add(
            state,
            action,
            status,
            status == WorkActionStatus.Accepted ? nextState : null,
            status == WorkActionStatus.Accepted && cancelsExecution,
            status == WorkActionStatus.Accepted && removesWorker);

    private static WorkActionStatus StartStatus(WorkerState state)
        => ConflictOr(state, state is WorkerState.Queued or WorkerState.Paused or WorkerState.Failed);

    private static WorkerState? StartNextState(WorkerState state)
        => state is WorkerState.Queued or WorkerState.Paused or WorkerState.Failed ? WorkerState.Running : null;

    private static WorkActionStatus PauseStatus(WorkerState state)
        => ConflictOr(state, state is WorkerState.Queued or WorkerState.Running or WorkerState.Waiting or WorkerState.Retrying);

    private static WorkerState? PauseNextState(WorkerState state)
        => state switch
        {
            WorkerState.Queued => WorkerState.Paused,
            WorkerState.Running => WorkerState.Pausing,
            WorkerState.Waiting or WorkerState.Retrying => WorkerState.Paused,
            _ => null,
        };

    private static WorkActionStatus CancelStatus(WorkerState state)
        => ConflictOr(state, !ExpectedFinal(state));

    private static WorkerState? CancelNextState(WorkerState state)
        => state switch
        {
            WorkerState.Running => WorkerState.Canceling,
            WorkerState.Queued or WorkerState.Waiting or WorkerState.Retrying or WorkerState.Paused or WorkerState.Suspended or WorkerState.Interrupted or WorkerState.Failed => WorkerState.Canceled,
            _ => null,
        };

    private static WorkActionStatus PushStatus(WorkerState state)
        => ConflictOr(state, state is WorkerState.Waiting or WorkerState.Retrying);

    private static WorkerState? PushNextState(WorkerState state)
        => state is WorkerState.Waiting or WorkerState.Retrying ? WorkerState.Queued : null;

    private static WorkActionStatus PurgeStatus(WorkerState state)
        => ConflictOr(state, ExpectedFinal(state));

    private static WorkActionStatus ConflictOr(WorkerState state, bool accepted)
        => ExpectedTransitioning(state)
            ? WorkActionStatus.Conflict
            : accepted
                ? WorkActionStatus.Accepted
                : WorkActionStatus.Invalid;
}
