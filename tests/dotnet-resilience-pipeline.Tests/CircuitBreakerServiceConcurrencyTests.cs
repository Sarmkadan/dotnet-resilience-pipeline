#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DotNetResiliencePipeline.Domain.Policies;
using DotNetResiliencePipeline.Exceptions;
using DotNetResiliencePipeline.Services;
using FluentAssertions;
using Xunit;

/// <summary>
/// Concurrency and half-open probe tests for <see cref="CircuitBreakerService"/>.
/// </summary>
public sealed class CircuitBreakerServiceConcurrencyTests
{
    /// <summary>
    /// A call rejected while the circuit is Open (before OpenDuration) must not prevent a later call
    /// from probing once OpenDuration has elapsed.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_EarlyCallRejectedWhileOpen_DoesNotBlockLaterProbeAfterOpenDuration()
    {
        // Arrange
        var policy = new CircuitBreakerPolicy("cb-early-reject")
        {
            FailureThreshold = 1,
            OpenDuration = TimeSpan.FromMilliseconds(200)
        };
        policy.RecordFailure();
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Open);

        var service = new CircuitBreakerService();
        var invocations = 0;
        Func<CancellationToken, Task<int>> operation = _ =>
        {
            Interlocked.Increment(ref invocations);
            return Task.FromResult(42);
        };

        // Act & Assert: the early call is rejected without running the operation
        Func<Task> earlyCall = () => service.ExecuteAsync(policy, operation);
        await earlyCall.Should().ThrowAsync<CircuitBreakerOpenException>();
        invocations.Should().Be(0);

        // Act: wait for OpenDuration to elapse, then a later call must be admitted as a probe
        await WaitUntilOpenDurationElapsedAsync(policy);
        var result = await service.ExecuteAsync(policy, operation);

        // Assert
        result.Should().Be(42);
        invocations.Should().Be(1);
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.HalfOpen);
    }

    /// <summary>
    /// With a single probe slot and 20 concurrent callers after OpenDuration, exactly one operation runs
    /// and every other caller is rejected with <see cref="CircuitBreakerOpenException"/>.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_TwentyConcurrentCallersAfterOpenDuration_OnlyOneProbeRuns()
    {
        // Arrange
        const int callers = 20;
        var policy = new CircuitBreakerPolicy("cb-probe-herd")
        {
            FailureThreshold = 1,
            OpenDuration = TimeSpan.FromMilliseconds(100)
        };
        policy.RecordFailure();
        await WaitUntilOpenDurationElapsedAsync(policy);

        var service = new CircuitBreakerService(halfOpenMaxProbes: 1);
        var probeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allOthersRejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probesRun = 0;
        var rejected = 0;

        Func<CancellationToken, Task<int>> probe = async ct =>
        {
            Interlocked.Increment(ref probesRun);
            await probeGate.Task.ConfigureAwait(false);
            return 1;
        };

        async Task<bool> CallAsync()
        {
            await startGate.Task.ConfigureAwait(false);
            try
            {
                await service.ExecuteAsync(policy, probe).ConfigureAwait(false);
                return true;
            }
            catch (CircuitBreakerOpenException)
            {
                if (Interlocked.Increment(ref rejected) == callers - 1)
                {
                    allOthersRejected.TrySetResult();
                }

                return false;
            }
        }

        var callerTasks = Enumerable.Range(0, callers)
            .Select(_ => Task.Run(CallAsync))
            .ToArray();

        // Act: release all callers at once; hold the single probe open until the others are rejected
        startGate.SetResult();
        await allOthersRejected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        probeGate.SetResult();

        var outcomes = await Task.WhenAll(callerTasks);

        // Assert
        probesRun.Should().Be(1);
        rejected.Should().Be(callers - 1);
        outcomes.Count(admitted => admitted).Should().Be(1);
    }

    /// <summary>
    /// A caller cancelled while its half-open probe is running is not recorded as a failure, does not
    /// re-open the circuit, and releases its probe slot for the next caller.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_CallerCancelledDuringProbe_IsNotAFailureAndFreesProbeSlot()
    {
        // Arrange
        var policy = CreateHalfOpenPolicy("cb-probe-cancel");
        var service = new CircuitBreakerService(halfOpenMaxProbes: 1);
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failuresBefore = policy.ConsecutiveFailures;
        var tripsBefore = policy.CircuitBreakerTrips;

        Func<CancellationToken, Task<int>> blockingProbe = async ct =>
        {
            probeStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return 0;
        };

        using var cts = new CancellationTokenSource();
        var probe = service.ExecuteAsync(policy, blockingProbe, cts.Token);
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        cts.Cancel();
        Func<Task> cancelledCall = async () => await probe;

        // Assert: cancellation surfaces to the caller and is not counted by the breaker
        await cancelledCall.Should().ThrowAsync<OperationCanceledException>();
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.HalfOpen);
        policy.ConsecutiveFailures.Should().Be(failuresBefore);
        policy.CircuitBreakerTrips.Should().Be(tripsBefore);

        // The probe slot was freed, so the next caller is admitted (limit is 1)
        var result = await service.ExecuteAsync(policy, _ => Task.FromResult(7));
        result.Should().Be(7);
    }

    /// <summary>
    /// A failing half-open probe re-opens the circuit and increments <see cref="CircuitBreakerPolicy.CircuitBreakerTrips"/>.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ProbeFails_ReopensCircuitAndIncrementsTrips()
    {
        // Arrange
        var policy = CreateHalfOpenPolicy("cb-probe-fail");
        var service = new CircuitBreakerService();
        var tripsBefore = policy.CircuitBreakerTrips;

        // Act
        Func<Task> failingCall = () => service.ExecuteAsync<int>(
            policy,
            _ => Task.FromException<int>(new InvalidOperationException("probe failed")));

        // Assert
        await failingCall.Should().ThrowAsync<InvalidOperationException>().WithMessage("probe failed");
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Open);
        policy.CircuitBreakerTrips.Should().Be(tripsBefore + 1);
    }

    /// <summary>
    /// Creates a policy that has tripped once and moved to HalfOpen (OpenDuration is zero).
    /// </summary>
    private static CircuitBreakerPolicy CreateHalfOpenPolicy(string name)
    {
        var policy = new CircuitBreakerPolicy(name)
        {
            FailureThreshold = 1,
            OpenDuration = TimeSpan.Zero
        };
        policy.RecordFailure();
        policy.AttemptReset();
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.HalfOpen);
        return policy;
    }

    /// <summary>
    /// Polls the policy's remaining open time until it reaches zero (bounded by a 10 second deadline).
    /// </summary>
    private static async Task WaitUntilOpenDurationElapsedAsync(CircuitBreakerPolicy policy)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (policy.TimeUntilHalfOpen is { } remaining && remaining > TimeSpan.Zero)
        {
            await Task.Delay(5, deadline.Token).ConfigureAwait(false);
        }
    }
}
