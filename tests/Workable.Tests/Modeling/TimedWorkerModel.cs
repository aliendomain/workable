using static Workable.Tests.Modeling.Command;

namespace Workable.Tests.Modeling;

internal sealed partial record WorkerModel
{
    // Time is in virtual seconds from a fixed epoch. Current settings are separate
    // from the policy captured when this occurrence started.
    public bool Timed { get; init; }
    public int Now { get; init; }
    public int? Due { get; init; }
    public int Interval { get; init; }
    public int Budget { get; init; }
    public int Retry { get; init; }
    public int Iteration { get; init; }
    public int CircuitEvents { get; init; }
    private int OccurrenceBudget { get; init; }
    private int OccurrenceInterval { get; init; }
    public int Failures { get; private init; }

    private WorkerModel EnqueueTimed(Command command) =>
        new WorkerModel(Sequence: 1, Calls: this.Calls)
        {
            Timed = true, Now = this.Now, CircuitEvents = this.CircuitEvents,
            Interval = command == QueueRecurring ? 10 : 0, Budget = 3,
        }.BeginOccurrence(resetFailures: true);

    private WorkerModel BeginOccurrence(bool resetFailures) => this with
    {
        State = WorkerState.Running, Calls = this.Calls + 1, Iteration = this.Iteration + 1,
        Retry = 0, Due = null, OccurrenceBudget = this.Budget, OccurrenceInterval = this.Interval,
        Failures = resetFailures ? 0 : this.Failures,
    };

    private WorkerModel Advance(Command command)
    {
        var now = command switch
        {
            ReachDeadline => this.Due!.Value,
            PassDeadline => this.Due!.Value + 12,
            _ => this.Now + 1,
        };
        var advanced = this with { Now = now };
        return now >= this.Due ? advanced.Wake() : advanced;
    }

    private WorkerModel Wake()
    {
        var next = this with { Sequence = this.Sequence + 1, Due = null };
        return this.State == WorkerState.Waiting
            ? next.BeginOccurrence(resetFailures: false)
            : next with { State = WorkerState.Running, Calls = this.Calls + 1, Iteration = this.Iteration + 1 };
    }

    private WorkerModel FinishAttempt(Command command)
    {
        var next = this with { Sequence = this.Sequence + 1 };
        if (command == Transient && this.Retry < this.OccurrenceBudget)
        {
            // Exponential backoff from two seconds with a five-second cap and no jitter.
            int[] delays = [2, 4, 5];
            return next with
            {
                State = WorkerState.Retrying, Retry = this.Retry + 1, Due = this.Now + delays[this.Retry],
            };
        }

        var failures = command == Succeed ? 0 : this.Failures + 1;
        if (this.OccurrenceInterval > 0 && failures == 2)
        {
            return next with { State = WorkerState.Failed, CircuitEvents = this.CircuitEvents + 1 };
        }
        if (this.Interval == 0)
        {
            // Disabling an active recurring occurrence lets it settle through its waiting boundary.
            return next with
            {
                State = failures == 0 ? WorkerState.Completed : WorkerState.Failed,
                Sequence = next.Sequence + (this.OccurrenceInterval > 0 ? 1 : 0),
            };
        }
        return next with
        {
            State = WorkerState.Waiting, Due = this.Now + this.OccurrenceInterval, Failures = failures, Retry = 0,
        };
    }

    private (WorkerModel, WorkActionStatus) Reconfigure(Command command)
    {
        if (command == StaleReconfigure)
        {
            return (this, WorkActionStatus.Conflict);
        }
        if (this.Final)
        {
            return (this, WorkActionStatus.Invalid);
        }

        var next = this with { Revision = this.Revision + 1 };
        var configured = command switch
        {
            ChangeBudget => next with { Budget = this.Budget == 3 ? 0 : 3 },
            ChangeInterval => next with { Interval = this.Interval == 10 ? 6 : 10 },
            DisableRecurrence when this.State == WorkerState.Waiting => next with
            {
                State = this.Failures > 0 ? WorkerState.Failed : WorkerState.Completed,
                Sequence = this.Sequence + 1, Interval = 0, Due = null,
            },
            _ => next with { Interval = 0 },
        };
        return (configured, WorkActionStatus.Accepted);
    }
}

internal static partial class WorkerSequences
{
    // A restart while waiting must preserve the last settled outcome. Enumerate
    // every reachable history up to this depth and both sides of each handoff.
    public static IEnumerable<string> RecurrenceWaits(int depth)
    {
        return Extend(new WorkerModel().Step(QueueRecurring).Next, "", depth);

        static IEnumerable<string> Extend(WorkerModel running, string prefix, int left)
        {
            if (left == 0) yield break;
            foreach (var result in new[] { Fail, Succeed })
            {
                var waiting = running.Step(result).Next;
                if (waiting.State != WorkerState.Waiting) continue; // circuit opened
                foreach (var restart in new[] { false, true })
                {
                    var history = prefix + (result == Fail ? "F" : "S") + (restart ? "R" : "");
                    yield return history;
                    foreach (var longer in Extend(waiting.Step(Push).Next, history, left - 1))
                        yield return longer;
                }
            }
        }
    }

    public static Command[] GenerateTimed(int seed, int length)
    {
        var random = new Random(seed);
        var commands = new Command[length];
        var model = new WorkerModel();
        for (var i = 0; i < length; i++)
        {
            Command[] choices = model.State switch
            {
                null => [QueueRecurring, QueueRecurring, QueueRetryOnly],
                WorkerState.Running => [Succeed, Fail, Transient, Transient, Transient, ChangeBudget, ChangeInterval,
                    DisableRecurrence, AdvanceOne, Pause, Cancel, StaleReconfigure, Push],
                WorkerState.Retrying or WorkerState.Waiting => [AdvanceOne, ReachDeadline, ReachDeadline, PassDeadline,
                    Push, Push, Pause, Cancel, ChangeInterval, ChangeBudget, DisableRecurrence, StaleReconfigure, StaleCancel],
                WorkerState.Canceling or WorkerState.Pausing => [ObserveCancellation, Fail, Succeed, Transient, Push, AdvanceOne],
                WorkerState.Paused or WorkerState.Failed => [Start, Start, Start, ChangeBudget, ChangeInterval,
                    DisableRecurrence, StaleReconfigure, AdvanceOne, Push, Cancel],
                _ => [Purge, Purge, AdvanceOne, ChangeBudget, Start, StaleReconfigure],
            };
            Command command;
            do
            {
                command = choices[random.Next(choices.Length)];
            } while (!model.CanIssue(command));
            commands[i] = command;
            model = model.Step(command).Next;
        }
        return commands;
    }
}
