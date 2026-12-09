using System;
using System.Collections.Generic;
using DotNetResiliencePipeline.Domain.Policies;
using FluentAssertions;
using Xunit;

namespace DotNetResiliencePipeline.Tests;

public class AdaptiveTimeoutPolicyTests
{
    [Fact]
    public void Constructor_SetsDefaults_Correctly()
    {
        // Arrange & Act
        var policy = new AdaptiveTimeoutPolicy("test");

        // Assert
        policy.InitialTimeout.Should().Be(TimeSpan.FromSeconds(10));
        policy.MinTimeout.Should().Be(TimeSpan.FromMilliseconds(200));
        policy.MaxTimeout.Should().Be(TimeSpan.FromSeconds(60));
        policy.CurrentTimeout.Should().Be(policy.InitialTimeout);
        policy.TargetPercentile.Should().Be(95.0);
        policy.HeadroomFactor.Should().Be(1.2);
        policy.WindowSize.Should().Be(100);
        policy.MinSampleSize.Should().Be(10);
        policy.AdjustmentInterval.Should().Be(TimeSpan.FromSeconds(30));
        policy.TotalAdjustments.Should().Be(0);
    }

    [Fact]
    public void IsValidConfiguration_ReturnsTrue_ForDefaultValues()
    {
        // Arrange
        var policy = new AdaptiveTimeoutPolicy("test");

        // Act
        var isValid = policy.IsValidConfiguration(out var error);

        // Assert
        isValid.Should().BeTrue();
        error.Should().BeNull();
    }

    [Fact]
    public void RecordExecutionTime_Negative_ThrowsArgumentException()
    {
        // Arrange
        var policy = new AdaptiveTimeoutPolicy("test");

        // Act
        Action act = () => policy.RecordExecutionTime(-1);

        // Assert
        act.Should().Throw<ArgumentException>()
        .WithMessage("*Execution time cannot be negative*");
    }

    [Fact]
    public void RecordExecutionTime_WithExtremeValues_ClampsToConfiguredBounds()
    {
        // Arrange: configure policy with tight bounds
        var policy = new AdaptiveTimeoutPolicy("extreme-test")
        {
            InitialTimeout = TimeSpan.FromSeconds(1),
            MinTimeout = TimeSpan.FromSeconds(1),
            MaxTimeout = TimeSpan.FromSeconds(5),
            TargetPercentile = 95.0,
            HeadroomFactor = 1.0,
            WindowSize = 10,
            MinSampleSize = 1,
            AdjustmentInterval = TimeSpan.Zero
        };

        // Act & Assert: negative execution times are invalid
        Action act1 = () => policy.RecordExecutionTime(-1000);
        act1.Should().Throw<ArgumentException>();

        // An extreme but valid value is accepted and clamped to MaxTimeout instead of rejected
        policy.RecordExecutionTime((long)TimeSpan.FromHours(1).TotalMilliseconds);
        policy.CurrentTimeout.Should().Be(TimeSpan.FromSeconds(5));

        // Act: Provide values that are within bounds but would produce extreme percentiles
        // Fill window with values that would calculate to 1000 seconds if not clamped
        for (int i = 0; i < 10; i++)
        {
            policy.RecordExecutionTime(1000); // 1 second
        }

        // Assert: CurrentTimeout should remain at InitialTimeout since all values are clamped to MaxTimeout
        policy.CurrentTimeout.Should().Be(TimeSpan.FromSeconds(1));

        // Act: Now test with values that would push timeout up but get clamped
        policy.RecordExecutionTime(6000); // 6 seconds, would be 6000ms * 1.0 = 6000ms
        policy.CurrentTimeout.Should().Be(TimeSpan.FromSeconds(5)); // Clamped to MaxTimeout
    }

