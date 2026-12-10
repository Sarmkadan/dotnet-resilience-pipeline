#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using DotNetResiliencePipeline.Domain;
using DotNetResiliencePipeline.Domain.Policies;
using DotNetResiliencePipeline.Exceptions;

namespace DotNetResiliencePipeline.Services;

/// <summary>
/// Main orchestrator service that manages and coordinates all resilience policies.
/// </summary>
public sealed class ResiliencyPipelineService : IPipelineMetrics
{
    private readonly CircuitBreakerService _circuitBreakerService;
    private readonly RetryService _retryService;
    private readonly TimeoutService _timeoutService;
    private readonly BulkheadService _bulkheadService;
    private readonly FallbackService _fallbackService;
    private readonly Dictionary<string, ResiliencyPolicy> _policies;
    private readonly object _lockObj = new object();

    /// <summary>
    /// Pipeline stages in execution order, outermost first. Mirrors the nesting in
    /// <c>ExecuteAsync</c> (fallback wraps the call) and <c>_executeWithRetryTimeoutBulkhead</c>
    /// (bulkhead, then timeout around retry).
    /// </summary>
    private static readonly (string Label, Func<ResiliencyPolicy, bool> Matches)[] ExecutionStages =
    {
        ("Fallback", p => p is FallbackPolicy),
        ("CircuitBreaker", p => p is CircuitBreakerPolicy),
        ("Bulkhead", p => p is BulkheadPolicy),
        ("Timeout", p => p is TimeoutPolicy or AdaptiveTimeoutPolicy),
        ("Retry", p => p is RetryPolicy),
    };

    /// <summary>
    /// Gets the unique identifier for this pipeline instance.
    /// </summary>
    public string PipelineId { get; } = Guid.NewGuid().ToString();
    /// <summary>
    /// Gets the date and time when this pipeline was created.
    /// </summary>
    public DateTime CreatedAt { get; } = DateTime.UtcNow;
    /// <summary>
    /// Gets the total number of executions performed by this pipeline.
    /// </summary>
    public long TotalExecutions { get; private set; }
    /// <summary>
    /// Gets the number of successful executions performed by this pipeline.
    /// </summary>
    public long SuccessfulExecutions { get; private set; }
    /// <summary>
    /// Gets the number of failed executions performed by this pipeline.
    /// </summary>
    public long FailedExecutions { get; private set; }

    /// <summary>
    /// Initializes a new pipeline service with its own policy registry and execution services.
    /// </summary>
    public ResiliencyPipelineService()
    {
        _policies = new Dictionary<string, ResiliencyPolicy>();
        _circuitBreakerService = new CircuitBreakerService();
        _retryService = new RetryService();
        _timeoutService = new TimeoutService();
        _bulkheadService = new BulkheadService();
        _fallbackService = new FallbackService();
    }

    /// <summary>
    /// Registers a new policy in the pipeline.
    /// </summary>
    public void RegisterPolicy(ResiliencyPolicy policy)
    {
        if (policy is null)
            throw new ArgumentNullException(nameof(policy));

        lock (_lockObj)
        {
            _policies[policy.Id] = policy;
        }
    }

    /// <summary>
    /// Gets a policy by its identifier.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="policyId"/> is null.</exception>
    public ResiliencyPolicy? GetPolicy(string policyId)
    {
        ArgumentNullException.ThrowIfNull(policyId);
        lock (_lockObj)
        {
            return _policies.TryGetValue(policyId, out var policy) ? policy : null;
        }
    }

    /// <summary>
    /// Gets a policy by name.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="policyName"/> is null.</exception>
    public ResiliencyPolicy? GetPolicyByName(string policyName)
    {
        ArgumentNullException.ThrowIfNull(policyName);
        lock (_lockObj)
        {
            return _policies.Values.FirstOrDefault(p => p.Name == policyName);
        }
    }

    /// <summary>
    /// Lists all registered policies.
    /// </summary>
    public List<ResiliencyPolicy> GetAllPolicies()
    {
        lock (_lockObj)
        {
            return _policies.Values.ToList();
        }
    }

    /// <summary>
    /// Removes a policy from the pipeline.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="policyId"/> is null.</exception>
    public bool RemovePolicy(string policyId)
    {
        ArgumentNullException.ThrowIfNull(policyId);
        lock (_lockObj)
        {
            return _policies.Remove(policyId);
        }
    }

