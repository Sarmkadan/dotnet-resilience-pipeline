#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Diagnostics;

namespace DotNetResiliencePipeline.Domain.Policies;

/// <summary>
/// Circuit breaker pattern implementation that prevents cascading failures.
/// States: Closed (normal) -> Open (fail-fast) -> Half-Open (testing) -> Closed
/// </summary>

/// <summary>
/// The <see cref="CircuitBreakerPolicy"/> class implements the circuit breaker pattern to prevent cascading failures.
/// It monitors failures and opens the circuit to reject requests when thresholds are exceeded,
/// then allows recovery testing in a half-open state before closing the circuit.
/// </summary>
/// <seealso cref="ResiliencyPolicy"/>
[DebuggerDisplay("CircuitBreaker(state={CurrentState}, failures={ConsecutiveFailures}/{FailureThreshold}, trips={CircuitBreakerTrips})")]
public sealed class CircuitBreakerPolicy : ResiliencyPolicy
{
    /// <summary>
    /// The states of the circuit breaker.
    /// </summary>
    public enum CircuitState
    {
        /// <summary>
        /// Normal operation; requests are passed through.
        /// </summary>
        Closed,

        /// <summary>
        /// Requests are rejected without being executed.
        /// </summary>
        Open,

        /// <summary>
        /// Recovery testing; a limited number of requests are allowed through.
        /// </summary>
        HalfOpen
    }

    private CircuitState _state = CircuitState.Closed;
    private DateTime _lastStateChange = DateTime.UtcNow;
    private int _consecutiveFailures = 0;
    private long _circuitBreakerTrips = 0;
    private int _successfulInHalfOpen = 0;
    private readonly object _stateLock = new();

    /// <summary>
    /// Number of consecutive failures before opening the circuit.
    /// </summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>
    /// Duration the circuit remains open before transitioning to half-open.
    /// </summary>
    public TimeSpan OpenDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Number of successful executions in half-open state to close the circuit.
    /// </summary>
    public int SuccessThresholdInHalfOpen
    {
        get => _successThresholdInHalfOpen;
        set => _successThresholdInHalfOpen = value <= 0 ? 1 : value; // Ensure it's at least 1
    }
    private int _successThresholdInHalfOpen = 3; // backing field

    /// <summary>
    /// <c>true</c> while the circuit is manually isolated via <see cref="Isolate"/>.
    /// Isolated circuits stay Open regardless of <see cref="OpenDuration"/> until <see cref="ManualReset"/> is called.
    /// </summary>
    public bool IsIsolated { get; private set; }

    /// <summary>
    /// Current state of the circuit.
    /// </summary>
    public CircuitState CurrentState
    {
        get => _state;
        private set
        {
            if (_state != value)
            {
                _state = value;
                _lastStateChange = DateTime.UtcNow;
                Metadata["LastStateChange"] = _lastStateChange;
            }
        }
    }

    /// <summary>
    /// Total number of times the circuit has tripped to the Open state.
    /// </summary>
    public long CircuitBreakerTrips => _circuitBreakerTrips;

    /// <summary>
    /// Number of consecutive failures recorded.
    /// </summary>
    public int ConsecutiveFailures
    {
        get => _consecutiveFailures;
        private set => _consecutiveFailures = value;
    }