    [Fact]
    public void RecordExecutionTime_AdaptTimeout_UpdatesCurrentTimeout()
    {
        // Arrange: configure policy to adapt on every call
        var policy = new AdaptiveTimeoutPolicy("test")
        {
            InitialTimeout = TimeSpan.FromSeconds(1),
            MinTimeout = TimeSpan.FromMilliseconds(100),
            MaxTimeout = TimeSpan.FromSeconds(5),
            TargetPercentile = 50.0, // median
            HeadroomFactor = 1.0,
            WindowSize = 5,
            MinSampleSize = 1,
            AdjustmentInterval = TimeSpan.Zero // no waiting
        };

        // Act: first execution time 200 ms
        policy.RecordExecutionTime(200);
        // After first sample, median = 200 ms, so CurrentTimeout should become 200 ms
        policy.CurrentTimeout.Should().Be(TimeSpan.FromMilliseconds(200));

        // Act: second execution time 400 ms (window now 200,400)
        policy.RecordExecutionTime(400);
        // Nearest-rank median of [200,400] = ceil(2*0.5)-1 = index 0 -> 200 ms
        policy.CurrentTimeout.Should().Be(TimeSpan.FromMilliseconds(200));

        // Act: third execution time 600 ms (window [200,400,600])
        policy.RecordExecutionTime(600);
        // Nearest-rank median of [200,400,600] = index 1 -> 400 ms
        policy.CurrentTimeout.Should().Be(TimeSpan.FromMilliseconds(400));
    }

    [Fact]
    public void RecordTimeout_IncrementsTimeoutCount_AndUpdatesStatistics()
    {
        // Arrange
        var policy = new AdaptiveTimeoutPolicy("test")
        {
            MinSampleSize = 1,
            AdjustmentInterval = TimeSpan.Zero,
            TargetPercentile = 50.0,
            HeadroomFactor = 1.0
        };

        // Act
        policy.RecordTimeout(1234); // first timeout
        policy.RecordTimeout(5678); // second timeout

        // Assert
        policy.TimeoutCount.Should().Be(2);
        policy.GetTimeoutPercentage().Should().BeGreaterThan(0);
    }

    [Fact]
    public void ResetStatistics_RevertsToInitialState()
    {
        // Arrange
        var policy = new AdaptiveTimeoutPolicy("test")
        {
            InitialTimeout = TimeSpan.FromSeconds(2),
            MinSampleSize = 1,
            AdjustmentInterval = TimeSpan.Zero,
            TargetPercentile = 50.0,
            HeadroomFactor = 1.0
        };

        // cause some state changes
        policy.RecordExecutionTime(300);
        policy.RecordTimeout(500);
        policy.CurrentTimeout.Should().NotBe(policy.InitialTimeout);
        policy.TotalAdjustments.Should().BeGreaterThan(0);
        policy.TimeoutCount.Should().Be(1);

        // Act
        policy.ResetStatistics();

        // Assert
        policy.CurrentTimeout.Should().Be(policy.InitialTimeout);
        policy.TotalAdjustments.Should().Be(0);
        policy.TimeoutCount.Should().Be(0);
        policy.GetTimeoutPercentage().Should().Be(0);
    }

    [Fact]
    public void IsValidConfiguration_ReturnsFalse_WhenSettingsAreInconsistent()
    {
        // Arrange
        var policy = new AdaptiveTimeoutPolicy("test")
        {
            MinTimeout = TimeSpan.FromSeconds(10),
            MaxTimeout = TimeSpan.FromSeconds(5) // Min > Max
        };

        // Act
        var isValid = policy.IsValidConfiguration(out var error);

        // Assert
        isValid.Should().BeFalse();
        error.Should().Contain("MinTimeout cannot exceed MaxTimeout");
    }