    /// <summary>
    /// Executes an operation through the complete resilience pipeline.
    /// </summary>
    /// <remarks>
    /// <para>Exception contract:</para>
    /// <list type="bullet">
    /// <item><description>Exceptions thrown by <paramref name="operation"/> are never wrapped. Policy outcomes
    /// (for example <see cref="MaxRetriesExceededException"/>) are thrown as-is, and any other exception is returned
    /// unchanged in <see cref="PolicyResult{T}.Exception"/>.</description></item>
    /// <item><description>Pipeline-internal failures (a misconfigured policy, or a policy that throws before the operation
    /// runs) are thrown as <see cref="PipelineExecutionException"/>, with the original exception as its inner exception.
    /// They do not trigger the fallback.</description></item>
    /// </list>
    /// </remarks>
    public async Task<PolicyResult<T>> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default, // ADDED
        CircuitBreakerPolicy? circuitBreaker = null,
        RetryPolicy? retry = null,
        ITimeoutStrategy? timeout = null,
        BulkheadPolicy? bulkhead = null,
        FallbackPolicy? fallback = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var executionId = Guid.NewGuid().ToString();
        var tracker = new DelegateFailureTracker();
        var tracked = _trackDelegate(operation, tracker);

        try
        {
            // Circuit breaker check
            if (circuitBreaker?.IsEnabled == true)
            {
                var cbResult = await _executeThroughCircuitBreakerAsync(
                    circuitBreaker,
                    ct => _executeWithRetryTimeoutBulkhead(tracked, ct, retry, timeout, bulkhead),
                    cancellationToken);

                stopwatch.Stop();

                if (cbResult is T cbValue)
                {
                    lock (_lockObj)
                    {
                        TotalExecutions++;
                        SuccessfulExecutions++;
                    }

                    return PolicyResult<T>.Success(cbValue, "Pipeline", stopwatch.ElapsedMilliseconds);
                }

                throw new InvalidOperationException("Circuit breaker result type mismatch");
            }

            // Direct execution with retry, timeout, bulkhead
            var result = await _executeWithRetryTimeoutBulkhead(tracked, cancellationToken, retry, timeout, bulkhead);
            stopwatch.Stop();

            lock (_lockObj)
            {
                TotalExecutions++;
                SuccessfulExecutions++;
            }

            return PolicyResult<T>.Success(result, "Pipeline", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();

            if (_isPipelineFailure(ex, tracker))
            {
                RecordFailedExecution();
                throw new PipelineExecutionException(
                    _pipelineFailureMessage(ex),
                    ex,
                    executionId,
                    _describeAppliedPolicies(circuitBreaker, retry, timeout, bulkhead, fallback));
            }

            // Try fallback
            if (fallback?.IsEnabled == true)
            {
                try
                {
                    // Fallback service needs the CancellationToken too
                    return await _fallbackService.ExecuteAsync<T>(fallback, ex, stopwatch.ElapsedMilliseconds, cancellationToken);
                }
                catch (InvalidPolicyConfigurationException configEx)
                {
                    RecordFailedExecution();
                    throw new PipelineExecutionException(
                        _pipelineFailureMessage(configEx),
                        configEx,
                        executionId,
                        _describeAppliedPolicies(circuitBreaker, retry, timeout, bulkhead, fallback));
                }
            }

            RecordFailedExecution();

            if (ex is ResiliencyException)
            {
                // Specific resiliency exceptions should bubble up unchanged to preserve their type and inner exception chain
                ExceptionDispatchInfo.Capture(ex).Throw();
            }

            return PolicyResult<T>.Failure(ex, "Pipeline", stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// Executes a void operation through the pipeline. Follows the same exception contract as
    /// <see cref="ExecuteAsync{T}(Func{CancellationToken, Task{T}}, CancellationToken, CircuitBreakerPolicy?, RetryPolicy?, ITimeoutStrategy?, BulkheadPolicy?, FallbackPolicy?)"/>.
    /// </summary>
    public async Task<PolicyResult> ExecuteAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default, // ADDED
        CircuitBreakerPolicy? circuitBreaker = null,
        RetryPolicy? retry = null,
        ITimeoutStrategy? timeout = null,
        BulkheadPolicy? bulkhead = null,
        FallbackPolicy? fallback = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var executionId = Guid.NewGuid().ToString();
        var tracker = new DelegateFailureTracker();
        var tracked = _trackDelegate<object>(
            async ct => { await operation(ct); return (object)null!; },
            tracker);

        try
        {
            if (circuitBreaker?.IsEnabled == true)
            {
                await _executeThroughCircuitBreakerAsync(
                    circuitBreaker,
                    ct => _executeWithRetryTimeoutBulkhead(tracked, ct, retry, timeout, bulkhead),
                    cancellationToken);
            }
            else
            {
                await _executeWithRetryTimeoutBulkhead(tracked, cancellationToken, retry, timeout, bulkhead);
            }

            stopwatch.Stop();
            lock (_lockObj)
            {
                TotalExecutions++;
                SuccessfulExecutions++;
            }

            return PolicyResult.Success("Pipeline", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();

            if (_isPipelineFailure(ex, tracker))
            {
                RecordFailedExecution();
                throw new PipelineExecutionException(
                    _pipelineFailureMessage(ex),
                    ex,
                    executionId,
                    _describeAppliedPolicies(circuitBreaker, retry, timeout, bulkhead, fallback));
            }

            if (fallback?.IsEnabled == true)
            {
                PolicyResult<object> fallbackResult;
                try
                {
                    fallbackResult = await _fallbackService.ExecuteAsync<object>(fallback, ex, stopwatch.ElapsedMilliseconds, cancellationToken);
                }
                catch (InvalidPolicyConfigurationException configEx)
                {
                    RecordFailedExecution();
                    throw new PipelineExecutionException(
                        _pipelineFailureMessage(configEx),
                        configEx,
                        executionId,
                        _describeAppliedPolicies(circuitBreaker, retry, timeout, bulkhead, fallback));
                }
                catch (Exception)
                {
                    // The fallback itself failed, so the execution failed.
                    RecordFailedExecution();
                    throw;
                }

                if (fallbackResult.IsSuccess)
                {
                    lock (_lockObj)
                    {
                        TotalExecutions++;
                        SuccessfulExecutions++;
                    }

                    var recovered = PolicyResult.Success(fallback.Name, stopwatch.ElapsedMilliseconds);
                    recovered.Exception = ex;
                    recovered.Metadata["FallbackUsed"] = true;
                    return recovered;
                }
            }

            RecordFailedExecution();

            if (ex is ResiliencyException)
            {
                // Specific resiliency exceptions should bubble up unchanged to preserve their type and inner exception chain
                ExceptionDispatchInfo.Capture(ex).Throw();
            }

            return PolicyResult.Failure(ex, "Pipeline", stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// Counts one failed execution. Called from every failure path so the counters stay consistent.
    /// </summary>
    private void RecordFailedExecution()
    {
        lock (_lockObj)
        {
            TotalExecutions++;
            FailedExecutions++;
        }
    }

    /// <summary>
    /// Decides whether a failure belongs to the pipeline itself. Returns <c>false</c> for failures that must
    /// reach the caller unchanged: failures raised by the caller's operation, cancellation, already-wrapped
    /// pipeline failures, and policy outcomes (open circuit, rejected bulkhead, timeout, exhausted retries).
    /// </summary>
    private static bool _isPipelineFailure(Exception ex, DelegateFailureTracker tracker)
    {
        if (ex is PipelineExecutionException or OperationCanceledException)
            return false;

        // The caller's operation failed during this execution, so the exception is (or wraps) the caller's failure.
        if (tracker.DelegateFailed)
            return false;

        // A misconfigured policy is a pipeline failure even though it is a ResiliencyException.
        if (ex is InvalidPolicyConfigurationException)
            return true;

        // Other resiliency exceptions are policy outcomes. Anything else was thrown by a policy before the operation completed.
        return ex is not ResiliencyException;
    }

    private static string _pipelineFailureMessage(Exception ex) =>
        $"Pipeline failed while applying its policies, not in the operation: {ex.Message}";

    /// <summary>
    /// Lists the policies applied to an execution, outermost first, for diagnostics. Only called on failure paths.
    /// </summary>
    private static List<string> _describeAppliedPolicies(
        CircuitBreakerPolicy? circuitBreaker,
        RetryPolicy? retry,
        ITimeoutStrategy? timeout,
        BulkheadPolicy? bulkhead,
        FallbackPolicy? fallback)
    {
        var names = new List<string>();
        if (fallback is not null)
            names.Add(fallback.Name);
        if (circuitBreaker is not null)
            names.Add(circuitBreaker.Name);
        if (bulkhead is not null)
            names.Add(bulkhead.Name);
        if (timeout is not null)
            names.Add(timeout.Name);
        if (retry is not null)
            names.Add(retry.Name);
        return names;
    }

    /// <summary>
    /// Wraps the caller's operation so that any exception it throws is recorded on <paramref name="tracker"/>
    /// before it propagates. Used to attribute failures to the caller rather than to the pipeline.
    /// </summary>
    private static Func<CancellationToken, Task<T>> _trackDelegate<T>(
        Func<CancellationToken, Task<T>> operation,
        DelegateFailureTracker tracker)
    {
        return async ct =>
        {
            try
            {
                return await operation(ct);
            }
            catch
            {
                tracker.MarkFailed();
                throw;
            }
        };
    }

    /// <summary>
    /// Records whether the caller's operation threw during a single execution.
    /// </summary>
    private sealed class DelegateFailureTracker
    {
        private volatile bool _delegateFailed;

        /// <summary>
        /// Gets a value indicating whether the caller's operation has thrown during this execution.
        /// </summary>
        public bool DelegateFailed => _delegateFailed;

        /// <summary>
        /// Marks that the caller's operation has thrown.
        /// </summary>
        public void MarkFailed() => _delegateFailed = true;
    }

    /// <summary>
    /// Gets execution statistics for the pipeline.
    /// </summary>
    public PipelineStatistics GetStatistics()
    {
        lock (_lockObj)
        {
            return new PipelineStatistics
            {
                PipelineId = PipelineId,
                CreatedAt = CreatedAt,
                TotalExecutions = TotalExecutions,
                SuccessfulExecutions = SuccessfulExecutions,
                FailedExecutions = FailedExecutions,
                SuccessRate = TotalExecutions == 0 ? 0 : (SuccessfulExecutions * 100.0) / TotalExecutions,
                PolicyCount = _policies.Count,
                RegisteredPolicies = _policies.Values.Select(p => p.GetSnapshot()).ToList()
            };
        }
    }

    /// <summary>
    /// Resets pipeline statistics.
    /// </summary>
    public void ResetStatistics()
    {
        lock (_lockObj)
        {
            TotalExecutions = 0;
            SuccessfulExecutions = 0;
            FailedExecutions = 0;

            foreach (var policy in _policies.Values)
            {
                policy.ResetStatistics();
            }
        }
    }

    /// <inheritdoc />
    public PipelineMetricsSnapshot GetStats()
    {
        lock (_lockObj)
        {
            long retryCount = _policies.Values
                .OfType<RetryPolicy>()
                .Sum(p => p.TotalRetryAttempts);

            long circuitBreakerTrips = _policies.Values
                .OfType<CircuitBreakerPolicy>()
                .Sum(p => p.CircuitBreakerTrips);

            long timeoutCount = _policies.Values
                .Where(p => p is TimeoutPolicy or AdaptiveTimeoutPolicy)
                .Sum(p => p is TimeoutPolicy tp ? tp.TimeoutCount : ((AdaptiveTimeoutPolicy)p).TimeoutCount);

            var snapshots = _policies.Values.Select(p => p.GetSnapshot()).ToList();

            return new PipelineMetricsSnapshot
            {
                TotalExecutions = TotalExecutions,
                SuccessfulExecutions = SuccessfulExecutions,
                FailedExecutions = FailedExecutions,
                SuccessRate = TotalExecutions == 0 ? 0 : (SuccessfulExecutions * 100.0) / TotalExecutions,
                RetryCount = retryCount,
                CircuitBreakerTrips = circuitBreakerTrips,
                TimeoutCount = timeoutCount,
                PolicySnapshots = snapshots
            };
        }
    }

    /// <summary>
    /// Returns the enabled policies registered on this pipeline in execution order, e.g.
    /// <c>Fallback -> Retry -> CircuitBreaker -> Bulkhead</c>. A policy whose
    /// <see cref="ResiliencyPolicy.Name"/> is not its type name is shown as <c>Retry[orders]</c>.
    /// Policies passed directly to <c>ExecuteAsync</c> are not registered and are not listed.
    /// </summary>
    public override string ToString()
    {
        lock (_lockObj)
        {
            var stages = new List<string>();

            // Check for Fallback policies
            var fallbackPolicies = _policies.Values.Where(p => p.IsEnabled && p is FallbackPolicy);
            foreach (var policy in fallbackPolicies)
            {
                var isDefaultName = policy.Name == policy.GetType().Name;
                stages.Add(isDefaultName ? "Fallback" : $"Fallback[{policy.Name}]");
            }

            // Check for Retry policies
            var retryPolicies = _policies.Values.Where(p => p.IsEnabled && p is RetryPolicy);
            foreach (var policy in retryPolicies)
            {
                var isDefaultName = policy.Name == policy.GetType().Name;
                stages.Add(isDefaultName ? "Retry" : $"Retry[{policy.Name}]");
            }

            // Check for CircuitBreaker policies
            var circuitBreakerPolicies = _policies.Values.Where(p => p.IsEnabled && p is CircuitBreakerPolicy);
            foreach (var policy in circuitBreakerPolicies)
            {
                var isDefaultName = policy.Name == policy.GetType().Name;
                stages.Add(isDefaultName ? "CircuitBreaker" : $"CircuitBreaker[{policy.Name}]");
            }

            // Check for Bulkhead policies
            var bulkheadPolicies = _policies.Values.Where(p => p.IsEnabled && p is BulkheadPolicy);
            foreach (var policy in bulkheadPolicies)
            {
                var isDefaultName = policy.Name == policy.GetType().Name;
                stages.Add(isDefaultName ? "Bulkhead" : $"Bulkhead[{policy.Name}]");
            }

            return stages.Count == 0 ? "(empty pipeline)" : string.Join(" -> ", stages);
        }
    }

    /// <summary>
    /// Runs the operation through the circuit breaker. When the failure itself trips the breaker, the caller
    /// receives a <see cref="CircuitBreakerOpenException"/> carrying that failure as its inner exception, so the
    /// cause stays visible. Calls made while the breaker is already open are rejected by the breaker unchanged.
    /// </summary>
    private async Task<TResult> _executeThroughCircuitBreakerAsync<TResult>(
        CircuitBreakerPolicy circuitBreaker,
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _circuitBreakerService.ExecuteAsync(circuitBreaker, operation, cancellationToken);
        }
        catch (Exception ex) when (ex is not ResiliencyException
                                   && ex is not OperationCanceledException
                                   && circuitBreaker.CurrentState == CircuitBreakerPolicy.CircuitState.Open)
        {
            throw new CircuitBreakerOpenException(
                circuitBreaker.Name,
                circuitBreaker.TimeUntilHalfOpen ?? TimeSpan.Zero,
                circuitBreaker.ConsecutiveFailures,
                ex);
        }
    }

    private async Task<T> _executeWithRetryTimeoutBulkhead<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken, // Already correct
        RetryPolicy? retry = null,
        ITimeoutStrategy? timeout = null,
        BulkheadPolicy? bulkhead = null)
    {
        if (bulkhead?.IsEnabled == true)
        {
            // Use the async bulkhead acquisition which properly handles queueing and timeouts
            await _bulkheadService.AcquireSlotAsync(bulkhead, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            // Compose timeout around retry so both apply when both are enabled:
            // the timeout budget covers the whole retry loop.
            if (timeout?.IsEnabled == true)
            {
                return retry?.IsEnabled == true
                    ? await _timeoutService.ExecuteAsync(timeout, ct => _retryService.ExecuteAsync(retry, operation, ct), cancellationToken)
                    : await _timeoutService.ExecuteAsync(timeout, operation, cancellationToken);
            }

            if (retry?.IsEnabled == true)
                return await _retryService.ExecuteAsync(retry, operation, cancellationToken);

            return await operation(cancellationToken);
        }
        finally
        {
            if (bulkhead?.IsEnabled == true)
                _bulkheadService.ReleaseSlot(bulkhead);
        }
    }
}

/// <summary>
/// Statistics snapshot for the entire pipeline.
/// </summary>
public sealed class PipelineStatistics
{
    /// <summary>
    /// Identifier of the pipeline the statistics belong to.
    /// </summary>
    public string PipelineId { get; set; } = string.Empty;

    /// <summary>
    /// UTC time at which the pipeline was created.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Total executions performed by the pipeline.
    /// </summary>
    public long TotalExecutions { get; set; }

    /// <summary>
    /// Successful executions performed by the pipeline.
    /// </summary>
    public long SuccessfulExecutions { get; set; }

    /// <summary>
    /// Failed executions performed by the pipeline.
    /// </summary>
    public long FailedExecutions { get; set; }

    /// <summary>
    /// Success rate as a percentage (0-100).
    /// </summary>
    public double SuccessRate { get; set; }

    /// <summary>
    /// Number of policies registered with the pipeline.
    /// </summary>
    public int PolicyCount { get; set; }

    /// <summary>
    /// Snapshots of the policies registered with the pipeline.
    /// </summary>
    public List<PolicySnapshot> RegisteredPolicies { get; set; } = new();

    /// <summary>
    /// Returns a single-line summary of the pipeline statistics.
    /// </summary>
    /// <returns>A summary such as <c>PipelineId=abc, Total=10, Succeeded=9, Failed=1, SuccessRate=90.00%</c>.</returns>
    public override string ToString()
    {
        return $"PipelineId={PipelineId}, Total={TotalExecutions.ToString(CultureInfo.InvariantCulture)}, " +
               $"Succeeded={SuccessfulExecutions.ToString(CultureInfo.InvariantCulture)}, " +
               $"Failed={FailedExecutions.ToString(CultureInfo.InvariantCulture)}, " +
               $"SuccessRate={SuccessRate.ToString("F2", CultureInfo.InvariantCulture)}%";
    }
}
