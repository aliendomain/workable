namespace Workable.Tests;

// Hold one continuation so another action can run before the original await resumes.
internal sealed class HoldFirstContinuation : SynchronizationContext
{
    public TaskCompletionSource<Action> Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<T> Capture<T>(Func<Task<T>> start)
    {
        var previous = Current;
        try
        {
            SetSynchronizationContext(this);
            return start();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }

    public override void Post(SendOrPostCallback callback, object? state)
    {
        if (!this.Posted.TrySetResult(() => callback(state)))
        {
            base.Post(callback, state);
        }
    }
}