    /// <summary>
    /// Tests that with a stable stream of fast responses, the computed timeout converges downward
    /// toward a value proportional to observed latency rather than staying pinned at the initial default.
    /// </summary>
    [Fact]
    public void Timeout_ConvergesDownward_WithStableFastResponses()
    {
        // Arrange: policy with high initial timeout, fast adaptation
        var policy = new AdaptiveTimeoutPolicy("converge-down")
        {
            InitialTimeout = TimeSpan.FromSeconds(10),
            MinTimeout = TimeSpan.FromMilliseconds(50),
            MaxTimeout = TimeSpan.FromSeconds(30),
            TargetPercentile = 95.0,
            HeadroomFactor = 1.2,
            WindowSize = 20,
            MinSampleSize = 5,
            AdjustmentInterval = TimeSpan.Zero // immediate adaptation
        };

        // Act: record a stable stream of fast responses (~100ms)
        var fastTimes = new long[] { 95, 100, 105, 98, 102, 100, 99, 101, 100, 98 };
        foreach (var time in fastTimes)
        {
            policy.RecordExecutionTime(time);
        }

        // Assert: timeout should have converged downward from 10s toward ~120ms (P95 * 1.2)
        policy.CurrentTimeout.Should().BeLessThan(policy.InitialTimeout);
        policy.CurrentTimeout.Should().BeGreaterThanOrEqualTo(policy.MinTimeout);
        // P95 of [95,98,98,99,100,100,100,101,102,105] = index ceil(10*0.95)-1 = 9 -> 105ms
        // With 1.2 headroom = 126ms
        policy.CurrentTimeout.TotalMilliseconds.Should().BeApproximately(126, 5);
    }

    /// <summary>
    /// Tests that a single latency spike does not immediately blow out the timeout to an extreme value,
    /// verifying smoothing/averaging behavior rather than reacting to one outlier.
    /// </summary>
    [Fact]
    public void Timeout_DoesNotSpike_FromSingleLatencyOutlier()
    {
        // Arrange: policy with stable baseline, then one spike
        var policy = new AdaptiveTimeoutPolicy("spike-resistance")
        {
            InitialTimeout = TimeSpan.FromMilliseconds(200),
            MinTimeout = TimeSpan.FromMilliseconds(50),
            MaxTimeout = TimeSpan.FromSeconds(10),
            TargetPercentile = 95.0,
            HeadroomFactor = 1.2,
            WindowSize = 20,
            MinSampleSize = 5,
            AdjustmentInterval = TimeSpan.Zero
        };

        // Act: establish stable baseline (~100ms)
        var baselineTimes = new long[] { 95, 100, 105, 98, 102, 100, 99, 101, 100, 98 };
        foreach (var time in baselineTimes)
        {
            policy.RecordExecutionTime(time);
        }

        var baselineTimeout = policy.CurrentTimeout;

        // Act: inject a single massive spike (5 seconds)
        policy.RecordExecutionTime(5000);

        // Assert: timeout should NOT jump to extreme value; it should be bounded by the percentile calculation
        // With 11 samples, P95 index = ceil(11*0.95)-1 = 10 -> the spike (5000ms)
        // But with HeadroomFactor 1.2 = 6000ms, clamped to MaxTimeout (10s)
        // However, the key test is that it doesn't immediately blow out - let's verify it's not at MaxTimeout
        // Actually with 11 samples and P95, the spike IS at index 10, so it would affect P95
        // Let's use a larger window where one spike doesn't reach P95
        policy.CurrentTimeout.Should().BeLessThanOrEqualTo(policy.MaxTimeout);

        // Better test: use window size where one spike doesn't reach P95
        var policy2 = new AdaptiveTimeoutPolicy("spike-resistance-2")
        {
            InitialTimeout = TimeSpan.FromMilliseconds(200),
            MinTimeout = TimeSpan.FromMilliseconds(50),
            MaxTimeout = TimeSpan.FromSeconds(10),
            TargetPercentile = 95.0,
            HeadroomFactor = 1.2,
            WindowSize = 100,
            MinSampleSize = 10,
            AdjustmentInterval = TimeSpan.Zero
        };

        // Fill with 20 stable samples
        for (int i = 0; i < 20; i++)
        {
            policy2.RecordExecutionTime(100);
        }
        var stableTimeout = policy2.CurrentTimeout;

        // Add ONE spike
        policy2.RecordExecutionTime(5000);

        // With 21 samples, P95 index = ceil(21*0.95)-1 = 19 -> still a 100ms sample (not the spike at index 20)
        // So timeout should remain stable
        policy2.CurrentTimeout.Should().Be(stableTimeout);
    }

