#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Diagnostics;

namespace DotNetResiliencePipeline.Utilities;

/// <summary>
/// Helper class for throttling and rate limiting at the policy level.
/// Provides leaky bucket and sliding window algorithms for flow control.
/// </summary>
public sealed class ThrottlingHelper
{
    private const int DefaultMaxThrottles = 1000;
    private const int DefaultBurstSize = 0;
    private const int DefaultRequestCost = 1;
    private const int EmptyThrottleCount = 0;
    private const int InitialStatisticValue = 0;
    private const double InitialThrottleRate = 0.0;
    private const int NoExpiredThrottlesRemoved = 0;

    private readonly ConcurrentDictionary<string, Throttle> _throttles = new();
    private readonly LinkedList<string> _lruList = new();
    private readonly object _evictionLock = new object();

    /// <summary>
    /// Gets or sets the maximum number of throttles that can be tracked.
    /// When exceeded, least recently used throttles are evicted.
    /// </summary>
    public int MaxThrottles { get; set; } = DefaultMaxThrottles;

    /// <summary>
    /// Creates or gets a throttle for a policy with rate limits.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the maximum number of throttles is exceeded and eviction fails.</exception>
    public Throttle GetOrCreateThrottle(string policyName, int maxRequestsPerSecond, int burstSize = DefaultBurstSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyName);

        // Try to get existing throttle first
        if (_throttles.TryGetValue(policyName, out var existingThrottle))
        {
            UpdateLru(policyName);
            return existingThrottle;
        }

        // Create new throttle
        var newThrottle = new Throttle(maxRequestsPerSecond, burstSize);

        // Add to dictionary
        var added = _throttles.TryAdd(policyName, newThrottle);
        if (!added)
        {
            // Concurrent add failed, try to get again
            if (_throttles.TryGetValue(policyName, out existingThrottle))
            {
                UpdateLru(policyName);
                return existingThrottle;
            }
            throw new InvalidOperationException("Failed to add throttle for policy: " + policyName);
        }

        UpdateLru(policyName);

        // Enforce size limit
        EnforceSizeLimit();

        return newThrottle;
    }

    /// <summary>
    /// Checks if a request should be throttled.
    /// </summary>
    public bool ShouldThrottle(string policyName, int cost = DefaultRequestCost)
    {
        ArgumentException.ThrowIfNullOrEmpty(policyName);

        if (!_throttles.TryGetValue(policyName, out var throttle))
            return false;

        return !throttle.IsAllowed(cost);
    }

    /// <summary>
    /// Gets throttle statistics for a policy.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="policyName"/> is null or whitespace.</exception>
    public ThrottleStatistics GetStatistics(string policyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyName);

        if (_throttles.TryGetValue(policyName, out var throttle))
        {
            UpdateLru(policyName);
            var stats = throttle.GetStatistics();
            stats.PolicyName = policyName;
            return stats;
        }

        return new ThrottleStatistics { PolicyName = policyName };
    }

    /// <summary>
    /// Gets statistics for all throttles.
    /// </summary>
    public Dictionary<string, ThrottleStatistics> GetAllStatistics()
    {
        // Update LRU for all entries
        foreach (var key in _throttles.Keys.ToList())
        {
            UpdateLru(key);
        }

        return _throttles.ToDictionary(
            x => x.Key,
            x =>
            {
                var stats = x.Value.GetStatistics();
                stats.PolicyName = x.Key;
                return stats;
            });
    }

    /// <summary>
    /// Resets throttle for a policy.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="policyName"/> is null or whitespace.</exception>
    public void ResetThrottle(string policyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyName);

        _throttles.TryRemove(policyName, out _);
        RemoveFromLru(policyName);
    }

    /// <summary>
    /// Clears all throttles.
    /// </summary>
    public void Clear()
    {
        lock (_evictionLock)
        {
            _throttles.Clear();
            _lruList.Clear();
        }
    }

    /// <summary>
    /// Returns a concise string representation of the throttling helper.
    /// Includes statistics for the most recently used throttle.
    /// </summary>
    public override string ToString()
    {
        string policyName = string.Empty;
        int maxRate = InitialStatisticValue;
        long totalRequests = InitialStatisticValue;
        long allowedRequests = InitialStatisticValue;
        long throttledRequests = InitialStatisticValue;
        double throttleRate = InitialThrottleRate;

        lock (_evictionLock)
        {
            if (_lruList.Count > EmptyThrottleCount && _lruList.Last != null)
            {
                string candidatePolicyName = _lruList.Last.Value;
                if (_throttles.TryGetValue(candidatePolicyName, out var throttle))
                {
                    var stats = throttle.GetStatistics();
                    policyName = stats.PolicyName ?? string.Empty;
                    maxRate = stats.MaxRate;
                    totalRequests = stats.TotalRequests;
                    allowedRequests = stats.AllowedRequests;
                    throttledRequests = stats.ThrottledRequests;
                    throttleRate = stats.ThrottleRate;
                }
            }
        }

        return $"ThrottlingHelper {{ PolicyName = {policyName}, MaxRate = {maxRate}, TotalRequests = {totalRequests}, AllowedRequests = {allowedRequests}, ThrottledRequests = {throttledRequests}, ThrottleRate = {throttleRate} }}";
    }

    /// <summary>
    /// Removes expired throttles based on LRU tracking.
    /// </summary>
    /// <returns>Number of throttles removed.</returns>
    public int CleanupExpired()
    {
        // Note: Throttle doesn't track expiration, so we can't clean up based on that
        // This method is kept for API consistency with similar services
        return NoExpiredThrottlesRemoved;
    }

    private void UpdateLru(string policyName)
    {
        lock (_evictionLock)
        {
            // Remove from current position if exists
            _lruList.Remove(policyName);
            // Add to end (most recently used)
            _lruList.AddLast(policyName);
        }
    }

    private void RemoveFromLru(string policyName)
    {
        lock (_evictionLock)
        {
            _lruList.Remove(policyName);
        }
    }

    private void EnforceSizeLimit()
    {
        lock (_evictionLock)
        {
            if (_throttles.Count <= MaxThrottles)
                return;

            // Evict least recently used throttles until we're under the limit
            while (_throttles.Count > MaxThrottles && _lruList.Count > EmptyThrottleCount)
            {
                var lruKey = _lruList.First?.Value;
                if (lruKey != null && _throttles.TryRemove(lruKey, out _))
                {
                    _lruList.RemoveFirst();
                }
                else if (lruKey != null)
                {
                    // Key not found in dictionary, remove from LRU list
                    _lruList.RemoveFirst();
                }
                else
                {
                    // Empty list, break to avoid infinite loop
                    break;
                }
            }
        }
    }
}

