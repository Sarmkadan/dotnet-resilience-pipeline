#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetResiliencePipeline.Domain.Policies;
using DotNetResiliencePipeline.Exceptions;
using DotNetResiliencePipeline.Services;
using FluentAssertions;
using Xunit;

namespace DotNetResiliencePipeline.Tests;

/// <summary>
/// Provides unit tests for the <see cref="ResiliencyPipelineService"/> class.
/// </summary>
public sealed class ResiliencyPipelineServiceTests
{
    /// <summary>
    /// Verifies that registering a policy adds it to the pipeline.
    /// </summary>
    [Fact]
    public void RegisterPolicy_ShouldAddPolicyToPipeline()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var policy = new RetryPolicy("test-retry");

        // Act
        service.RegisterPolicy(policy);

        // Assert
        service.GetAllPolicies().Should().ContainSingle(p => p.Id == policy.Id);
    }

    /// <summary>
    /// Verifies that executing an asynchronous operation returns a successful result when the operation succeeds.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_ShouldReturnSuccess_WhenOperationSucceeds()
    {
        // Arrange
        var service = new ResiliencyPipelineService();

        // Act
        var result = await service.ExecuteAsync(async _ => await Task.FromResult("success"));

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().Be("success");
    }

    /// <summary>
    /// Verifies that executing asynchronous operations tracks execution statistics.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_ShouldTrackExecutionStats()
    {
        // Arrange
        var service = new ResiliencyPipelineService();

        // Act
        await service.ExecuteAsync(async _ => await Task.FromResult(1));
        await service.ExecuteAsync(async _ => throw new InvalidOperationException("failed"));

        // Assert
        var stats = service.GetStats();
        stats.TotalExecutions.Should().Be(2);
        stats.SuccessfulExecutions.Should().Be(1);
        stats.FailedExecutions.Should().Be(1);
    }

    /// <summary>
    /// Verifies that executing an asynchronous operation returns a failure result when the operation fails and no fallback is provided.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_ShouldReturnFailure_WhenOperationFailsAndNoFallback()
    {
        // Arrange
        var service = new ResiliencyPipelineService();

        // Act
        var result = await service.ExecuteAsync<string>(async _ => throw new InvalidOperationException("error"));

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeOfType<InvalidOperationException>();
    }

    /// <summary>
    /// Verifies that executing an asynchronous operation uses a fallback policy when the operation fails.
    /// </summary>
    /// <param name="fallbackPolicy">The fallback policy to use.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_ShouldUseFallback_WhenOperationFails()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var fallbackPolicy = new FallbackPolicy("test-fallback")
        {
            IsEnabled = true
        };
        fallbackPolicy.SetFallbackAction(async _ => await Task.FromResult("fallback-result"));
        fallbackPolicy.AddFallbackTrigger(typeof(InvalidOperationException));

        // Act
        var result = await service.ExecuteAsync(
            async _ => await Task.FromException<string>(new InvalidOperationException("error")),
            fallback: fallbackPolicy);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().Be("fallback-result");
        result.Metadata.Should().ContainKey("FallbackUsed");
    }

    /// <summary>
    /// Verifies that the non-generic overload retries the operation when a circuit breaker and a retry policy are both enabled.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_ShouldRetryOperation_WhenCircuitBreakerAndRetryAreEnabled()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var circuitBreaker = new CircuitBreakerPolicy("test-cb");
        var retry = new RetryPolicy("test-retry")
        {
            MaxRetries = 3,
            InitialDelay = TimeSpan.FromMilliseconds(1),
            RetryableExceptions = new List<Type> { typeof(InvalidOperationException) }
        };
        var attempts = 0;

        // Act
        var result = await service.ExecuteAsync(
            async _ =>
            {
                attempts++;
                if (attempts < 3)
                    throw new InvalidOperationException("transient");

                await Task.CompletedTask;
            },
            circuitBreaker: circuitBreaker,
            retry: retry);

        // Assert
        result.IsSuccess.Should().BeTrue();
        attempts.Should().Be(3);
    }

    /// <summary>
    /// Verifies that the non-generic overload throws <see cref="OperationTimeoutException"/> when a circuit breaker and a timeout policy are both enabled and the operation runs too long.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_ShouldThrowOperationTimeoutException_WhenCircuitBreakerAndTimeoutAreEnabled()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var circuitBreaker = new CircuitBreakerPolicy("test-cb");
        var timeout = new TimeoutPolicy("test-timeout") { Timeout = TimeSpan.FromMilliseconds(50) };

        // Act
        Func<Task> act = async () => await service.ExecuteAsync(
            async ct => await Task.Delay(Timeout.Infinite, ct),
            circuitBreaker: circuitBreaker,
            timeout: timeout);

        // Assert
        await act.Should().ThrowAsync<OperationTimeoutException>();
    }

    /// <summary>
    /// Verifies that the caller's cancellation token reaches the operation when a circuit breaker is enabled.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_ShouldPassCallerCancellationToken_WhenCircuitBreakerIsEnabled()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var circuitBreaker = new CircuitBreakerPolicy("test-cb");
        using var callerCts = new CancellationTokenSource();
        var operationStarted = new TaskCompletionSource<bool>();
        var observedToken = CancellationToken.None;

        // Act
        var execution = service.ExecuteAsync(
            async ct =>
            {
                observedToken = ct;
                operationStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct);
            },
            callerCts.Token,
            circuitBreaker: circuitBreaker);

        await operationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        callerCts.Cancel();
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        observedToken.IsCancellationRequested.Should().BeTrue();
        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeAssignableTo<OperationCanceledException>();
    }

    /// <summary>
    /// Verifies that the non-generic overload applies its fallback policy when the operation fails, and that the
    /// recovered execution is not counted as a failure.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_ShouldUseFallback_WhenOperationFailsInNonGenericOverload()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var fallbackPolicy = new FallbackPolicy("test-fallback")
        {
            IsEnabled = true
        };
        fallbackPolicy.SetFallbackAction(async _ => await Task.FromResult("fallback-result"));
        fallbackPolicy.AddFallbackTrigger(typeof(InvalidOperationException));

        // Act
        var result = await service.ExecuteAsync(
            async _ => await Task.FromException(new InvalidOperationException("error")),
            fallback: fallbackPolicy);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Metadata.Should().ContainKey("FallbackUsed");
        service.GetStats().FailedExecutions.Should().Be(0);
        service.GetStats().SuccessfulExecutions.Should().Be(1);
    }

    /// <summary>
    /// Verifies that a generic execution through an enabled circuit breaker returns a success with a null value
    /// when the operation legitimately returns null, and counts it as a successful execution.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteAsync_ShouldReturnSuccessWithNullValue_WhenCircuitBreakerIsEnabledAndOperationReturnsNull()
    {
        // Arrange
        var service = new ResiliencyPipelineService();
        var circuitBreaker = new CircuitBreakerPolicy("test-cb");

        // Act
        var result = await service.ExecuteAsync<string?>(
            async _ =>
            {
                await Task.CompletedTask;
                return null;
            },
            circuitBreaker: circuitBreaker);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().BeNull();
        service.GetStats().SuccessfulExecutions.Should().Be(1);
        service.GetStats().FailedExecutions.Should().Be(0);
    }
}