    /// <summary>
    /// Tests that after a timeout event actually occurs, the next computed timeout does not shrink further,
    /// verifying it doesn't create a downward spiral where timeouts cause more timeouts.
    /// </summary>
    [Fact]
    public void Timeout_DoesNotShrink_AfterTimeoutEvent()
    {
        // Arrange: policy that has adapted to a reasonable timeout
        var policy = new AdaptiveTimeoutPolicy("no-downward-spiral")
        {
            InitialTimeout = TimeSpan.FromSeconds(2),
            MinTimeout = TimeSpan.FromMilliseconds(100),
            MaxTimeout = TimeSpan.FromSeconds(10),
            TargetPercentile = 95.0,
            HeadroomFactor = 1.5,
            WindowSize = 20,
            MinSampleSize = 5,
            AdjustmentInterval = TimeSpan.Zero
        };

        // Act: establish baseline with moderate latency (~500ms)
        var baselineTimes = new long[] { 480, 500, 520, 490, 510, 500, 495, 505, 500, 498 };
        foreach (var time in baselineTimes)
        {
            policy.RecordExecutionTime(time);
        }

        var preTimeoutValue = policy.CurrentTimeout;
        preTimeoutValue.Should().BeGreaterThan(policy.MinTimeout);

        // Act: record a timeout event (operation took longer than timeout)
        // The timeout event includes the elapsed time in the window
        policy.RecordTimeout(1500); // This is > current timeout, so it's a real timeout

        // Assert: timeout should NOT shrink after a timeout event
        // It should either stay the same or grow (to accommodate the slow operation)
        policy.CurrentTimeout.Should().BeGreaterThanOrEqualTo(preTimeoutValue);
        policy.TimeoutCount.Should().Be(1);
    }

    /// <summary>
    /// Tests that behavior with zero prior samples (first call) falls back to a documented default
    /// rather than throwing or computing NaN/zero.
    /// </summary>
    [Fact]
    public void CurrentTimeout_ReturnsInitialTimeout_WithZeroSamples()
    {
        // Arrange
        var policy = new AdaptiveTimeoutPolicy("zero-samples")
        {
            InitialTimeout = TimeSpan.FromSeconds(10),
            MinTimeout = TimeSpan.FromMilliseconds(200),
            MaxTimeout = TimeSpan.FromSeconds(60)
        };

        // Act & Assert: with zero samples, CurrentTimeout equals InitialTimeout (documented default)
        policy.CurrentTimeout.Should().Be(policy.InitialTimeout);
        policy.CurrentTimeout.Should().Be(TimeSpan.FromSeconds(10));

        // Also verify GetPercentileExecutionTime returns 0 (not NaN) for empty window
        policy.GetPercentileExecutionTime(95).Should().Be(0);
        policy.GetPercentileExecutionTime(50).Should().Be(0);
        policy.GetPercentileExecutionTime(99).Should().Be(0);

        // Verify GetTimeoutPercentage returns 0 (not NaN) for zero executions
        policy.GetTimeoutPercentage().Should().Be(0);
    }