/// <summary>
/// Individual throttle implementation using leaky bucket algorithm.
/// </summary>
public sealed class Throttle
{
    private const int DefaultBurstSize = 0;
    private const int DefaultRequestCost = 1;
    private const int NoRequests = 0;
    private const double PercentageMultiplier = 100.0;
    private const double MinimumElapsedSeconds = 0;

    private readonly int _maxRate;
    private readonly int _burstSize;
    private double _tokens;
    private DateTime _lastRefill;
    private long _totalRequests;
    private long _allowedRequests;
    private long _throttledRequests;
    private readonly object _lockObj = new object();

    /// <summary>
    /// Initializes a new instance of the <see cref="Throttle"/> class.
    /// </summary>
    /// <param name="maxRequestsPerSecond">The sustained rate limit, in requests per second.</param>
    /// <param name="burstSize">The maximum number of tokens that can accumulate for bursts.</param>
    public Throttle(int maxRequestsPerSecond, int burstSize = DefaultBurstSize)
    {
        _maxRate = maxRequestsPerSecond;
        _burstSize = burstSize > DefaultBurstSize ? burstSize : maxRequestsPerSecond;
        _tokens = _burstSize;
        _lastRefill = DateTime.UtcNow;
    }

    /// <summary>
    /// Checks if a request is allowed under the current rate limit.
    /// </summary>
    public bool IsAllowed(int cost = DefaultRequestCost)
    {
        lock (_lockObj)
        {
            RefillTokens();
            _totalRequests++;

            if (_tokens >= cost)
            {
                _tokens -= cost;
                _allowedRequests++;
                return true;
            }

            _throttledRequests++;
            return false;
        }
    }

    /// <summary>
    /// Gets current throttle statistics.
    /// </summary>
    public ThrottleStatistics GetStatistics()
    {
        lock (_lockObj)
        {
            return new ThrottleStatistics
            {
                MaxRate = _maxRate,
                TotalRequests = _totalRequests,
                AllowedRequests = _allowedRequests,
                ThrottledRequests = _throttledRequests,
                ThrottleRate = _totalRequests > NoRequests ? (_throttledRequests * PercentageMultiplier) / _totalRequests : NoRequests,
                AvailableTokens = (int)_tokens,
                BurstCapacity = _burstSize
            };
        }
    }

