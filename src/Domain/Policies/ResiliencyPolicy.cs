#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetResiliencePipeline.Domain.Policies;

/// <summary>
/// Base class for all resilience policies defining common properties and behavior.
/// </summary>
public abstract class ResiliencyPolicy
{
    /// <summary>
    /// Unique identifier for this policy instance.
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>
    /// Friendly name for the policy. Used in pipeline output and exception messages.
    /// Defaults to the policy type name when not supplied.
    /// </summary>
    public string Name { get; set; }

    /// <summary>
    /// Whether this policy is currently enabled.
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Policy creation timestamp.
    /// </summary>
    public DateTime CreatedAt { get; } = DateTime.UtcNow;

    /// <summary>
    /// Last modification timestamp.
    /// </summary>
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;

    private long _totalExecutions;
    private long _successfulExecutions;
    private long _failedExecutions;

    /// <summary>
    /// Total executions tracked by this policy.
    /// </summary>
    public long TotalExecutions
    {
        get => Interlocked.Read(ref _totalExecutions);
        protected set => Interlocked.Exchange(ref _totalExecutions, value);
    }

    /// <summary>
    /// Total successful executions.
    /// </summary>
    public long SuccessfulExecutions
    {
        get => Interlocked.Read(ref _successfulExecutions);
        protected set => Interlocked.Exchange(ref _successfulExecutions, value);
    }

    /// <summary>
    /// Total failed executions.
    /// </summary>
    public long FailedExecutions
    {
        get => Interlocked.Read(ref _failedExecutions);
        protected set => Interlocked.Exchange(ref _failedExecutions, value);
    }

    /// <summary>
    /// Tags for categorizing or filtering policies.
    /// </summary>
    public List<string> Tags { get; set; } = new();

    /// <summary>
    /// Custom metadata associated with this policy.
    /// </summary>
    public Dictionary<string, object> Metadata { get; set; } = new();

    /// <summary>
    /// Initializes the policy with the given name.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is null, empty or whitespace.</exception>
    protected ResiliencyPolicy(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Policy name cannot be empty", nameof(name));

        Name = name;
    }

    /// <summary>
    /// Records a successful execution.
    /// </summary>
    public virtual void RecordSuccess()
    {
        Interlocked.Increment(ref _totalExecutions);
        Interlocked.Increment(ref _successfulExecutions);
        ModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Records a failed execution.
    /// </summary>
    public virtual void RecordFailure()
    {
        Interlocked.Increment(ref _totalExecutions);
        Interlocked.Increment(ref _failedExecutions);
        ModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Calculates the success rate as a percentage (0-100).
    /// </summary>
    public double GetSuccessRate()
    {
        // Read successes before totals: RecordSuccess increments the total first, so the
        // total read afterwards is never smaller than the successes already counted.
        long successful = SuccessfulExecutions;
        long total = TotalExecutions;

        if (total == 0)
            return 0;

        return (successful * 100.0) / total;
    }

    /// <summary>
    /// Resets all execution statistics.
    /// </summary>
    public virtual void ResetStatistics()
    {
        Interlocked.Exchange(ref _totalExecutions, 0);
        Interlocked.Exchange(ref _successfulExecutions, 0);
        Interlocked.Exchange(ref _failedExecutions, 0);
        ModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Gets a snapshot of the current policy state.
    /// </summary>
    public virtual PolicySnapshot GetSnapshot()
    {
        return new PolicySnapshot
        {
            PolicyId = Id,
            PolicyName = Name,
            PolicyType = this.GetType().Name,
            IsEnabled = IsEnabled,
            TotalExecutions = TotalExecutions,
            SuccessfulExecutions = SuccessfulExecutions,
            FailedExecutions = FailedExecutions,
            SuccessRate = GetSuccessRate(),
            SnapshotTime = DateTime.UtcNow
        };
    }
}

/// <summary>
/// Snapshot of a policy's current state for reporting and monitoring.
/// </summary>
public sealed class PolicySnapshot
{
    /// <summary>
    /// Identifier of the policy at the time of the snapshot.
    /// </summary>
    public string PolicyId { get; set; } = string.Empty;

    /// <summary>
    /// Friendly name of the policy.
    /// </summary>
    public string PolicyName { get; set; } = string.Empty;

    /// <summary>
    /// Name of the policy's concrete type (e.g. <c>RetryPolicy</c>).
    /// </summary>
    public string PolicyType { get; set; } = string.Empty;

    /// <summary>
    /// Whether the policy was enabled when the snapshot was taken.
    /// </summary>
    public bool IsEnabled { get; set; }

    /// <summary>
    /// Total executions tracked by the policy.
    /// </summary>
    public long TotalExecutions { get; set; }

    /// <summary>
    /// Total successful executions tracked by the policy.
    /// </summary>
    public long SuccessfulExecutions { get; set; }

    /// <summary>
    /// Total failed executions tracked by the policy.
    /// </summary>
    public long FailedExecutions { get; set; }

    /// <summary>
    /// Success rate as a percentage (0-100).
    /// </summary>
    public double SuccessRate { get; set; }

    /// <summary>
    /// UTC time at which the snapshot was taken.
    /// </summary>
    public DateTime SnapshotTime { get; set; }

    /// <summary>
    /// Policy-specific metadata captured in the snapshot, or <see langword="null"/> if none.
    /// </summary>
    public Dictionary<string, object>? Metadata { get; set; }

    /// <summary>
    /// Returns a string representation of the policy snapshot.
    /// </summary>
    public override string ToString()
    {
        return $"PolicySnapshot {{ PolicyId = {PolicyId}, PolicyName = {PolicyName}, PolicyType = {PolicyType}, IsEnabled = {IsEnabled}, TotalExecutions = {TotalExecutions}, SuccessfulExecutions = {SuccessfulExecutions}, FailedExecutions = {FailedExecutions}, SuccessRate = {SuccessRate}, SnapshotTime = {SnapshotTime}, Metadata = {Metadata} }}";
    }
}
