namespace Workable.Tests.Modeling;

internal enum Command
{
    QueueManual, QueueAutomatic, Start, Pause, Cancel, Purge, Push, StaleStart, StaleCancel,
    Succeed, Fail, ObserveCancellation,
    QueueRecurring, QueueRetryOnly, Transient, AdvanceOne, ReachDeadline, PassDeadline,
    DisableRecurrence, ChangeInterval, ChangeBudget, StaleReconfigure,
}

// One worker at a time. Purge leaves its ID addressable until the next enqueue.
// This oracle only uses public contract types. No runtime transition or classification helpers.
internal sealed partial record WorkerModel(
    WorkerState? State = null, long Revision = 0, long Sequence = 0, int Calls = 0, bool Purged = false)
{
    public bool Executing => this.State is WorkerState.Running or WorkerState.Pausing or WorkerState.Canceling;
    public bool CleaningUp => this.State is WorkerState.Pausing or WorkerState.Canceling;
    public bool Final => this.State is WorkerState.Completed or WorkerState.Canceled;
    public bool Delayed => this.State is WorkerState.Waiting or WorkerState.Retrying;
    public bool Pending => this.Executing || this.Delayed || this.State == WorkerState.Queued;

    public bool CanIssue(Command command) => command switch
    {
        Command.QueueManual or Command.QueueAutomatic => this.State is null,
        Command.QueueRecurring or Command.QueueRetryOnly => this.State is null,
        Command.Transient => this.Timed && this.Executing,
        Command.AdvanceOne => this.Timed,
        Command.ReachDeadline or Command.PassDeadline => this.Delayed,
        Command.DisableRecurrence or Command.ChangeBudget => this.Timed && this.State is not null,
        Command.ChangeInterval => this.Timed && this.Interval > 0 && this.State is not null,
        Command.StaleReconfigure => this.Timed && this.Revision > 0 && this.State is not null,
        Command.Succeed or Command.Fail => this.Executing,
        Command.ObserveCancellation => this.CleaningUp,
        Command.StaleStart or Command.StaleCancel => this.Revision > 0,
        _ => this.State is not null || this.Purged,
    };

    public (WorkerModel Next, WorkActionStatus? Status) Step(Command command)
    {
        if (!this.CanIssue(command))
        {
            throw new InvalidOperationException($"Cannot issue {command} in {this}.");
        }

        if (command is Command.QueueRecurring or Command.QueueRetryOnly)
        {
            return (this.EnqueueTimed(command), null);
        }
        if (command == Command.QueueManual)
        {
            return (new(WorkerState.Queued, Calls: this.Calls), null);
        }
        if (command == Command.QueueAutomatic)
        {
            return (new(WorkerState.Running, Sequence: 1, Calls: this.Calls + 1), null);
        }
        if (this.Timed)
        {
            if (command is Command.AdvanceOne or Command.ReachDeadline or Command.PassDeadline)
            {
                return (this.Advance(command), null);
            }
            if (command is Command.ChangeBudget or Command.ChangeInterval or Command.DisableRecurrence or Command.StaleReconfigure)
            {
                return this.Reconfigure(command);
            }
            if (this.State == WorkerState.Running && command is Command.Succeed or Command.Fail or Command.Transient)
            {
                return (this.FinishAttempt(command), null);
            }
        }
        if (command is Command.Succeed or Command.Fail or Command.Transient or Command.ObserveCancellation)
        {
            // Once control is accepted it wins even if the executor returns a late result.
            var settled = this.State switch
            {
                WorkerState.Pausing => WorkerState.Paused,
                WorkerState.Canceling => WorkerState.Canceled,
                _ => command == Command.Fail ? WorkerState.Failed : WorkerState.Completed,
            };
            return (this with { State = settled, Sequence = this.Sequence + 1 }, null);
        }

        if (this.Purged)
        {
            return (this, WorkActionStatus.NotFound);
        }
        if (this.CleaningUp || command is Command.StaleCancel or Command.StaleStart)
        {
            return (this, WorkActionStatus.Conflict);
        }

        var accepted = this with { Revision = this.Revision + 1, Sequence = this.Sequence + 1 };
        WorkerModel? next = (this.State, command) switch
        {
            (WorkerState.Queued or WorkerState.Paused or WorkerState.Failed, Command.Start) =>
                accepted.BeginOccurrence(resetFailures: true),
            (WorkerState.Waiting or WorkerState.Retrying, Command.Push) => accepted.Wake(),
            (WorkerState.Waiting or WorkerState.Retrying, Command.Pause) =>
                accepted with { State = WorkerState.Paused, Due = null },
            (WorkerState.Waiting or WorkerState.Retrying, Command.Cancel) =>
                accepted with { State = WorkerState.Canceled, Due = null },
            (WorkerState.Queued, Command.Pause) => accepted with { State = WorkerState.Paused },
            (WorkerState.Running, Command.Pause) => accepted with { State = WorkerState.Pausing },
            (WorkerState.Queued or WorkerState.Paused or WorkerState.Failed, Command.Cancel) =>
                accepted with { State = WorkerState.Canceled },
            (WorkerState.Running, Command.Cancel) => accepted with { State = WorkerState.Canceling },
            (_, Command.Purge) when this.Final => accepted with { State = null, Purged = true },
            _ => null,
        };
        return next is null ? (this, WorkActionStatus.Invalid) : (next, WorkActionStatus.Accepted);
    }
}

