#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Threading.Tasks;
using DotNetResiliencePipeline.Domain.Policies;
using DotNetResiliencePipeline.Exceptions;
using DotNetResiliencePipeline.Services;
using FluentAssertions;
using Xunit;

/// <summary>
/// Tests for manual isolation and reset of circuit breakers through <see cref="CircuitBreakerService"/>.
/// </summary>
public sealed class CircuitBreakerServiceTests
{
    /// <summary>
    /// Verifies that an isolated circuit keeps rejecting calls after OpenDuration has elapsed.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_AfterOpenCircuit_ThrowsEvenAfterOpenDurationElapsed()
    {
        // Arrange
        var service = new CircuitBreakerService();
        var policy = new CircuitBreakerPolicy("isolated-cb") { OpenDuration = TimeSpan.FromMilliseconds(1) };
        service.OpenCircuit(policy);
        await Task.Delay(50);

        // Act
        Func<Task> act = () => service.ExecuteAsync(policy, () => Task.FromResult(42));

        // Assert
        await act.Should().ThrowAsync<CircuitBreakerOpenException>();
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Open);
        policy.IsIsolated.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that resetting an isolated circuit restores normal execution.
    /// </summary>
    [Fact]
    public async Task ResetCircuit_AfterOpenCircuit_RestoresNormalExecution()
    {
        // Arrange
        var service = new CircuitBreakerService();
        var policy = new CircuitBreakerPolicy("reset-cb") { OpenDuration = TimeSpan.FromMilliseconds(1) };
        service.OpenCircuit(policy);
        await Task.Delay(50);

        // Act
        service.ResetCircuit(policy);
        var result = await service.ExecuteAsync(policy, () => Task.FromResult(42));

        // Assert
        result.Should().Be(42);
        policy.CurrentState.Should().Be(CircuitBreakerPolicy.CircuitState.Closed);
        policy.IsIsolated.Should().BeFalse();
    }
}
