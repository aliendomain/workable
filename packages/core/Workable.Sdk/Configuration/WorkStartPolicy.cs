using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Workable;

/// <summary>
/// Controls automatic start and how long an in-memory enqueue waits. Durable enqueue returns at acceptance.
/// </summary>
public enum WorkStartPolicy
{
    /// <summary>
    /// Accept the worker without starting it automatically.
    /// </summary>
    DoNotStart,

    /// <summary>
    /// Start the worker automatically and return after acceptance.
    /// </summary>
    StartAndReturnAfterAccepted,

    /// <summary>
    /// Start automatically. In-memory enqueue waits for start or an earlier completion.
    /// </summary>
    StartAndReturnAfterStarted,

    /// <summary>
    /// Start automatically. In-memory enqueue waits for a completion outcome.
    /// </summary>
    StartAndReturnAfterCompleted,
}
