#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ====================================================================

using System.Globalization;
using DotNetResiliencePipeline.Exceptions;

namespace DotNetResiliencePipeline.Data;

/// <summary>
/// Execution record for tracking individual operation executions.
/// </summary>
public sealed class ExecutionRecord
{
    /// <summary>
    /// Gets or sets the unique identifier of this execution. Defaults to a new GUID.
    /// </summary>
    public string ExecutionId { get; set; } = Guid.NewGuid().ToString();

    /// <summary>
    /// Gets or sets the name of the policy that was executed.
    /// </summary>
    public string PolicyName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the identifier of the policy that was executed.
    /// </summary>
    public string PolicyId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the execution succeeded.
    /// </summary>
    public bool IsSuccess { get; set; }

    /// <summary>
    /// Gets or sets the total execution time, in milliseconds.
    /// </summary>
    public long ExecutionTimeMs { get; set; }

    /// <summary>
    /// Gets or sets the number of attempts made during the execution.
    /// </summary>
    public int AttemptCount { get; set; }

    /// <summary>
    /// Gets or sets the error message if the execution failed; otherwise <c>null</c>.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Gets or sets the error type name if the execution failed; otherwise <c>null</c>.
    /// </summary>
    public string? ErrorType { get; set; }

    /// <summary>
    /// Gets or sets the UTC time at which the execution occurred. Defaults to the time of creation.
    /// </summary>
    public DateTime ExecutedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Gets or sets additional key-value metadata associated with the execution.
    /// </summary>
    public Dictionary<string, object> Metadata { get; set; } = new();

    /// <summary>
    /// Returns a culture-invariant summary of this execution record.
    /// </summary>
    /// <returns>A string containing the policy name, success flag, execution time, and timestamp.</returns>
    public override string ToString()
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "PolicyName={0}, IsSuccess={1}, ExecutionTimeMs={2}, ExecutedAt={3:O}",
            PolicyName,
            IsSuccess,
            ExecutionTimeMs,
            ExecutedAt);
    }
}

/// <summary>
/// Repository for managing execution history and metrics.
/// </summary>
public sealed class ExecutionHistoryRepository
{
    private readonly List<ExecutionRecord> _history;
    private readonly object _lockObj = new object();
    private readonly int _maxRetentionMinutes;
    private readonly int _maxRecords;
    private DateTime _lastCleanup = DateTime.UtcNow;

    /// <summary>
    /// The default number of minutes execution records are retained.
    /// </summary>
    public const int DefaultRetentionMinutes = 60;
    /// <summary>
    /// The default maximum number of execution records held in memory. When exceeded, the oldest records are dropped.
    /// </summary>
    public const int DefaultMaxRecords = 10_000;
    /// <summary>
    /// The interval, in minutes, between automatic cleanups of expired execution records.
    /// </summary>
    private const int CleanupIntervalMinutes = 5;
    private const int P50Rank = 50;
    private const int P90Rank = 90;
    private const int P99Rank = 99;
    private const double PercentageFactor = 100.0;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExecutionHistoryRepository"/> class.
    /// </summary>
    /// <param name="maxRetentionMinutes">How long, in minutes, records are kept before cleanup removes them.</param>
    /// <param name="maxRecords">The maximum number of records held at once. Each <see cref="Record"/> call that exceeds it drops the oldest records. Must be greater than zero.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRecords"/> is less than or equal to zero.</exception>
    public ExecutionHistoryRepository(int maxRetentionMinutes = DefaultRetentionMinutes, int maxRecords = DefaultMaxRecords)
    {
        if (maxRecords <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRecords), maxRecords, "Maximum record count must be greater than zero.");

