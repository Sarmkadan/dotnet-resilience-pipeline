#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Threading.Tasks;
using DotNetResiliencePipeline.Domain.Policies;
using FluentAssertions;
using Xunit;

/// <summary>
/// Tests for the CircuitBreakerPolicy class.
/// </summary>
public sealed class CircuitBreakerPolicyTests
{
    /// <summary>
    /// Verifies that a CircuitBreakerPolicy throws an ArgumentException when its name is whitespace.
    /// </summary>
    [Fact]
    public void Constructor_WithWhitespaceName_ThrowsArgumentException()
    {
        // Arrange & Act
        Action act = () => new CircuitBreakerPolicy("   ");

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage("*Policy name cannot be empty*");
    }

    /// <summary>
    /// Verifies that a CircuitBreakerPolicy transitions to the Open state when the failure threshold is reached.
    /// </summary>
    [Fact]
    public void RecordFailure_AtFailureThreshold_TransitionsToOpenState()
    {
        // Arrange
        var policy = new CircuitBreakerPolicy("payment-cb") { FailureThreshold = 3 };

        // Act
        policy.RecordFailure();
        policy.RecordFailure();
        policy.RecordFailure(); // hits threshold

        // Assert
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Open);
        policy.ConsecutiveFailures.Should().Be(3);
    }

    /// <summary>
    /// Verifies that a CircuitBreakerPolicy remains in the Closed state when the failure threshold is not reached.
    /// </summary>
    [Fact]
    public void RecordFailure_BelowFailureThreshold_RemainsInClosedState()
    {
        // Arrange
        var policy = new CircuitBreakerPolicy("inventory-cb") { FailureThreshold = 5 };

        // Act
        policy.RecordFailure();
        policy.RecordFailure();

        // Assert
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Closed);
        policy.ConsecutiveFailures.Should().Be(2);
    }

    /// <summary>
    /// Verifies that a CircuitBreakerPolicy transitions to the Closed state when the success threshold is met in the HalfOpen state.
    /// </summary>
    [Fact]
    public void RecordSuccess_InHalfOpenAtSuccessThreshold_TransitionsToClosedState()
    {
        // Arrange: open the circuit, then immediately allow half-open
        var policy = new CircuitBreakerPolicy("order-cb")
        {
            FailureThreshold = 1,
            SuccessThresholdInHalfOpen = 2,
            OpenDuration = TimeSpan.Zero   // allows instant transition to HalfOpen
        };

        policy.RecordFailure();  // opens circuit
        policy.AttemptReset();   // transitions to HalfOpen since OpenDuration == Zero

        // Act
        policy.RecordSuccess();
        policy.RecordSuccess(); // meets SuccessThresholdInHalfOpen = 2

        // Assert
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Closed);
        policy.ConsecutiveFailures.Should().Be(0);
    }

    /// <summary>
    /// Verifies that a CircuitBreakerPolicy resets to the Closed state and clears statistics when manually reset.
    /// </summary>
    [Fact]
    public void ManualReset_AfterCircuitOpens_ResetsToClosedAndClearsStatistics()
    {
        // Arrange
        var policy = new CircuitBreakerPolicy("notification-cb") { FailureThreshold = 2 };
        policy.RecordFailure();
        policy.RecordFailure();
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Open);

        // Act
        policy.ManualReset();

        // Assert
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Closed);
        policy.ConsecutiveFailures.Should().Be(0);
        policy.TotalExecutions.Should().Be(0);
    }

    /// <summary>
    /// Verifies that concurrent RecordFailure calls at the failure threshold open the circuit exactly once without throwing.
    /// </summary>
    [Fact]
    public void RecordFailure_FromParallelCallsAtThreshold_OpensCircuitExactlyOnce()
    {
        // Arrange
        const int iterations = 1000;
        var policy = new CircuitBreakerPolicy("stress-cb") { FailureThreshold = iterations };

        // Act
        Action act = () => Parallel.For(0, iterations, _ => policy.RecordFailure());

        // Assert
        act.Should().NotThrow();
        policy.CircuitBreakerTrips.Should().Be(1);
    }
}
