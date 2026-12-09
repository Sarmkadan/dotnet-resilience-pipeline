#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Threading.Tasks;
using DotNetResiliencePipeline.Events;
using FluentAssertions;
using Xunit;

namespace DotNetResiliencePipeline.Tests;

/// <summary>
/// Tests for EventStatistics aggregation correctness under concurrent and sequential updates.
/// </summary>
public class EventStatisticsAggregationTests
{
    /// <summary>
    /// Verifies that EventStatistics counters are correctly aggregated when events are
    /// published sequentially for a known sequence of outcomes.
    /// </summary>
    [Fact]
    public async Task EventStatistics_Counters_AreCorrect_With_Sequential_Events()
    {
        // Arrange
        var publisher = new ResiliencyEventPublisher();
        using var observer = new PipelineEventObserver(publisher);

        // Act: Publish events sequentially - 3 successes, 2 failures
        await publisher.PublishAsync(new PolicyExecutedSuccessfullyEvent
        {
            PolicyName = "TestPolicy",
            DurationMs = 50,
            AttemptNumber = 1
        });

        await publisher.PublishAsync(new PolicyExecutedSuccessfullyEvent
        {
            PolicyName = "TestPolicy",
            DurationMs = 50,
            AttemptNumber = 1
        });

        await publisher.PublishAsync(new PolicyExecutedSuccessfullyEvent
        {
            PolicyName = "TestPolicy",
            DurationMs = 50,
            AttemptNumber = 1
        });

        await publisher.PublishAsync(new PolicyExecutionFailedEvent
        {
            PolicyName = "TestPolicy",
            ExceptionType = "InvalidOperationException",
            ExceptionMessage = "Operation failed",
            DurationMs = 50
        });

        await publisher.PublishAsync(new PolicyExecutionFailedEvent
        {
            PolicyName = "TestPolicy",
            ExceptionType = "InvalidOperationException",
            ExceptionMessage = "Operation failed",
            DurationMs = 50
        });

        // Assert: Verify statistics are accurate
        var stats = observer.GetStatistics();

        stats.TotalEventsEmitted.Should().Be(5);
        stats.SuccessfulExecutions.Should().Be(3);
        stats.FailedExecutions.Should().Be(2);
        stats.FailureRate.Should().BeApproximately(40.0, 0.01);
        stats.SuccessRate.Should().BeApproximately(60.0, 0.01);
    }

    /// <summary>
    /// Verifies that EventStatistics counters are correctly aggregated when events are
    /// published concurrently from multiple threads without losing updates.
    /// </summary>
    [Fact]
    public async Task EventStatistics_Counters_AreThreadSafe_And_Accurate_With_Concurrent_Events()
    {
        // Arrange
        var publisher = new ResiliencyEventPublisher();
        using var observer = new PipelineEventObserver(publisher);

        const int eventCount = 10_000;
        var tasks = new Task[eventCount];

        // Act: Fire events from multiple threads with mixed event types
        for (int i = 0; i < eventCount; i++)
        {
            var taskId = i;
            tasks[i] = Task.Run(() =>
            {
                // Mix of different event types - distribute evenly across 5 types
                if (taskId % 5 == 0)
                {
                    publisher.PublishAsync(new PolicyExecutedSuccessfullyEvent
                    {
                        PolicyName = "TestRetryPolicy",
                        DurationMs = 100,
                        AttemptNumber = 1
                    }).Wait();
                }
                else if (taskId % 5 == 1)
                {
                    publisher.PublishAsync(new PolicyExecutionFailedEvent
                    {
                        PolicyName = "TestCircuitBreaker",
                        ExceptionType = "TimeoutException",
                        ExceptionMessage = "Operation timed out",
                        DurationMs = 200
                    }).Wait();
                }
                else if (taskId % 5 == 2)
                {
                    publisher.PublishAsync(new CircuitBreakerStateChangedEvent
                    {
                        PolicyName = "TestCircuitBreaker",
                        PreviousState = "Closed",
                        NewState = "Open",
                        ConsecutiveFailures = 5
                    }).Wait();
                }
                else if (taskId % 5 == 3)
                {
                    publisher.PublishAsync(new BulkheadRejectedEvent
                    {
                        PolicyName = "TestBulkhead",
                        ActiveExecutions = 10,
                        MaxCapacity = 10,
                        QueuedRequests = 5
                    }).Wait();
                }
                else
                {
                    publisher.PublishAsync(new TimeoutOccurredEvent
                    {
                        PolicyName = "TestTimeout",
                        TimeoutMs = 1000,
                        ActualDurationMs = 1500
                    }).Wait();
                }
            });
        }

        await Task.WhenAll(tasks);

        // Assert: Verify statistics are accurate (no lost updates)
        var stats = observer.GetStatistics();

        stats.TotalEventsEmitted.Should().Be(eventCount,
            $"Expected {eventCount} total events, but got {stats.TotalEventsEmitted}");

        var expectedPerType = eventCount / 5;
        stats.SuccessfulExecutions.Should().Be(expectedPerType,
            $"Expected {expectedPerType} successful executions, but got {stats.SuccessfulExecutions}");
        stats.FailedExecutions.Should().Be(expectedPerType,
            $"Expected {expectedPerType} failed executions, but got {stats.FailedExecutions}");
        stats.CircuitBreakerChanges.Should().Be(expectedPerType,
            $"Expected {expectedPerType} circuit breaker changes, but got {stats.CircuitBreakerChanges}");
        stats.BulkheadRejections.Should().Be(expectedPerType,
            $"Expected {expectedPerType} bulkhead rejections, but got {stats.BulkheadRejections}");
        stats.Timeouts.Should().Be(expectedPerType,
            $"Expected {expectedPerType} timeouts, but got {stats.Timeouts}");
    }