    /// <summary>
    /// Refills tokens based on time elapsed.
    /// </summary>
    private void RefillTokens()
    {
        var now = DateTime.UtcNow;
        var elapsed = (now - _lastRefill).TotalSeconds;

        if (elapsed > MinimumElapsedSeconds)
        {
            var tokensToAdd = _maxRate * elapsed;
            _tokens = Math.Min(_tokens + tokensToAdd, _burstSize);
            _lastRefill = now;
        }
    }
}

/// <summary>
/// Statistics for a throttle.
/// </summary>
public sealed class ThrottleStatistics
{
    private const int NoThrottledRequests = 0;

    /// <summary>Gets the policy name.</summary>
    public string? PolicyName { get; set; }

    /// <summary>Gets the maximum allowed requests per second.</summary>
    public int MaxRate { get; set; }

    /// <summary>Gets the total number of requests processed.</summary>
    public long TotalRequests { get; set; }

    /// <summary>Gets the number of requests that were allowed.</summary>
    public long AllowedRequests { get; set; }

    /// <summary>Gets the number of requests that were throttled.</summary>
    public long ThrottledRequests { get; set; }

    /// <summary>Gets the throttle rate as a percentage (0-100).</summary>
    public double ThrottleRate { get; set; }

    /// <summary>Gets the number of available tokens in the bucket.</summary>
    public int AvailableTokens { get; set; }

    /// <summary>Gets the burst capacity of the throttle.</summary>
    public int BurstCapacity { get; set; }

    /// <summary>Gets whether throttling is currently active.</summary>
    public bool IsThrottling => ThrottledRequests > NoThrottledRequests;

    /// <summary>
    /// Returns a string representation of the throttle statistics.
    /// </summary>
    public override string ToString() => $"ThrottleStatistics {{ PolicyName = {PolicyName}, MaxRate = {MaxRate}, TotalRequests = {TotalRequests}, AllowedRequests = {AllowedRequests}, ThrottledRequests = {ThrottledRequests}, ThrottleRate = {ThrottleRate}, AvailableTokens = {AvailableTokens}, BurstCapacity = {BurstCapacity}, IsThrottling = {IsThrottling} }}";
}

/// <summary>
/// Extension methods for throttling operations.
/// </summary>
public static class ThrottlingExtensions
{
    private const int InitialAttemptCount = 0;
    private const int MaxAttempts = 3;
    private const double DefaultRetryDelayMilliseconds = 100;
    private const string RequestThrottledMessageFormat = "Request throttled after {0} attempts for policy: {1}";

    /// <summary>
    /// Executes a function with throttling protection.
    /// </summary>
    public static async Task<T> ExecuteWithThrottlingAsync<T>(
        this ThrottlingHelper throttler,
        string policyName,
        Func<Task<T>> operation,
        TimeSpan? retryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(throttler);
        ArgumentException.ThrowIfNullOrEmpty(policyName);
        ArgumentNullException.ThrowIfNull(operation);

        int attempts = InitialAttemptCount;
        retryDelay ??= TimeSpan.FromMilliseconds(DefaultRetryDelayMilliseconds);

        while (attempts < MaxAttempts)
        {
            if (!throttler.ShouldThrottle(policyName))
                return await operation();

            attempts++;
            if (attempts < MaxAttempts)
                await Task.Delay(retryDelay.Value);
        }

        throw new InvalidOperationException(string.Format(RequestThrottledMessageFormat, MaxAttempts, policyName));
    }

    /// <summary>
    /// Executes an action with throttling protection.
    /// </summary>
    public static async Task ExecuteWithThrottlingAsync(
        this ThrottlingHelper throttler,
        string policyName,
        Func<Task> operation,
        TimeSpan? retryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(throttler);
        ArgumentException.ThrowIfNullOrEmpty(policyName);
        ArgumentNullException.ThrowIfNull(operation);

        int attempts = InitialAttemptCount;
        retryDelay ??= TimeSpan.FromMilliseconds(DefaultRetryDelayMilliseconds);

        while (attempts < MaxAttempts)
        {
            if (!throttler.ShouldThrottle(policyName))
            {
                await operation();
                return;
            }

            attempts++;
            if (attempts < MaxAttempts)
                await Task.Delay(retryDelay.Value);
        }

        throw new InvalidOperationException(string.Format(RequestThrottledMessageFormat, MaxAttempts, policyName));
    }
}