        _history = new List<ExecutionRecord>();
        _maxRetentionMinutes = maxRetentionMinutes;
        _maxRecords = maxRecords;
    }

    /// <summary>
    /// Records an execution event.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when record is null.</exception>
    /// <exception cref="ValidationException">Thrown when record data is invalid.</exception>
    public void Record(ExecutionRecord record)
    {
        if (record is null)
            throw new ArgumentNullException(nameof(record));

        if (string.IsNullOrWhiteSpace(record.PolicyName))
            throw new ValidationException("Policy name is required", new Dictionary<string, string> { { nameof(record.PolicyName), "Policy name cannot be null or whitespace" } });

        if (string.IsNullOrWhiteSpace(record.PolicyId))
            throw new ValidationException("Policy ID is required", new Dictionary<string, string> { { nameof(record.PolicyId), "Policy ID cannot be null or whitespace" } });

        if (record.ExecutionTimeMs < 0)
            throw new ValidationException("Execution time cannot be negative", new Dictionary<string, string> { { nameof(record.ExecutionTimeMs), "Execution time must be non-negative" } });

        lock (_lockObj)
        {
            _history.Add(record);

            if (_history.Count > _maxRecords)
            {
                // Records are appended in chronological order, so the oldest ones sit at the front.
                _history.RemoveRange(0, _history.Count - _maxRecords);
            }

            _performCleanupIfNeeded();
        }
    }

    /// <summary>
    /// Gets all execution records.
    /// </summary>
    public List<ExecutionRecord> GetAll()
    {
        lock (_lockObj)
        {
            return _history.ToList();
        }
    }

    /// <summary>
    /// Gets execution records for a specific policy.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when policyId is null.</exception>
    public List<ExecutionRecord> GetByPolicyId(string policyId)
    {
        if (string.IsNullOrEmpty(policyId))
            throw new ArgumentException("Policy ID cannot be empty", nameof(policyId));

        lock (_lockObj)
        {
            return _history.Where(r => r.PolicyId == policyId).ToList();
        }
    }

    /// <summary>
    /// Gets execution records within a time range.
    /// </summary>
    /// <exception cref="ValidationException">Thrown when time range is invalid.</exception>
    public List<ExecutionRecord> GetByTimeRange(DateTime startTime, DateTime endTime)
    {
        if (startTime > endTime)
            throw new ValidationException("Start time must be before end time", new Dictionary<string, string> { { nameof(startTime), "Start time must be before end time" } });

        lock (_lockObj)
        {
            return _history.Where(r => r.ExecutedAt >= startTime && r.ExecutedAt <= endTime).ToList();
        }
    }

    /// <summary>
    /// Gets failed execution records.
    /// </summary>
    public List<ExecutionRecord> GetFailedExecutions()
    {
        lock (_lockObj)
        {
            return _history.Where(r => !r.IsSuccess).ToList();
        }
    }

    /// <summary>
    /// Gets successful execution records.
    /// </summary>
    public List<ExecutionRecord> GetSuccessfulExecutions()
    {
        lock (_lockObj)
        {
            return _history.Where(r => r.IsSuccess).ToList();
        }
    }

    /// <summary>
    /// Gets the latest N execution records.
    /// </summary>
    /// <exception cref="ValidationException">Thrown when count is invalid.</exception>
    public List<ExecutionRecord> GetLatest(int count)
    {
        if (count <= 0)
            throw new ValidationException("Count must be greater than 0", new Dictionary<string, string> { { nameof(count), "Count must be positive" } });

        lock (_lockObj)
        {
            return _history.OrderByDescending(r => r.ExecutedAt).Take(count).ToList();
        }
    }

    /// <summary>
    /// Calculates average execution time across all records.
    /// </summary>
    public double GetAverageExecutionTime()
    {
        lock (_lockObj)
        {
            return _history.Count == 0 ? 0 : _history.Average(r => r.ExecutionTimeMs);
        }
    }

    /// <summary>
    /// Calculates success rate.
    /// </summary>
    public double GetSuccessRate()
    {
        lock (_lockObj)
        {
            if (_history.Count == 0)
                return 0;

            var successCount = _history.Count(r => r.IsSuccess);
            return (successCount * PercentageFactor) / _history.Count;
        }
    }

    /// <summary>
    /// Gets total execution count.
    /// </summary>
    public int Count()
    {
        lock (_lockObj)
        {
            return _history.Count;
        }
    }

    /// <summary>
    /// Clears all execution records.
    /// </summary>
    public void Clear()
    {
        lock (_lockObj)
        {
            _history.Clear();
        }
    }

    /// <summary>
    /// Deletes execution records older than retention period.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    public int DeleteOldRecords()
    {
        lock (_lockObj)
        {
            var cutoffTime = DateTime.UtcNow.AddMinutes(-_maxRetentionMinutes);
            var initialCount = _history.Count;

            _history.RemoveAll(r => r.ExecutedAt < cutoffTime);

            return initialCount - _history.Count;
        }
    }

    /// <summary>
    /// Gets error statistics.
    /// </summary>
    public Dictionary<string, int> GetErrorStatistics()
    {
        lock (_lockObj)
        {
            return _history
                .Where(r => !r.IsSuccess && !string.IsNullOrEmpty(r.ErrorType))
                .GroupBy(r => r.ErrorType)
                .ToDictionary(g => g.Key!, g => g.Count());
        }
    }

    /// <summary>
    /// Gets execution records grouped by policy.
    /// </summary>
    public Dictionary<string, List<ExecutionRecord>> GetByPolicy()
    {
        lock (_lockObj)
        {
            return _history.GroupBy(r => r.PolicyName).ToDictionary(g => g.Key, g => g.ToList());
        }
    }

    /// <summary>
    /// Calculates P50, P90, and P99 latency percentiles across all execution records.
    /// </summary>
    /// <returns>A struct containing the computed percentiles.</returns>
    public LatencyPercentiles GetLatencyPercentiles()
    {
        lock (_lockObj)
        {
            if (_history.Count == 0)
            {
                return new LatencyPercentiles();
            }

            // Extract all execution times and sort them
            var executionTimes = _history
                .Select(r => (double)r.ExecutionTimeMs)
                .OrderBy(time => time)
                .ToList();

            var count = executionTimes.Count;

            return new LatencyPercentiles
            {
                P50 = GetPercentile(executionTimes, P50Rank, count),
                P90 = GetPercentile(executionTimes, P90Rank, count),
                P99 = GetPercentile(executionTimes, P99Rank, count)
            };
        }
    }

    /// <summary>
    /// Helper method to compute a percentile from an ordered list.
    /// </summary>
    private static double GetPercentile(List<double> sortedValues, int percentile, int count)
    {
        if (count == 0)
        {
            return 0;
        }

        // Calculate index using nearest-rank method
        var rank = (percentile / 100.0) * count;
        var index = (int)Math.Ceiling(rank) - 1;

        if (index < 0)
        {
            index = 0;
        }

        if (index >= count)
        {
            index = count - 1;
        }

        return sortedValues[index];
    }

    private void _performCleanupIfNeeded()
    {
        // Cleanup every 5 minutes to avoid locking on every record
        if ((DateTime.UtcNow - _lastCleanup).TotalMinutes >= CleanupIntervalMinutes)
        {
            DeleteOldRecords();
            _lastCleanup = DateTime.UtcNow;
        }
    }
}

/// <summary>
/// Contains computed latency percentiles (P50, P90, P99).
/// </summary>
public readonly struct LatencyPercentiles
{
    /// <summary>
    /// Gets the 50th percentile (median) execution time, in milliseconds.
    /// </summary>
    public double P50 { get; init; }

    /// <summary>
    /// Gets the 90th percentile execution time, in milliseconds.
    /// </summary>
    public double P90 { get; init; }

    /// <summary>
    /// Gets the 99th percentile execution time, in milliseconds.
    /// </summary>
    public double P99 { get; init; }

    /// <summary>
    /// Returns a culture-invariant summary of the P50, P90, and P99 latency values, in milliseconds.
    /// </summary>
    /// <returns>A string containing the P50, P90, and P99 values.</returns>
    public override string ToString()
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "P50={0:F2}ms, P90={1:F2}ms, P99={2:F2}ms",
            P50,
            P90,
            P99);
    }
}
