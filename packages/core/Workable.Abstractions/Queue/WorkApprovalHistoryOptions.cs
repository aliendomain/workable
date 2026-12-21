namespace Workable;

/// <summary>Host policy for newly decided approvals. This policy is never part of the queued request.</summary>
public sealed record WorkApprovalHistoryOptions
{
    /// <summary>Duration measured from the decision, independent of worker retention.</summary>
    public WorkApprovalRetention Retention { get; init; } = WorkApprovalRetention.For(TimeSpan.FromDays(1));

    /// <summary>Projects only the audit copy. Returning null omits the payload. A noncritical exception omits it and sets ProjectionFailed. Critical runtime errors prevent the decision from committing.</summary>
    public Func<WorkApprovalDetails, WorkApprovalDetails?>? Project { get; init; }
}

/// <summary>Detached work data available to an approval history projection.</summary>
public sealed record WorkApprovalDetails(
    WorkSubjectId? Subject, string? Justification, string? Details, string? Reason, string? InputJson);

/// <summary>Retention for a terminal approval decision.</summary>
public sealed record WorkApprovalRetention
{
    private WorkApprovalRetention(TimeSpan? duration) => this.Duration = duration;

    /// <summary>Keep decisions until explicitly removed by the database owner.</summary>
    public static WorkApprovalRetention Forever { get; } = new(duration: null);

    /// <summary>A finite retention period of up to 365,000 days.</summary>
    public static WorkApprovalRetention For(TimeSpan duration)
        => duration > TimeSpan.Zero && duration <= TimeSpan.FromDays(365000)
            ? new(duration)
            : throw new ArgumentOutOfRangeException(nameof(duration));

    /// <summary>Null for Forever.</summary>
    public TimeSpan? Duration { get; }
}
