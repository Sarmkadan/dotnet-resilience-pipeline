#nullable enable
using DotNetResiliencePipeline.Utilities;
using FluentAssertions;
using Xunit;

namespace DotNetResiliencePipeline.Tests.Utilities;

/// <summary>
/// Unit tests for <see cref="ThrottlingHelper"/>, <see cref="Throttle"/> and <see cref="ThrottlingExtensions"/>.
/// Timing-dependent tests use a 10 requests/second rate (100 ms per token) and wait 150 ms, leaving a margin for scheduler jitter.
/// </summary>
public sealed class ThrottlingHelperTests
{
    private const int HighRate = 10;
    private const int SlowRate = 1;
    private const int ConcurrentCallers = 100;
    private const int ConcurrentBurst = 10;
    private static readonly TimeSpan RefillWait = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan ShortRetryDelay = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// Tests that <see cref="Throttle.IsAllowed"/> allows exactly the burst size immediately and rejects the request after that.
    /// </summary>
    [Fact]
    public void IsAllowed_BurstSize_AllowsExactlyBurstThenRejects()
    {
        var throttle = new Throttle(SlowRate, 5);

        var results = Enumerable.Range(0, 6).Select(_ => throttle.IsAllowed()).ToList();

        results.Take(5).Should().AllBeEquivalentTo(true);
        results[5].Should().BeFalse();
    }

    /// <summary>
    /// Tests that <see cref="Throttle.IsAllowed"/> uses the rate as the burst size when no burst size is given.
    /// </summary>
    [Fact]
    public void IsAllowed_NoBurstSize_UsesRateAsBurst()
    {
        var throttle = new Throttle(3);

        var allowed = Enumerable.Range(0, 4).Count(_ => throttle.IsAllowed());

        allowed.Should().Be(3);
    }

    /// <summary>
    /// Tests that tokens refill over time so that one more request is allowed after roughly 1/rate seconds.
    /// </summary>
    [Fact]
    public async Task IsAllowed_AfterRefillInterval_AllowsOneMoreRequest()
    {
        var throttle = new Throttle(HighRate, 1);
        throttle.IsAllowed().Should().BeTrue();
        throttle.IsAllowed().Should().BeFalse();

        await Task.Delay(RefillWait);

        throttle.IsAllowed().Should().BeTrue();
    }

    /// <summary>
    /// Tests that a request with a cost greater than one consumes multiple tokens.
    /// </summary>
    [Fact]
    public void IsAllowed_CostGreaterThanOne_ConsumesMultipleTokens()
    {
        var throttle = new Throttle(SlowRate, 10);

        throttle.IsAllowed(4).Should().BeTrue();
        throttle.IsAllowed(4).Should().BeTrue();
        throttle.IsAllowed(4).Should().BeFalse();
        throttle.IsAllowed(2).Should().BeTrue();
    }

    /// <summary>
    /// Tests that a request whose cost exceeds the burst size is always rejected and does not consume tokens.
    /// </summary>
    [Fact]
    public void IsAllowed_CostExceedsBurst_RejectsWithoutConsumingTokens()
    {
        var throttle = new Throttle(SlowRate, 5);

        throttle.IsAllowed(6).Should().BeFalse();
        throttle.IsAllowed(5).Should().BeTrue();
    }

    /// <summary>
    /// Tests that <see cref="Throttle.IsAllowed"/> admits exactly the burst size when called from many threads at once.
    /// </summary>
    [Fact]
    public async Task IsAllowed_ConcurrentCallers_AllowsExactlyBurst()
    {
        var throttle = new Throttle(SlowRate, ConcurrentBurst);
        var allowed = 0;

        await Task.WhenAll(Enumerable.Range(0, ConcurrentCallers).Select(_ => Task.Run(() =>
        {
            if (throttle.IsAllowed())
                Interlocked.Increment(ref allowed);
        })));

        allowed.Should().Be(ConcurrentBurst);
        throttle.GetStatistics().TotalRequests.Should().Be(ConcurrentCallers);
    }

    /// <summary>
    /// Tests that <see cref="ThrottlingHelper.ShouldThrottle"/> on an unknown policy returns false and does not create a throttle.
    /// </summary>
    [Fact]
    public void ShouldThrottle_UnknownPolicy_ReturnsFalseAndDoesNotCreateThrottle()
    {
        var helper = new ThrottlingHelper();

        helper.ShouldThrottle("ghost").Should().BeFalse();

        helper.GetAllStatistics().Should().BeEmpty();
    }

