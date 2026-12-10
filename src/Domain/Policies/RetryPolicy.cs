#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using DotNetResiliencePipeline.Utilities;

namespace DotNetResiliencePipeline.Domain.Policies;

/// <summary>
/// Retry policy with exponential backoff and jitter for transient failure handling.
/// </summary>
[DebuggerDisplay("Retry(max={MaxRetries}, base={InitialDelay.TotalMilliseconds}ms, strategy={Strategy})")]
public sealed class RetryPolicy : ResiliencyPolicy
{
    /// <summary>
    /// Strategies for calculating the delay between retry attempts.
    /// </summary>
    public enum BackoffStrategy
    {
        /// <summary>
        /// Every retry waits the same <see cref="InitialDelay"/>.
        /// </summary>
        Fixed,

        /// <summary>
        /// Delay grows linearly with the attempt number.
        /// </summary>
        Linear,

        /// <summary>
        /// Delay is multiplied by <see cref="BackoffMultiplier"/> on each attempt.
        /// </summary>
        Exponential,

        /// <summary>
        /// Exponential delay with AWS 'full jitter' (random between zero and the exponential value).
        /// </summary>
        ExponentialWithJitter,

        /// <summary>
        /// Decorrelated jitter: delay = min(maxDelay, random(baseDelay, previousDelay*3)).
        /// </summary>
        DecorrelatedJitter
    }

    /// <summary>
    /// Maximum number of retry attempts.
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Initial delay between retries.
    /// </summary>
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Backoff strategy for calculating delays.
    /// </summary>
    public BackoffStrategy Strategy { get; set; } = BackoffStrategy.Exponential;

    /// <summary>
    /// Maximum delay between retries.
    /// </summary>
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Multiplier for exponential/linear backoff.
    /// </summary>
    public double BackoffMultiplier { get; set; } = 2.0;

    /// <summary>
    /// Whether to apply jitter to exponential backoff strategies.
    /// Set to false for deterministic delays (useful in tests).
    /// </summary>
    public bool UseJitter { get; set; } = true;

    /// <summary>
    /// Random jitter factor applied to exponential backoff (0.0 = no jitter, 1.0 = full jitter).
    /// </summary>
    public double JitterFactor { get; set; } = 1.0;

    /// <summary>
    /// Whether to use decorrelated jitter backoff strategy instead of exponential backoff.
    /// When true, uses decorrelated jitter algorithm: delay = min(maxDelay, random(baseDelay, previousDelay*3)).
    /// </summary>
    public bool UseDecorrelatedJitter { get; set; }

    /// <summary>
    /// Exception types that trigger a retry. An empty list makes every exception retryable.
    /// </summary>
    public List<Type> RetryableExceptions { get; set; } = new();

    /// <summary>
    /// Total number of retry attempts executed.
    /// </summary>
    public long TotalRetryAttempts { get; private set; }

    /// <summary>
    /// Initializes a new retry policy.
    /// </summary>
    /// <param name="name">Optional policy name. Defaults to <c>RetryPolicy</c>.</param>
    public RetryPolicy(string? name = null) : base(name ?? nameof(RetryPolicy))
    {
        RetryableExceptions = new List<Type> { typeof(TimeoutException), typeof(HttpRequestException) };
    }

    /// <summary>
    /// Determines if an exception should trigger a retry.
    /// </summary>
    public bool IsRetryable(Exception exception)
    {
        if (exception is null)
            return false;

        if (RetryableExceptions.Count == 0)
            return true;

        return RetryableExceptions.Any(type => type.IsInstanceOfType(exception));
    }

