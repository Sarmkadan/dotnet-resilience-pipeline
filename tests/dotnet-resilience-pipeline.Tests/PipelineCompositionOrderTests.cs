#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Diagnostics;
using DotNetResiliencePipeline.Domain.Policies;
using DotNetResiliencePipeline.Exceptions;
using DotNetResiliencePipeline.Services;
using FluentAssertions;
using Xunit;

namespace DotNetResiliencePipeline.Tests;

/// <summary>
/// Locks down how <see cref="ResiliencyPipelineService"/> nests the bulkhead, timeout and retry stages
/// around the operation: the bulkhead slot wraps every attempt, the timeout budget covers the whole retry loop,
/// and the circuit breaker sees bulkhead rejections.
/// </summary>
public sealed class PipelineCompositionOrderTests
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Verifies that with both timeout and retry enabled, the timeout budget bounds the whole retry loop,
    /// so the call ends with <see cref="OperationTimeoutException"/> before the retry policy exhausts its attempts.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_TimeoutAndRetryEnabled_TimeoutBoundsWholeRetryLoop()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var timeout = new TimeoutPolicy("timeout") { Timeout = TimeSpan.FromMilliseconds(200) };
        var retry = new RetryPolicy("retry")
        {
            MaxRetries = 5,
            Strategy = RetryPolicy.BackoffStrategy.Fixed,
            InitialDelay = TimeSpan.FromMilliseconds(50),
        };
        var attempts = 0;

        async Task<int> SlowFailingOperation(CancellationToken ct)
        {
            attempts++;
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            throw new TimeoutException("Simulated slow dependency.");
        }

        // Act
        var stopwatch = Stopwatch.StartNew();
        Func<Task> act = () => service.ExecuteAsync<int>(SlowFailingOperation, retry: retry, timeout: timeout);
        await act.Should().ThrowAsync<OperationTimeoutException>();
        stopwatch.Stop();

        // Assert: 200ms budget. Five retries would need roughly 700ms, and the budget stops the loop at ~200ms.
        stopwatch.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(150));
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(600));
        attempts.Should().BeLessThan(retry.MaxRetries + 1);
    }

    /// <summary>
    /// Verifies that the bulkhead slot is held across every retry attempt and released after the final failure,
    /// so no slot leaks and the next call can acquire the bulkhead.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_RetryWithBulkhead_HoldsSlotAcrossAttemptsAndReleasesAfterFinalFailure()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var bulkhead = new BulkheadPolicy("bulkhead")
        {
            MaxParallelization = 1,
            MaxQueueLength = 1,
            MaxQueueWaitTimeout = TimeSpan.FromMilliseconds(200),
        };
        var retry = new RetryPolicy("retry")
        {
            MaxRetries = 2,
            Strategy = RetryPolicy.BackoffStrategy.Fixed,
            InitialDelay = TimeSpan.FromMilliseconds(20),
        };
        var activeDuringAttempts = new List<int>();

        async Task<int> FailingOperation(CancellationToken ct)
        {
            activeDuringAttempts.Add(bulkhead.ActiveExecutions);
            await Task.Yield();
            throw new TimeoutException("Simulated transient failure.");
        }

        // Act
        Func<Task> act = () => service.ExecuteAsync<int>(FailingOperation, retry: retry, bulkhead: bulkhead);
        await act.Should().ThrowAsync<MaxRetriesExceededException>();

        // Assert
        activeDuringAttempts.Should().HaveCount(retry.MaxRetries + 1);
        activeDuringAttempts.Should().OnlyContain(active => active == 1);
        bulkhead.ActiveExecutions.Should().Be(0);

        // A leaked slot would make this call queue and be rejected after MaxQueueWaitTimeout.
        var followUp = await service.ExecuteAsync<int>(_ => Task.FromResult(42), bulkhead: bulkhead);
        followUp.IsSuccess.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that a <see cref="BulkheadRejectedException"/> raised by a full bulkhead counts as a failure of the
    /// circuit breaker that wraps the bulkhead, and surfaces to the caller unchanged.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_BulkheadRejectsCall_CircuitBreakerRecordsFailure()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var bulkhead = new BulkheadPolicy("bulkhead")
        {
            MaxParallelization = 1,
            MaxQueueLength = 1,
            MaxQueueWaitTimeout = TimeSpan.FromMilliseconds(50),
        };
        var breaker = new CircuitBreakerPolicy("breaker")
        {
            FailureThreshold = 1,
            OpenDuration = TimeSpan.FromSeconds(30),
        };
        var holderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<int> HoldSlotOperation(CancellationToken ct)
        {
            holderStarted.SetResult();
            await releaseHolder.Task;
            return 1;
        }

        // Occupy the only slot so the next call is rejected by the bulkhead.
        var holder = service.ExecuteAsync<int>(HoldSlotOperation, circuitBreaker: breaker, bulkhead: bulkhead);
        await holderStarted.Task.WaitAsync(SignalTimeout);

        try
        {
            // Act
            Func<Task> rejected = () => service.ExecuteAsync<int>(
                _ => Task.FromResult(2),
                circuitBreaker: breaker,
                bulkhead: bulkhead);

            // Assert
            await rejected.Should().ThrowAsync<BulkheadRejectedException>();
            breaker.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Open);
            breaker.ConsecutiveFailures.Should().Be(1);
        }
        finally
        {
            releaseHolder.SetResult();
        }

        var holderResult = await holder;
        holderResult.IsSuccess.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that when the caller cancels during retry backoff, the cancellation is reported as an
    /// <see cref="OperationCanceledException"/> and is not wrapped in a <see cref="PipelineExecutionException"/>.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_CallerCancelsDuringRetryBackoff_CancellationIsNotWrapped()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var retry = new RetryPolicy("retry")
        {
            MaxRetries = 3,
            Strategy = RetryPolicy.BackoffStrategy.Fixed,
            InitialDelay = TimeSpan.FromSeconds(2),
        };
        var attempts = 0;

        async Task<int> FailingOperation(CancellationToken ct)
        {
            attempts++;
            await Task.Yield();
            throw new TimeoutException("Simulated transient failure.");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        // Act
        var stopwatch = Stopwatch.StartNew();
        var result = await service.ExecuteAsync<int>(FailingOperation, cancellationToken: cts.Token, retry: retry);
        stopwatch.Stop();

        // Assert: the backoff is interrupted at ~100ms, so the second attempt never runs.
        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeAssignableTo<OperationCanceledException>();
        result.Exception.Should().NotBeOfType<PipelineExecutionException>();
        attempts.Should().Be(1);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }
}