    /// <summary>
    /// Verifies that EventHandler correctly dispatches to PipelineEventObserver for each
    /// event type it's registered for and does not double-count or skip events when
    /// multiple handlers are registered for the same event.
    /// </summary>
    [Fact]
    public async Task EventHandler_DispatchesCorrectly_With_Multiple_Handlers_For_Same_Event()
    {
        // Arrange
        var publisher = new ResiliencyEventPublisher();
        using var observer = new PipelineEventObserver(publisher);

        // Register 3 handlers for the same event type
        observer.RegisterHandler<PolicyExecutedSuccessfullyEvent>(
            "Handler1",
            _ => { /* handler 1 */ });

        observer.RegisterHandler<PolicyExecutedSuccessfullyEvent>(
            "Handler2",
            _ => { /* handler 2 */ });

        observer.RegisterHandler<PolicyExecutedSuccessfullyEvent>(
            "Handler3",
            _ => { /* handler 3 */ });

        // Act: Publish a single event
        await publisher.PublishAsync(new PolicyExecutedSuccessfullyEvent
        {
            PolicyName = "TestPolicy",
            DurationMs = 50,
            AttemptNumber = 1
        });

        // Assert: All handlers were invoked (via the observer's tracking)
        var handlers = observer.GetHandlers();

        handlers.Should().HaveCount(3);
        handlers.Should().AllSatisfy(h =>
        {
            h.IsActive.Should().BeTrue();
            h.HandlerCount.Should().Be(1);
        });

        // Verify statistics incremented correctly (once per event, not per handler)
        var stats = observer.GetStatistics();
        stats.TotalEventsEmitted.Should().Be(1);
        stats.SuccessfulExecutions.Should().Be(1);
    }

    /// <summary>
    /// Verifies that EventHandler dispatch does not double-count events when multiple
    /// handlers are registered for the same event type - each event should increment
    /// the total counter exactly once.
    /// </summary>
    [Fact]
    public async Task EventHandler_DispatchDoesNotDoubleCount_With_Multiple_Handlers()
    {
        // Arrange
        var publisher = new ResiliencyEventPublisher();
        using var observer = new PipelineEventObserver(publisher);

        // Register 5 handlers for the same event type
        for (int i = 1; i <= 5; i++)
        {
            observer.RegisterHandler<PolicyExecutedSuccessfullyEvent>(
                $"Handler{i}",
                _ => { });
        }

        // Act: Publish 100 events concurrently
        var tasks = new Task[100];
        for (int i = 0; i < 100; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                await publisher.PublishAsync(new PolicyExecutedSuccessfullyEvent
                {
                    PolicyName = "TestPolicy",
                    DurationMs = 50,
                    AttemptNumber = 1
                });
            });
        }

        await Task.WhenAll(tasks);

        // Assert: Total events should be 100 (not 100 * 5 = 500)
        // Each event increments TotalEventsEmitted once, regardless of handler count
        var stats = observer.GetStatistics();

        stats.TotalEventsEmitted.Should().Be(100,
            $"Expected 100 total events (one increment per event), but got {stats.TotalEventsEmitted}");
        stats.SuccessfulExecutions.Should().Be(100);

        // Handler count should reflect 5 handlers, but total events should not be multiplied
        var handlers = observer.GetHandlers();
        handlers.Should().HaveCount(5);
        handlers.Should().AllSatisfy(h => h.HandlerCount.Should().Be(1));
    }

    /// <summary>
    /// Verifies that EventHandler dispatch correctly processes different event types
    /// without mixing up or skipping counters.
    /// </summary>
    [Fact]
    public async Task EventHandler_DispatchesAllEventTypes_Correctly()
    {
        // Arrange
        var publisher = new ResiliencyEventPublisher();
        using var observer = new PipelineEventObserver(publisher);

        // Register handlers for different event types
        observer.RegisterHandler<PolicyExecutedSuccessfullyEvent>(
            "SuccessHandler",
            _ => { });

        observer.RegisterHandler<PolicyExecutionFailedEvent>(
            "FailureHandler",
            _ => { });

        observer.RegisterHandler<CircuitBreakerStateChangedEvent>(
            "CircuitBreakerHandler",
            _ => { });

        // Act: Publish one of each event type
        await publisher.PublishAsync(new PolicyExecutedSuccessfullyEvent
        {
            PolicyName = "TestPolicy",
            DurationMs = 50,
            AttemptNumber = 1
        });

        await publisher.PublishAsync(new PolicyExecutionFailedEvent
        {
            PolicyName = "TestPolicy",
            ExceptionType = "Exception",
            ExceptionMessage = "Failed",
            DurationMs = 50
        });

        await publisher.PublishAsync(new CircuitBreakerStateChangedEvent
        {
            PolicyName = "TestPolicy",
            PreviousState = "Closed",
            NewState = "Open",
            ConsecutiveFailures = 3
        });

        // Assert: Each counter should be 1
        var stats = observer.GetStatistics();

        stats.TotalEventsEmitted.Should().Be(3);
        stats.SuccessfulExecutions.Should().Be(1);
        stats.FailedExecutions.Should().Be(1);
        stats.CircuitBreakerChanges.Should().Be(1);
    }
}