    /// <summary>
    /// Calculates the delay before the next retry attempt.
    /// </summary>
    public TimeSpan CalculateDelay(int attemptNumber)
    {
        if (attemptNumber < 0 || attemptNumber >= MaxRetries)
            throw new ArgumentOutOfRangeException(nameof(attemptNumber));

        TimeSpan delay;

        switch (Strategy)
        {
            case BackoffStrategy.Fixed:
                delay = InitialDelay;
                break;

            case BackoffStrategy.Linear:
                delay = ToBoundedTimeSpan(InitialDelay.TotalMilliseconds * (attemptNumber + 1));
                break;

            case BackoffStrategy.Exponential:
                delay = ToBoundedTimeSpan(InitialDelay.TotalMilliseconds * Math.Pow(BackoffMultiplier, attemptNumber));
                if (UseJitter)
                {
                    delay = delay.WithJitter(JitterFactor);
                }
                break;

            case BackoffStrategy.ExponentialWithJitter:
                // AWS 'full jitter' algorithm: random between 0 and min(cap, base * 2^attempt)
                var exponentialBackoff = ToBoundedTimeSpan(InitialDelay.TotalMilliseconds * Math.Pow(BackoffMultiplier, attemptNumber));
                delay = exponentialBackoff.WithJitter(JitterFactor).Min(MaxDelay);
                break;

            case BackoffStrategy.DecorrelatedJitter:
                // Decorrelated jitter: delay = min(maxDelay, random(baseDelay, previousDelay*3))
                var previousDelayMs = attemptNumber == 0
                    ? InitialDelay.TotalMilliseconds
                    : InitialDelay.TotalMilliseconds * Math.Pow(BackoffMultiplier, attemptNumber - 1);
                var maxCandidateMs = previousDelayMs * 3;
                var randomMs = Random.Shared.NextDouble() * (maxCandidateMs - InitialDelay.TotalMilliseconds) + InitialDelay.TotalMilliseconds;
                delay = ToBoundedTimeSpan(randomMs);
                break;

            default:
                delay = InitialDelay;
                break;
        }

        // Ensure the delay never exceeds the configured maximum.
        delay = delay.Min(MaxDelay);
        return delay;
    }

    // Clamps the raw millisecond value to MaxDelay before building a TimeSpan, so large
    // exponential values do not overflow. NaN and +Infinity map to MaxDelay.
    private TimeSpan ToBoundedTimeSpan(double milliseconds)
    {
        if (double.IsNaN(milliseconds) || double.IsPositiveInfinity(milliseconds))
            return MaxDelay;

        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, MaxDelay.TotalMilliseconds));
    }

    /// <summary>
    /// Records a retry attempt.
    /// </summary>
    public void RecordRetryAttempt()
    {
        TotalRetryAttempts++;
        ModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Gets the next delay in milliseconds for the specified attempt.
    /// </summary>
    public long GetNextDelayMs(int attemptNumber)
    {
        var delay = CalculateDelay(attemptNumber);
        return (long)delay.TotalMilliseconds;
    }

    /// <summary>
    /// Validates retry configuration.
    /// </summary>
    public bool IsValidConfiguration(out string? error)
    {
        if (MaxRetries <= 0)
        {
            error = "MaxRetries must be greater than 0";
            return false;
        }

        if (InitialDelay <= TimeSpan.Zero)
        {
            error = "InitialDelay must be positive";
            return false;
        }

        if (MaxDelay < InitialDelay)
        {
            error = "MaxDelay must be greater than or equal to InitialDelay";
            return false;
        }

        if (BackoffMultiplier <= 0)
        {
            error = "BackoffMultiplier must be positive";
            return false;
        }

        if (MaxDelay > TimeSpan.FromHours(1))
        {
            error = "MaxDelay must not exceed 1 hour to prevent overflow and excessive delays";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Gets detailed retry policy snapshot.
    /// </summary>
    public override PolicySnapshot GetSnapshot()
    {
        var baseSnapshot = base.GetSnapshot();
        baseSnapshot.Metadata = new Dictionary<string, object>
        {
            { "MaxRetries", MaxRetries },
            { "BaseDelayMs", InitialDelay.TotalMilliseconds },
            { "Strategy", Strategy },
            { "TotalRetryAttempts", TotalRetryAttempts },
            { "BackoffMultiplier", BackoffMultiplier },
            { "JitterFactor", JitterFactor },
            { "InitialDelayHuman", InitialDelay.ToHumanString() },
            { "MaxDelayHuman", MaxDelay.ToHumanString() }
        };
        return baseSnapshot;
    }

    /// <summary>
    /// Returns a concise summary of the key retry configuration, e.g. <c>Retry(max=3, base=200ms, strategy=Exponential)</c>.
    /// </summary>
    public override string ToString() =>
        $"Retry(max={MaxRetries}, base={InitialDelay.TotalMilliseconds}ms, strategy={Strategy})";
}
