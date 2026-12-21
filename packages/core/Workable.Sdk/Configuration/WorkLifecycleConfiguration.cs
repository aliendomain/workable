namespace Workable;

/// <summary>Definition-owned persistence and review policy. Increase Version when saved data or approval meaning changes.</summary>
public sealed record WorkLifecycleConfiguration(
    bool Checkpoints = false,
    bool Suspensions = false,
    bool RequireApproval = false,
    int Version = 1,
    TimeSpan? ApprovalLifetime = null,
    bool AllowSelfApproval = false)
{
    /// <summary>Whether this definition requires a lifecycle-aware persistence provider.</summary>
    public bool IsEnabled => Checkpoints || Suspensions || RequireApproval;
}
