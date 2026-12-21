namespace Workable;

/// <summary>Typed progress for the current execution. Payloads are server-side JSON, never management output.</summary>
public interface IWorkCheckpoints
{
    /// <summary>Reads the most recent value or default if absent.</summary>
    Task<T?> Load<T>(CancellationToken cancellationToken = default);

    /// <summary>Atomically replaces the latest checkpoint.</summary>
    Task Save<T>(T value, CancellationToken cancellationToken = default);

    /// <summary>Removes the latest checkpoint.</summary>
    Task Clear(CancellationToken cancellationToken = default);
}

/// <summary>Describes an outstanding decision. Details must be safe for readers of the worker.</summary>
public sealed record WorkSuspension(Guid Id, string Details, bool IsApproval, DateTimeOffset RequestedAt, DateTimeOffset? ExpiresAt);

/// <summary>Outcome supplied on the next invocation after a suspension.</summary>
public sealed record WorkResolution(Guid SuspensionId, string Response, WorkActor Actor, DateTimeOffset ResolvedAt);