    /// <summary>
    /// Tests that <see cref="ThrottlingHelper.ShouldThrottle"/> consumes tokens and reports throttling once the burst is used up.
    /// </summary>
    [Fact]
    public void ShouldThrottle_KnownPolicy_ThrottlesAfterBurst()
    {
        var helper = new ThrottlingHelper();
        helper.GetOrCreateThrottle("burst-svc", SlowRate, 2);

        helper.ShouldThrottle("burst-svc").Should().BeFalse();
        helper.ShouldThrottle("burst-svc").Should().BeFalse();
        helper.ShouldThrottle("burst-svc").Should().BeTrue();
    }

    /// <summary>
    /// Tests that when <see cref="ThrottlingHelper.MaxThrottles"/> is exceeded, the least recently used throttle is evicted.
    /// </summary>
    [Fact]
    public void GetOrCreateThrottle_OverMaxThrottles_EvictsLeastRecentlyUsed()
    {
        var helper = new ThrottlingHelper { MaxThrottles = 2 };
        helper.GetOrCreateThrottle("a", SlowRate);
        helper.GetOrCreateThrottle("b", SlowRate);
        helper.GetOrCreateThrottle("a", SlowRate);

        helper.GetOrCreateThrottle("c", SlowRate);

        helper.GetAllStatistics().Keys.Should().BeEquivalentTo(new[] { "a", "c" });
    }

    /// <summary>
    /// Tests that <see cref="ThrottlingHelper.CleanupExpired"/> returns zero and keeps entries, because throttles do not track expiry.
    /// </summary>
    [Fact]
    public void CleanupExpired_NoExpiryTracking_ReturnsZeroAndKeepsEntries()
    {
        var helper = new ThrottlingHelper();
        helper.GetOrCreateThrottle("keep-a", SlowRate);
        helper.GetOrCreateThrottle("keep-b", SlowRate);

        helper.CleanupExpired().Should().Be(0);

        helper.GetAllStatistics().Should().HaveCount(2);
    }

    /// <summary>
    /// Tests that <see cref="ThrottlingHelper.GetStatistics"/> reports counts, the throttle rate as a percentage and the policy name.
    /// </summary>
    [Fact]
    public void GetStatistics_KnownPolicy_ReportsCountsAndThrottleRate()
    {
        var helper = new ThrottlingHelper();
        helper.GetOrCreateThrottle("stats-svc", SlowRate, 2);
        helper.ShouldThrottle("stats-svc");
        helper.ShouldThrottle("stats-svc");
        helper.ShouldThrottle("stats-svc");

        var stats = helper.GetStatistics("stats-svc");

        stats.PolicyName.Should().Be("stats-svc");
        stats.TotalRequests.Should().Be(3);
        stats.AllowedRequests.Should().Be(2);
        stats.ThrottledRequests.Should().Be(1);
        stats.ThrottleRate.Should().BeApproximately(33.33, 0.01);
        stats.MaxRate.Should().Be(SlowRate);
        stats.BurstCapacity.Should().Be(2);
    }

    /// <summary>
    /// Tests that <see cref="ThrottlingHelper.GetStatistics"/> returns a zero throttle rate for an unknown policy.
    /// </summary>
    [Fact]
    public void GetStatistics_UnknownPolicy_ReturnsZeroThrottleRate()
    {
        var helper = new ThrottlingHelper();

        var stats = helper.GetStatistics("ghost");

        stats.PolicyName.Should().Be("ghost");
        stats.TotalRequests.Should().Be(0);
        stats.ThrottleRate.Should().Be(0);
    }

    /// <summary>
    /// Tests that <see cref="ThrottlingHelper.GetAllStatistics"/> reports per-policy counts keyed by policy name.
    /// </summary>
    [Fact]
    public void GetAllStatistics_MultiplePolicies_ReportsCountsPerPolicy()
    {
        var helper = new ThrottlingHelper();
        helper.GetOrCreateThrottle("svc-a", SlowRate, 1);
        helper.GetOrCreateThrottle("svc-b", SlowRate, 3);
        helper.ShouldThrottle("svc-a");
        helper.ShouldThrottle("svc-a");
        helper.ShouldThrottle("svc-b");

        var all = helper.GetAllStatistics();

        all["svc-a"].PolicyName.Should().Be("svc-a");
        all["svc-a"].TotalRequests.Should().Be(2);
        all["svc-a"].ThrottledRequests.Should().Be(1);
        all["svc-a"].ThrottleRate.Should().BeApproximately(50.0, 0.01);
        all["svc-b"].PolicyName.Should().Be("svc-b");
        all["svc-b"].TotalRequests.Should().Be(1);
        all["svc-b"].ThrottledRequests.Should().Be(0);
        all["svc-b"].ThrottleRate.Should().Be(0);
    }