    /// <summary>
    /// Time remaining until half-open state (if circuit is open).
    /// </summary>
    public TimeSpan? TimeUntilHalfOpen
    {
        get
        {
            if (CurrentState != CircuitState.Open)
                return null;

            var elapsed = DateTime.UtcNow - _lastStateChange;
            var remaining = OpenDuration - elapsed;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Initializes a new circuit breaker policy with the given name.
    /// </summary>
    /// <param name="name">The policy name.</param>
    public CircuitBreakerPolicy(string name) : base(name)
    {
        Metadata["CircuitState"] = CurrentState;
    }

    /// <summary>
    /// Records a successful execution and potentially transitions state.
    /// </summary>
    public override void RecordSuccess()
    {
        lock (_stateLock)
        {
            base.RecordSuccess();

            if (CurrentState == CircuitState.HalfOpen)
            {
                _successfulInHalfOpen++;
                Metadata["SuccessfulInHalfOpen"] = _successfulInHalfOpen;

                if (_successfulInHalfOpen >= SuccessThresholdInHalfOpen)
                {
                    CloseCircuit();
                }
            }
            else if (CurrentState == CircuitState.Closed)
            {
                ConsecutiveFailures = 0;
            }
        }
    }

    /// <summary>
    /// Records a failed execution and potentially transitions to open state.
    /// </summary>
    public override void RecordFailure()
    {
        lock (_stateLock)
        {
            base.RecordFailure();

            if (CurrentState == CircuitState.Closed)
            {
                ConsecutiveFailures++;
                if (ConsecutiveFailures >= FailureThreshold)
                {
                    OpenCircuit();
                }
            }
            else if (CurrentState == CircuitState.HalfOpen)
            {
                OpenCircuit();
            }
        }
    }

    /// <summary>
    /// Checks if the circuit should transition to half-open state.
    /// </summary>
    public void AttemptReset()
    {
        lock (_stateLock)
        {
            if (CurrentState == CircuitState.Open &&
                !IsIsolated &&
                DateTime.UtcNow - _lastStateChange >= OpenDuration)
            {
                TransitionToHalfOpen();
            }
        }
    }

    /// <summary>
    /// Forces the circuit to Open and keeps it there until <see cref="ManualReset"/> is called,
    /// ignoring <see cref="OpenDuration"/>. Does not increment <see cref="CircuitBreakerTrips"/>.
    /// Calling it on an already isolated circuit has no further effect.
    /// </summary>
    public void Isolate()
    {
        lock (_stateLock)
        {
            IsIsolated = true;
            CurrentState = CircuitState.Open;
            Metadata["CircuitState"] = CurrentState;
            Metadata["OpenedAt"] = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Opens the circuit, rejecting further requests.
    /// </summary>
    private void OpenCircuit()
    {
        lock (_stateLock)
        {
            _circuitBreakerTrips++;
            CurrentState = CircuitState.Open;
            Metadata["CircuitState"] = CurrentState;
            Metadata["OpenedAt"] = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Transitions to half-open state to test if the system recovered.
    /// </summary>
    private void TransitionToHalfOpen()
    {
        lock (_stateLock)
        {
            CurrentState = CircuitState.HalfOpen;
            _successfulInHalfOpen = 0;
            Metadata["CircuitState"] = CurrentState;
            Metadata["SuccessfulInHalfOpen"] = _successfulInHalfOpen;
        }
    }

    /// <summary>
    /// Closes the circuit, resuming normal operation.
    /// </summary>
    private void CloseCircuit()
    {
        lock (_stateLock)
        {
            CurrentState = CircuitState.Closed;
            Metadata["CircuitState"] = CurrentState;
            ConsecutiveFailures = 0;
            Metadata["ClosedAt"] = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Manually resets the circuit to closed state and clears isolation.
    /// </summary>
    public void ManualReset()
    {
        lock (_stateLock)
        {
            IsIsolated = false;
            CloseCircuit();
            ResetStatistics();
        }
    }

    /// <summary>
    /// Gets a detailed snapshot of the circuit breaker state.
    /// </summary>
    public override PolicySnapshot GetSnapshot()
    {
        var baseSnapshot = base.GetSnapshot();
        baseSnapshot.Metadata = new Dictionary<string, object>
        {
            { "CircuitState", CurrentState },
            { "ConsecutiveFailures", ConsecutiveFailures },
            { "FailureThreshold", FailureThreshold },
            { "CircuitBreakerTrips", CircuitBreakerTrips },
            { "TimeUntilHalfOpen", TimeUntilHalfOpen?.TotalSeconds ?? -1 },
            { "IsIsolated", IsIsolated }
        };
        return baseSnapshot;
    }

    /// <summary>
    /// Returns a concise summary of the circuit state, failure count and trip count.
    /// </summary>
    public override string ToString() =>
    $"CircuitBreaker(state={CurrentState}, failures={ConsecutiveFailures}/{FailureThreshold}, trips={CircuitBreakerTrips})";
}
