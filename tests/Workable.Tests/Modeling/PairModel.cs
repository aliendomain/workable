using static Workable.Tests.Modeling.Command;

namespace Workable.Tests.Modeling;

internal readonly record struct PairMove(int Subject, Command Command, bool ChangePolicy = false)
{
    public override string ToString() => $"{(this.Subject == 0 ? "A" : "B")}.{(this.ChangePolicy ? "Set" : "")}{this.Command}";
}

// Two subjects share one strict slot. Subject ownership and execution capacity
// have different lifetimes, including while a final worker is retained.
internal sealed class PairModel(WorkConcurrencyBlockingMode mode)
{
    private readonly WorkerModel[] workers = [new(), new()];
    private readonly bool[] automatic = new bool[2];
    public WorkerModel this[int subject] => this.workers[subject];
    public bool Automatic(int subject) => this.automatic[subject];

    private bool HoldsSlot(WorkerModel worker) => worker.State switch
    {
        WorkerState.Paused => mode is WorkConcurrencyBlockingMode.WhileExecutingOrPaused
            or WorkConcurrencyBlockingMode.WhileExecutingPausedOrFailed,
        WorkerState.Failed => mode is WorkConcurrencyBlockingMode.WhileExecutingOrFailed
            or WorkConcurrencyBlockingMode.WhileExecutingPausedOrFailed,
        _ => worker.Executing,
    };

    public bool CanIssue(PairMove move)
    {
        var state = this[move.Subject].State;
        if (move.ChangePolicy)
        {
            return state == WorkerState.Queued;
        }
        return move.Command switch
        {
            QueueManual or QueueAutomatic => true,
            Start => state is WorkerState.Queued or WorkerState.Failed or WorkerState.Paused,
            _ => this[move.Subject].CanIssue(move.Command),
        };
    }

    public (bool Duplicate, WorkActionStatus? Status) Apply(PairMove move)
    {
        var (who, command, changePolicy) = move;
        var worker = this[who];
        WorkActionStatus? status = null;
        if (command is QueueManual or QueueAutomatic)
        {
            if (changePolicy)
            {
                this.workers[who] = worker with { Revision = worker.Revision + 1 };
                status = WorkActionStatus.Accepted;
            }
            else
            {
                if (worker.State is not (null or WorkerState.Canceled))
                {
                    return (true, null);
                }
                this.workers[who] = new(WorkerState.Queued, Calls: worker.Calls);
            }
            this.automatic[who] = command == QueueAutomatic;
        }
        else if (command == Start && this.HoldsSlot(this[1 - who]))
        {
            return (false, WorkActionStatus.Invalid);
        }
        else
        {
            (this.workers[who], status) = worker.Step(command);
        }

        for (var i = 0; i < 2; i++)
        {
            if (this[i].State == WorkerState.Queued && this.automatic[i] && !this.HoldsSlot(this[1 - i]))
            {
                this.workers[i] = this[i] with
                {
                    State = WorkerState.Running, Sequence = this[i].Sequence + 1, Calls = this[i].Calls + 1,
                };
            }
        }
        return (false, status);
    }

    public static PairMove[] Generate(WorkConcurrencyBlockingMode mode, int seed, int length)
    {
        var random = new Random(seed);
        var model = new PairModel(mode);
        var moves = new PairMove[length];
        for (var i = 0; i < length; i++)
        {
            var who = random.Next(2);
            Command[] choices = model[who].State switch
            {
                null => [QueueAutomatic, QueueAutomatic, QueueManual],
                WorkerState.Queued => [Start, Start, QueueAutomatic, QueueManual, Cancel, Pause, Purge],
                WorkerState.Running => [Succeed, Fail, Pause, Cancel, QueueAutomatic, Purge],
                WorkerState.Canceling or WorkerState.Pausing => [ObserveCancellation, Succeed, Fail, Pause, Cancel, QueueAutomatic],
                WorkerState.Failed or WorkerState.Paused => [Start, Start, Cancel, Purge, QueueAutomatic],
                _ => [QueueAutomatic, QueueManual, Purge, Purge],
            };
            var command = choices[random.Next(choices.Length)];
            var reconfigure = model[who].State == WorkerState.Queued &&
                command is QueueManual or QueueAutomatic && random.Next(4) != 0;
            moves[i] = new(who, command, reconfigure);
            model.Apply(moves[i]);
        }
        return moves;
    }
}
