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
/// Tests the exception contract of <see cref="ResiliencyPipelineService"/>, which distinguishes three cases:
/// pipeline-internal failures (wrapped in <see cref="PipelineExecutionException"/>), failures raised by the
/// caller's operation (propagated unchanged), and policy outcomes (propagated unchanged).
/// </summary>
public sealed class ResiliencyPipelineExceptionContractTests
{
    /// <summary>
    /// A timeout strategy whose <see cref="IsEnabled"/> getter throws, simulating a policy that fails during setup,
    /// before the operation is invoked.
    /// </summary>
    private sealed class SetupFailingTimeoutStrategy : ITimeoutStrategy
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = "SetupFailingTimeout";
        public bool IsEnabled
        {
            get => throw new InvalidOperationException("timeout policy setup failed");
            set { }
        }
        public DateTime CreatedAt { get; } = DateTime.UtcNow;
        public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
        public long TotalExecutions => 0;
        public long SuccessfulExecutions => 0;
        public long FailedExecutions => 0;
        public TimeSpan GetTimeout() => TimeSpan.FromSeconds(1);
        public void RecordExecutionTime(long executionTimeMs) { }
        public void RecordSuccess() { }
        public void RecordFailure() { }
        public void RecordTimeout(long executionTimeMs) { }
        public double GetTimeoutPercentage() => 0;
        public double GetSuccessRate() => 0;
        public bool IsValidConfiguration(out string? error)
        {
            error = null;
            return true;
        }
        public void ResetStatistics() { }
    }

    /// <summary>
    /// Creates a retry policy with a configuration that <see cref="RetryService"/> rejects.
    /// </summary>
    private static RetryPolicy MisconfiguredRetry() =>
        new RetryPolicy("bad-config") { IsEnabled = true, MaxRetries = -1 };

    /// <summary>
    /// Creates a retry policy that is valid and retries quickly.
    /// </summary>
    private static RetryPolicy ValidFastRetry(int maxRetries) =>
        new RetryPolicy("fast-retry")
        {
            IsEnabled = true,
            MaxRetries = maxRetries,
            InitialDelay = TimeSpan.FromMilliseconds(1)
        };

    // ---------------------------------------------------------------------
    // Case 1: pipeline-internal failures are wrapped in PipelineExecutionException
    // ---------------------------------------------------------------------

    /// <summary>
    /// Verifies that a misconfigured retry policy is thrown as <see cref="PipelineExecutionException"/> with the
    /// configuration error as its inner exception, and that the operation never runs.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_MisconfiguredRetryPolicy_ThrowsPipelineExecutionExceptionWithConfigInner()
    {
        var service = new ResiliencyPipelineService();
        var invoked = false;

        Func<Task> act = () => service.ExecuteAsync<string>(
            async _ => { invoked = true; await Task.Yield(); return "value"; },
            CancellationToken.None,
            retry: MisconfiguredRetry());

        var ex = await act.Should().ThrowAsync<PipelineExecutionException>();
        ex.Which.InnerException.Should().BeOfType<InvalidPolicyConfigurationException>();
        ex.Which.AppliedPolicies.Should().Contain("bad-config");
        ex.Which.ExecutionId.Should().NotBeNullOrEmpty();
        invoked.Should().BeFalse();
    }

    /// <summary>
    /// Verifies that a policy throwing during setup (before the operation runs) is wrapped in
    /// <see cref="PipelineExecutionException"/> with the original exception preserved as its inner exception.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_PolicyThrowsDuringSetup_ThrowsPipelineExecutionException()
    {
        var service = new ResiliencyPipelineService();

        Func<Task> act = () => service.ExecuteAsync<string>(
            _ => Task.FromResult("value"),
            CancellationToken.None,
            timeout: new SetupFailingTimeoutStrategy());

        var ex = await act.Should().ThrowAsync<PipelineExecutionException>();
        ex.Which.InnerException.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Be("timeout policy setup failed");
    }

    /// <summary>
    /// Verifies that the void overload also wraps a pipeline-internal failure in <see cref="PipelineExecutionException"/>.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_Void_MisconfiguredRetryPolicy_ThrowsPipelineExecutionException()
    {
        var service = new ResiliencyPipelineService();

        Func<Task> act = () => service.ExecuteAsync(
            _ => Task.CompletedTask,
            CancellationToken.None,
            retry: MisconfiguredRetry());

        var ex = await act.Should().ThrowAsync<PipelineExecutionException>();
        ex.Which.InnerException.Should().BeOfType<InvalidPolicyConfigurationException>();
    }

    /// <summary>
    /// Verifies that a pipeline-internal failure bypasses a configured fallback. The fallback must not hide a
    /// misconfigured policy, so its action must not run.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_PipelineFailure_DoesNotTriggerFallback()
    {
        var service = new ResiliencyPipelineService();
        var fallbackRan = false;
        var fallback = new FallbackPolicy("fallback") { IsEnabled = true, FallbackOnAnyException = true };
        fallback.SetFallbackAction<string>(async _ =>
        {
            fallbackRan = true;
            await Task.Yield();
            return "fallback";
        });

        Func<Task> act = () => service.ExecuteAsync<string>(
            _ => Task.FromResult("value"),
            CancellationToken.None,
            retry: MisconfiguredRetry(),
            fallback: fallback);

        await act.Should().ThrowAsync<PipelineExecutionException>();
        fallbackRan.Should().BeFalse();
    }

    /// <summary>
    /// Verifies that a misconfigured fallback policy, reached while handling an operation failure, is wrapped in
    /// <see cref="PipelineExecutionException"/> rather than leaking the raw configuration exception.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_MisconfiguredFallbackPolicy_ThrowsPipelineExecutionException()
    {
        var service = new ResiliencyPipelineService();
        var fallback = new FallbackPolicy("bad-fallback")
        {
            IsEnabled = true,
            FallbackTimeout = TimeSpan.Zero
        };
        fallback.SetFallbackAction<string>(_ => Task.FromResult("fallback"));

        Func<Task> act = () => service.ExecuteAsync<string>(
            _ => throw new InvalidOperationException("operation failed"),
            CancellationToken.None,
            fallback: fallback);

        var ex = await act.Should().ThrowAsync<PipelineExecutionException>();
        ex.Which.InnerException.Should().BeOfType<InvalidPolicyConfigurationException>();
    }

    // ---------------------------------------------------------------------
    // Case 2: failures raised by the caller's operation propagate unchanged
    // ---------------------------------------------------------------------

    /// <summary>
    /// Verifies that an exception thrown by the operation is returned as-is in the result: same instance, not wrapped.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_OperationThrows_ResultHoldsSameExceptionInstance()
    {
        var service = new ResiliencyPipelineService();
        var original = new InvalidOperationException("user error");

        var result = await service.ExecuteAsync<string>(_ => throw original);

        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeSameAs(original);
        result.Exception.Should().NotBeOfType<PipelineExecutionException>();
    }

    /// <summary>
    /// Verifies that the void overload returns an operation exception unchanged, without wrapping it.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_Void_OperationThrows_ResultHoldsSameExceptionInstance()
    {
        var service = new ResiliencyPipelineService();
        var original = new InvalidOperationException("user error");

        var result = await service.ExecuteAsync(_ => throw original);

        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeSameAs(original);
    }

    /// <summary>
    /// Verifies that on the void overload's circuit-breaker path, an operation exception is still attributed to the
    /// caller and returned as the same instance, not wrapped in <see cref="PipelineExecutionException"/>.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_Void_WithCircuitBreaker_OperationThrows_ResultHoldsSameExceptionInstance()
    {
        var service = new ResiliencyPipelineService();
        var breaker = new CircuitBreakerPolicy("void-breaker")
        {
            IsEnabled = true,
            FailureThreshold = 5,
            OpenDuration = TimeSpan.FromSeconds(30)
        };
        var original = new InvalidOperationException("void user error");

        var result = await service.ExecuteAsync(_ => throw original, CancellationToken.None, circuitBreaker: breaker);

        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeSameAs(original);
    }

    /// <summary>
    /// Verifies that an operation throwing a configuration-type exception is not reclassified as a pipeline failure.
    /// The operation's failure is the caller's, so it is rethrown as the same instance, not wrapped.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_OperationThrowsConfigurationException_IsNotReclassifiedAsPipelineFailure()
    {
        var service = new ResiliencyPipelineService();
        var original = new InvalidPolicyConfigurationException("caller-policy", "caller's own config error");

        Func<Task> act = () => service.ExecuteAsync<string>(_ => throw original);

        var ex = await act.Should().ThrowAsync<InvalidPolicyConfigurationException>();
        ex.Which.Should().BeSameAs(original);
    }

    /// <summary>
    /// Verifies that when the operation fails under retry, the original failure is preserved in the
    /// <see cref="MaxRetriesExceededException"/> attempt list and is not wrapped in <see cref="PipelineExecutionException"/>.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_OperationFailsUnderRetry_ThrowsMaxRetriesWithOriginalAttempts()
    {
        var service = new ResiliencyPipelineService();
        var original = new InvalidOperationException("always fails");

        Func<Task> act = () => service.ExecuteAsync<string>(
            _ => throw original,
            CancellationToken.None,
            retry: ValidFastRetry(maxRetries: 1));

        var ex = await act.Should().ThrowAsync<MaxRetriesExceededException>();
        ex.Which.AttemptExceptions.Should().NotBeEmpty();
        ex.Which.AttemptExceptions.Should().OnlyContain(e => ReferenceEquals(e, original));
    }

    // ---------------------------------------------------------------------
    // Case 3: policy outcomes propagate unchanged
    // ---------------------------------------------------------------------

    /// <summary>
    /// Verifies that a <see cref="ResiliencyException"/> from a policy outcome (an open circuit) is thrown unchanged
    /// and is not wrapped in <see cref="PipelineExecutionException"/>.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_OpenCircuit_ThrowsCircuitBreakerOpenExceptionUnchanged()
    {
        var service = new ResiliencyPipelineService();
        var breaker = new CircuitBreakerPolicy("breaker")
        {
            IsEnabled = true,
            FailureThreshold = 1,
            OpenDuration = TimeSpan.FromSeconds(30)
        };

        // The failing call trips the breaker. The caller receives CircuitBreakerOpenException carrying the failure.
        Func<Task> trip = () => service.ExecuteAsync<string>(
            _ => throw new InvalidOperationException("trip"),
            CancellationToken.None,
            circuitBreaker: breaker);

        var tripEx = await trip.Should().ThrowAsync<CircuitBreakerOpenException>();
        tripEx.Which.InnerException.Should().BeOfType<InvalidOperationException>();

        // While open, the next call is rejected before the operation runs, and the exception is not wrapped.
        var invoked = false;
        Func<Task> rejected = () => service.ExecuteAsync<string>(
            _ => { invoked = true; return Task.FromResult("never runs"); },
            CancellationToken.None,
            circuitBreaker: breaker);

        await rejected.Should().ThrowAsync<CircuitBreakerOpenException>();
        invoked.Should().BeFalse();
    }

    /// <summary>
    /// Verifies that a <see cref="ResiliencyException"/> thrown by the operation itself is rethrown as the same instance.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_OperationThrowsResiliencyException_RethrowsSameInstance()
    {
        var service = new ResiliencyPipelineService();
        var original = new OperationTimeoutException("caller-op", TimeSpan.FromSeconds(1), 1000);

        Func<Task> act = () => service.ExecuteAsync<string>(
            _ => throw original,
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<OperationTimeoutException>();
        ex.Which.Should().BeSameAs(original);
    }
}