internal static partial class WorkerSequences
{
    private static readonly Command[] Actions =
    [
        Command.Start, Command.Pause, Command.Cancel, Command.Purge, Command.Push,
        Command.StaleStart, Command.StaleCancel,
    ];

    public static Command[] Generate(int seed, int length)
    {
        var random = new Random(seed);
        var commands = new Command[length];
        var model = new WorkerModel();
        for (var i = 0; i < length; i++)
        {
            // Mix progress with invalid, competing and stale requests at every boundary.
            Command[] progress = model.State switch
            {
                null => [Command.QueueManual, Command.QueueAutomatic],
                WorkerState.Queued => [Command.Start, Command.Start, Command.Pause, Command.Cancel],
                WorkerState.Running => [Command.Pause, Command.Cancel, Command.Succeed, Command.Fail],
                WorkerState.Canceling or WorkerState.Pausing => [Command.ObserveCancellation, Command.Succeed, Command.Fail],
                WorkerState.Failed or WorkerState.Paused => [Command.Start, Command.Start, Command.Cancel],
                _ => [Command.Purge],
            };
            var choices = i > 0 && random.Next(100) < 40 ? Actions.Where(model.CanIssue).ToArray() : progress;
            commands[i] = choices[random.Next(choices.Length)];
            model = model.Step(commands[i]).Next;
        }
        return commands;
    }

    // Replay only legal driver sequences. Invalid management actions are legal inputs.
    public static async Task<Command[]> Shrink(Command[] prefix, Func<Command[], Task<bool>> reproduces)
    {
        // Try dropping complete earlier workers before reducing individual commands.
        // Removing just part of a preceding lifecycle can leave the next enqueue illegal.
        for (var i = prefix.Length - 1; i > 0; i--)
        {
            if (prefix[i] is Command.QueueManual or Command.QueueAutomatic or Command.QueueRecurring or Command.QueueRetryOnly &&
                await reproduces(prefix[i..]))
            {
                prefix = prefix[i..];
                break;
            }
        }
        for (var width = prefix.Length / 2; width > 0; width /= 2)
        {
            for (var start = 0; start + width <= prefix.Length;)
            {
                Command[] candidate = [.. prefix[..start], .. prefix[(start + width)..]];
                if (IsRunnable(candidate) && await reproduces(candidate))
                {
                    prefix = candidate;
                    start = 0;
                }
                else
                {
                    start++;
                }
            }
        }
        return prefix;
    }

    private static bool IsRunnable(Command[] commands)
    {
        var model = new WorkerModel();
        foreach (var command in commands)
        {
            if (!model.CanIssue(command))
            {
                return false;
            }
            model = model.Step(command).Next;
        }
        return commands.Length > 0;
    }
}