    /// <summary>
    /// Tests that the adaptation algorithm respects the AdjustmentInterval - after the first
    /// adaptation, subsequent adaptations are rate-limited by the interval.
    /// </summary>
    [Fact]
    public void TryAdaptTimeout_RespectsAdjustmentInterval_AfterFirstAdaptation()
    {
        // Arrange: policy with 1-second adjustment interval
        var policy = new AdaptiveTimeoutPolicy("interval-test")
        {
            InitialTimeout = TimeSpan.FromSeconds(5),
            MinTimeout = TimeSpan.FromMilliseconds(100),
            MaxTimeout = TimeSpan.FromSeconds(10),
            TargetPercentile = 50.0,
            HeadroomFactor = 1.0,
            WindowSize = 10,
            MinSampleSize = 3,
            AdjustmentInterval = TimeSpan.FromSeconds(1)
        };

        // Act: record first batch of samples - this triggers first adaptation immediately
        // (because LastAdjustmentAt starts at DateTime.MinValue)
        policy.RecordExecutionTime(100);
        policy.RecordExecutionTime(200);
        policy.RecordExecutionTime(300);

        // Assert: first adaptation happens immediately
        policy.CurrentTimeout.Should().Be(TimeSpan.FromMilliseconds(200)); // median of [100,200,300]
        policy.TotalAdjustments.Should().Be(1);

        // Act: record more samples rapidly (within the 1-second interval)
        policy.RecordExecutionTime(400);
        policy.RecordExecutionTime(500);

        // Assert: timeout should NOT have adapted again (interval not elapsed)
        policy.CurrentTimeout.Should().Be(TimeSpan.FromMilliseconds(200));
        policy.TotalAdjustments.Should().Be(1);

        // Note: We can't easily test the post-interval behavior without time manipulation
        // The internal TryAdaptTimeout is private and uses DateTime.UtcNow
    }

    /// <summary>
    /// Tests that the sliding window correctly evicts old samples when WindowSize is exceeded.
    /// </summary>
    [Fact]
    public void SlidingWindow_EvictsOldSamples_WhenWindowSizeExceeded()
    {
        // Arrange: small window size
        var policy = new AdaptiveTimeoutPolicy("window-eviction")
        {
            InitialTimeout = TimeSpan.FromSeconds(1),
            MinTimeout = TimeSpan.FromMilliseconds(50),
            MaxTimeout = TimeSpan.FromSeconds(5),
            TargetPercentile = 50.0,
            HeadroomFactor = 1.0,
            WindowSize = 5,
            MinSampleSize = 3,
            AdjustmentInterval = TimeSpan.Zero
        };

        // Act: add 7 samples (window size is 5)
        var times = new long[] { 100, 200, 300, 400, 500, 600, 700 };
        foreach (var time in times)
        {
            policy.RecordExecutionTime(time);
        }

        // Assert: window should contain only the last 5 samples [300, 400, 500, 600, 700]
        // Median (P50) of [300,400,500,600,700] = index ceil(5*0.5)-1 = 2 -> 500
        policy.CurrentTimeout.Should().Be(TimeSpan.FromMilliseconds(500));

        // Verify window count via snapshot
        var snapshot = policy.GetSnapshot();
        snapshot.Metadata.Should().NotBeNull();
        snapshot.Metadata!["WindowSampleCount"].Should().Be(5);
    }

    /// <summary>
    /// Tests that RecordTimeout correctly increments both TimeoutCount and adds to the window.
    /// </summary>
    [Fact]
    public void RecordTimeout_IncrementsTimeoutCount_AndAddsToWindow()
    {
        // Arrange
        var policy = new AdaptiveTimeoutPolicy("timeout-recording")
        {
            InitialTimeout = TimeSpan.FromMilliseconds(200),
            MinTimeout = TimeSpan.FromMilliseconds(50),
            MaxTimeout = TimeSpan.FromSeconds(5),
            TargetPercentile = 50.0,
            HeadroomFactor = 1.0,
            WindowSize = 10,
            MinSampleSize = 2,
            AdjustmentInterval = TimeSpan.Zero
        };

        // Act: record a successful execution
        policy.RecordExecutionTime(100);
        policy.RecordSuccess();

        // Act: record a timeout
        policy.RecordTimeout(500);

        // Assert
        policy.TimeoutCount.Should().Be(1);
        policy.TotalExecutions.Should().Be(2); // 1 success + 1 timeout
        policy.FailedExecutions.Should().Be(1);
        policy.GetTimeoutPercentage().Should().Be(50.0); // 1 timeout out of 2 executions

        // Verify the timeout elapsed time (500ms) was added to the window
        // Window now has [100, 500], median = index ceil(2*0.5)-1 = 0 -> 100
        policy.CurrentTimeout.Should().Be(TimeSpan.FromMilliseconds(100));
    }
}
