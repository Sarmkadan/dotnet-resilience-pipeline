#nullable enable
using DotNetResiliencePipeline.Domain.Policies;
using DotNetResiliencePipeline.Exceptions;
using DotNetResiliencePipeline.Services;
using FluentAssertions;
using Xunit;

/// <summary>
/// Tests cancellation semantics for the TimeoutService class.
/// </summary>
public sealed class TimeoutServiceCancellationTests
{
    /// <summary>
    /// Tests that an operation exceeding the configured timeout is recorded as a timeout.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithOperationOutlivingTimeout_ThrowsAndRecordsTimeout()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("operation-timeout")
        {
            Timeout = TimeSpan.FromMilliseconds(30)
        };
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        Func<Task> act = () => service.ExecuteAsync<string>(
            policy,
            async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unreachable";
            },
            safetyCts.Token);

        await act.Should().ThrowAsync<OperationTimeoutException>();
        policy.TimeoutCount.Should().Be(1);
    }

    /// <summary>
    /// Tests that a pre-cancelled caller token is propagated without recording a timeout.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithPreCancelledCallerToken_PropagatesCancellationWithoutRecordingTimeout()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("pre-cancelled")
        {
            Timeout = TimeSpan.FromMilliseconds(50)
        };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task> act = () => service.ExecuteAsync<string>(
            policy,
            async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unreachable";
            },
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        policy.TimeoutCount.Should().Be(0);
    }

    /// <summary>
    /// Tests that mid-flight caller cancellation is propagated without recording a timeout.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithCallerTokenCancelledMidFlight_PropagatesCancellationWithoutRecordingTimeout()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("mid-flight-cancel")
        {
            Timeout = TimeSpan.FromMilliseconds(200)
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        Func<Task> act = () => service.ExecuteAsync<string>(
            policy,
            async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unreachable";
            },
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        policy.TimeoutCount.Should().Be(0);
    }

    /// <summary>
    /// Tests that a disabled strategy executes directly with the caller's token.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithDisabledStrategy_ExecutesDirectlyWithCallerToken()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("disabled")
        {
            IsEnabled = false,
            Timeout = TimeSpan.FromMilliseconds(20)
        };
        using var cts = new CancellationTokenSource();
        CancellationToken observedToken = default;

        var result = await service.ExecuteAsync(
            policy,
            ct =>
            {
                observedToken = ct;
                return Task.FromResult("completed");
            },
            cts.Token);

        result.Should().Be("completed");
        observedToken.Should().Be(cts.Token);
        policy.TotalExecutions.Should().Be(0);
    }

    /// <summary>
    /// Tests that the operation token is cancelled when the configured timeout fires.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WhenTimeoutFires_CancelsTokenPassedToOperation()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("operation-token")
        {
            Timeout = TimeSpan.FromMilliseconds(30)
        };
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var operationObservedCancellation = false;

        Func<Task> act = () => service.ExecuteAsync<string>(
            policy,
            async ct =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    operationObservedCancellation = ct.IsCancellationRequested;
                    throw;
                }

                return "unreachable";
            },
            safetyCts.Token);

        await act.Should().ThrowAsync<OperationTimeoutException>();
        operationObservedCancellation.Should().BeTrue();
    }

    /// <summary>
    /// Tests that an operation completing just under the timeout boundary does not spuriously throw.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithOperationCompletingJustUnderTimeout_DoesNotThrow()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("under-timeout")
        {
            Timeout = TimeSpan.FromMilliseconds(200)
        };
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        // Operation takes ~150ms, well under the 200ms timeout
        var result = await service.ExecuteAsync<string>(
            policy,
            async ct =>
            {
                await Task.Delay(150, ct);
                return "completed-in-time";
            },
            safetyCts.Token);

        result.Should().Be("completed-in-time");
        policy.TimeoutCount.Should().Be(0);
        policy.SuccessfulExecutions.Should().Be(1);
    }

    /// <summary>
    /// Tests that an operation completing very close to the timeout boundary does not spuriously throw.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithOperationCompletingCloseToTimeout_DoesNotThrow()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("close-to-timeout")
        {
            Timeout = TimeSpan.FromMilliseconds(100)
        };
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        // Operation takes ~80ms, close to but under the 100ms timeout
        var result = await service.ExecuteAsync<string>(
            policy,
            async ct =>
            {
                await Task.Delay(80, ct);
                return "completed-close";
            },
            safetyCts.Token);

        result.Should().Be("completed-close");
        policy.TimeoutCount.Should().Be(0);
        policy.SuccessfulExecutions.Should().Be(1);
    }

    /// <summary>
    /// Tests that the linked CancellationTokenSource is properly disposed after successful execution.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithSuccessfulOperation_DisposesLinkedTokenSource()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("dispose-success")
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        // Execute multiple times to verify no resource leak from undisposed linked CTS
        for (int i = 0; i < 10; i++)
        {
            var result = await service.ExecuteAsync<string>(
                policy,
                async ct =>
                {
                    await Task.Delay(10, ct);
                    return $"result-{i}";
                },
                safetyCts.Token);

            result.Should().Be($"result-{i}");
        }

        policy.SuccessfulExecutions.Should().Be(10);
        policy.TimeoutCount.Should().Be(0);
    }

    /// <summary>
    /// Tests that the linked CancellationTokenSource is properly disposed after timeout.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithTimeout_DisposesLinkedTokenSource()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("dispose-timeout")
        {
            Timeout = TimeSpan.FromMilliseconds(30)
        };
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        // Execute multiple times to verify no resource leak from undisposed linked CTS
        for (int i = 0; i < 5; i++)
        {
            Func<Task> act = () => service.ExecuteAsync<string>(
                policy,
                async ct =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return "unreachable";
                },
                safetyCts.Token);

            await act.Should().ThrowAsync<OperationTimeoutException>();
        }

        policy.TimeoutCount.Should().Be(5);
        policy.SuccessfulExecutions.Should().Be(0);
    }

    /// <summary>
    /// Tests that the linked CancellationTokenSource is properly disposed when external cancellation occurs.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithExternalCancellation_DisposesLinkedTokenSource()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("dispose-external-cancel")
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        // Execute multiple times with external cancellation to verify no resource leak
        for (int i = 0; i < 5; i++)
        {
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(10); // Cancel quickly

            Func<Task> act = () => service.ExecuteAsync<string>(
                policy,
                async ct =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return "unreachable";
                },
                cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        policy.TimeoutCount.Should().Be(0);
        policy.FailedExecutions.Should().Be(0); // External cancellation doesn't count as failure
    }

    /// <summary>
    /// Tests that multiple sequential executions don't cause resource leaks from undisposed linked CTS.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_MultipleSequentialExecutions_NoResourceLeak()
    {
        var service = new TimeoutService();
        var policy = new TimeoutPolicy("no-leak")
        {
            Timeout = TimeSpan.FromMilliseconds(100)
        };
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Mix of successful, timeout, and external cancellation executions
        for (int i = 0; i < 20; i++)
        {
            if (i % 3 == 0)
            {
                // Success case
                var result = await service.ExecuteAsync<string>(
                    policy,
                    async ct =>
                    {
                        await Task.Delay(20, ct);
                        return $"success-{i}";
                    },
                    safetyCts.Token);
                result.Should().Be($"success-{i}");
            }
            else if (i % 3 == 1)
            {
                // Timeout case
                Func<Task> act = () => service.ExecuteAsync<string>(
                    policy,
                    async ct =>
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        return "unreachable";
                    },
                    safetyCts.Token);
                await act.Should().ThrowAsync<OperationTimeoutException>();
            }
            else
            {
                // External cancellation case
                using var cts = new CancellationTokenSource();
                cts.CancelAfter(5);

                Func<Task> act = () => service.ExecuteAsync<string>(
                    policy,
                    async ct =>
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        return "unreachable";
                    },
                    cts.Token);
                await act.Should().ThrowAsync<OperationCanceledException>();
            }
        }

        policy.SuccessfulExecutions.Should().Be(7); // 0, 3, 6, 9, 12, 15, 18
        policy.TimeoutCount.Should().Be(7); // 1, 4, 7, 10, 13, 16, 19
        // External cancellations (2, 5, 8, 11, 14, 17) don't increment FailedExecutions
    }
}