    /// <summary>
    /// Tests that the generic <see cref="ThrottlingExtensions.ExecuteWithThrottlingAsync{T}"/> runs the operation for an unknown policy.
    /// </summary>
    [Fact]
    public async Task ExecuteWithThrottlingAsync_Generic_UnknownPolicy_RunsOperation()
    {
        var helper = new ThrottlingHelper();

        var result = await helper.ExecuteWithThrottlingAsync("none", () => Task.FromResult(42));

        result.Should().Be(42);
    }

    /// <summary>
    /// Tests that the generic <see cref="ThrottlingExtensions.ExecuteWithThrottlingAsync{T}"/> waits for a refill and then runs the operation.
    /// </summary>
    [Fact]
    public async Task ExecuteWithThrottlingAsync_Generic_Throttled_WaitsForRefillAndRunsOperation()
    {
        var helper = new ThrottlingHelper();
        var throttle = helper.GetOrCreateThrottle("wait-svc", HighRate, 1);
        throttle.IsAllowed().Should().BeTrue();

        var result = await helper.ExecuteWithThrottlingAsync(
            "wait-svc",
            () => Task.FromResult("ok"),
            RefillWait);

        result.Should().Be("ok");
    }

    /// <summary>
    /// Tests that the generic <see cref="ThrottlingExtensions.ExecuteWithThrottlingAsync{T}"/> throws after three throttled attempts without running the operation.
    /// </summary>
    [Fact]
    public async Task ExecuteWithThrottlingAsync_Generic_StillThrottled_ThrowsWithoutRunningOperation()
    {
        var helper = new ThrottlingHelper();
        helper.GetOrCreateThrottle("full-svc", SlowRate, 1).IsAllowed().Should().BeTrue();
        var invoked = false;

        var act = () => helper.ExecuteWithThrottlingAsync("full-svc", () =>
        {
            invoked = true;
            return Task.FromResult(0);
        }, ShortRetryDelay);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Request throttled after 3 attempts for policy: full-svc");
        invoked.Should().BeFalse();
    }

    /// <summary>
    /// Tests that the non-generic <see cref="ThrottlingExtensions.ExecuteWithThrottlingAsync(ThrottlingHelper, string, Func{Task}, TimeSpan?)"/> waits for a refill and then runs the operation.
    /// </summary>
    [Fact]
    public async Task ExecuteWithThrottlingAsync_Action_Throttled_WaitsForRefillAndRunsOperation()
    {
        var helper = new ThrottlingHelper();
        helper.GetOrCreateThrottle("action-svc", HighRate, 1).IsAllowed().Should().BeTrue();
        var invocations = 0;

        await helper.ExecuteWithThrottlingAsync(
            "action-svc",
            () =>
            {
                invocations++;
                return Task.CompletedTask;
            },
            RefillWait);

        invocations.Should().Be(1);
    }

    /// <summary>
    /// Tests that the non-generic <see cref="ThrottlingExtensions.ExecuteWithThrottlingAsync(ThrottlingHelper, string, Func{Task}, TimeSpan?)"/> throws after three throttled attempts without running the operation.
    /// </summary>
    [Fact]
    public async Task ExecuteWithThrottlingAsync_Action_StillThrottled_ThrowsWithoutRunningOperation()
    {
        var helper = new ThrottlingHelper();
        helper.GetOrCreateThrottle("action-full", SlowRate, 1).IsAllowed().Should().BeTrue();
        var invocations = 0;

        var act = () => helper.ExecuteWithThrottlingAsync(
            "action-full",
            () =>
            {
                invocations++;
                return Task.CompletedTask;
            },
            ShortRetryDelay);

        await act.Should().ThrowAsync<InvalidOperationException>();
        invocations.Should().Be(0);
    }
}
