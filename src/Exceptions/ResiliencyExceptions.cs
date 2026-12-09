#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetResiliencePipeline.Exceptions;

/// <summary>
/// Base exception for all resilience pipeline failures.
/// <para>
/// <b>Constructor contract for derived classes:</b>
/// All derived exception types MUST expose the standard triad of constructors:
/// <list type="bullet">
/// <item><description>Parameterless: <c>public DerivedException()</c></description></item>
/// <item><description>Message-only: <c>public DerivedException(string message)</c></description></item>
/// <item><description>Message + inner exception: <c>public DerivedException(string message, Exception? innerException)</c></description></item>
/// </list>
/// In addition, derived types SHOULD expose domain-specific constructors that accept policy name and contextual properties.
/// All constructors MUST chain to a base constructor that sets <see cref="PolicyName"/>, <see cref="PolicyType"/>, and <see cref="OccurredAt"/>.
/// <b>Null message handling:</b> A <c>null</c> message is permitted and will be passed to the base <see cref="Exception"/> constructor (which treats it as an empty string).
/// Derived types MUST NOT throw <see cref="ArgumentNullException"/> for a <c>null</c> message parameter.
/// <b>Contextual property naming:</b> Properties representing counts MUST use the <c>Count</c> suffix (e.g., <c>AttemptCount</c>, <c>ConsecutiveFailures</c>).
/// Properties representing time spans MUST use the <c>Time</c> or <c>Timeout</c> suffix (e.g., <c>TimeUntilRetry</c>, <c>Timeout</c>).
/// Properties representing execution state MUST use descriptive nouns (e.g., <c>CurrentExecutions</c>, <c>MaxExecutions</c>, <c>QueuedRequests</c>).
/// </para>
/// </summary>
public class ResiliencyException : Exception
{
    /// <summary>
    /// Gets or sets the name of the policy that threw this exception.
    /// </summary>
    public string? PolicyName { get; set; }

    /// <summary>
    /// Gets or sets the type of the policy that threw this exception.
    /// </summary>
    public string? PolicyType { get; set; }

    /// <summary>
    /// Gets or sets the date and time (in UTC) when the exception occurred.
    /// </summary>
    public DateTime OccurredAt { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResiliencyException"/> class.
    /// </summary>
    public ResiliencyException()
        : this(null!, null, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResiliencyException"/> class with a specified error message and optional policy information.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="policyType">The type of the policy that threw this exception.</param>
    public ResiliencyException(string? message, string? policyName = null, string? policyType = null)
        : base(message)
    {
        PolicyName = policyName;
        PolicyType = policyType;
        OccurredAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResiliencyException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="innerException">The exception that is the cause of the current exception, or a null reference if no inner exception is specified.</param>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="policyType">The type of the policy that threw this exception.</param>
    public ResiliencyException(string? message, Exception? innerException, string? policyName = null, string? policyType = null)
        : base(message, innerException)
    {
        PolicyName = policyName;
        PolicyType = policyType;
        OccurredAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Returns a concise, informative representation of this exception,
    /// including policy details and strategy-specific state when available.
    /// </summary>
    public override string ToString()
    {
        var timeUntilRetry = (this as CircuitBreakerOpenException)?.TimeUntilRetry.ToString() ?? "N/A";
        var consecutiveFailures = (this as CircuitBreakerOpenException)?.ConsecutiveFailures.ToString() ?? "N/A";
        var currentExecutions = (this as BulkheadRejectedException)?.CurrentExecutions.ToString() ?? "N/A";

        return $"ResiliencyException {{ PolicyName = {PolicyName ?? "N/A"}, PolicyType = {PolicyType ?? "N/A"}, OccurredAt = {OccurredAt:O}, TimeUntilRetry = {timeUntilRetry}, ConsecutiveFailures = {consecutiveFailures}, CurrentExecutions = {currentExecutions} }}";
    }
}

/// <summary>
/// Thrown when a circuit breaker is open and rejecting requests.
/// </summary>
public sealed class CircuitBreakerOpenException : ResiliencyException
{
    /// <summary>
    /// Gets or sets the time span until the circuit breaker will transition to half-open state.
    /// </summary>
    public TimeSpan TimeUntilRetry { get; set; }

    /// <summary>
    /// Gets or sets the number of consecutive failures that caused the circuit breaker to open.
    /// </summary>
    public int ConsecutiveFailures { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerOpenException"/> class.
    /// </summary>
    public CircuitBreakerOpenException()
        : this(null!, TimeSpan.Zero, 0)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerOpenException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    public CircuitBreakerOpenException(string message)
        : this(message, TimeSpan.Zero, 0)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerOpenException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="innerException">The exception that is the cause of the current exception, or a null reference if no inner exception is specified.</param>
    public CircuitBreakerOpenException(string message, Exception? innerException)
        : this(message, TimeSpan.Zero, 0, innerException)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerOpenException"/> class with policy name and retry timing.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="timeUntilRetry">The time span until the circuit breaker will transition to half-open state.</param>
    /// <param name="consecutiveFailures">The number of consecutive failures that caused the circuit breaker to open.</param>
    public CircuitBreakerOpenException(string policyName, TimeSpan timeUntilRetry, int consecutiveFailures)
        : this(policyName, timeUntilRetry, consecutiveFailures, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerOpenException"/> class with policy name and retry timing and an inner exception.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="timeUntilRetry">The time span until the circuit breaker will transition to half-open state.</param>
    /// <param name="consecutiveFailures">The number of consecutive failures that caused the circuit breaker to open.</param>
    /// <param name="innerException">The failure that tripped the circuit breaker, if any.</param>
    public CircuitBreakerOpenException(string policyName, TimeSpan timeUntilRetry, int consecutiveFailures, Exception? innerException)
        : base(ConstructMessage(policyName, timeUntilRetry, consecutiveFailures), innerException, policyName, "CircuitBreaker")
    {
        TimeUntilRetry = timeUntilRetry;
        ConsecutiveFailures = consecutiveFailures;
    }

    private static string ConstructMessage(string? policyName, TimeSpan timeUntilRetry, int consecutiveFailures)
    {
        return $"Circuit breaker '{policyName}' is open. Retry after {timeUntilRetry.TotalSeconds:F2} seconds.";
    }
}

/// <summary>
/// Thrown when the bulkhead limit is exceeded.
/// </summary>
public sealed class BulkheadRejectedException : ResiliencyException
{
    /// <summary>
    /// Gets or sets the current number of executions in the bulkhead.
    /// </summary>
    public int CurrentExecutions { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of executions allowed in the bulkhead.
    /// </summary>
    public int MaxExecutions { get; set; }

    /// <summary>
    /// Gets or sets the number of requests currently queued waiting for execution.
    /// </summary>
    public int QueuedRequests { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="BulkheadRejectedException"/> class.
    /// </summary>
    public BulkheadRejectedException()
        : this(null!, 0, 0, 0)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BulkheadRejectedException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    public BulkheadRejectedException(string message)
        : this(message, 0, 0, 0)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BulkheadRejectedException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="innerException">The exception that is the cause of the current exception, or a null reference if no inner exception is specified.</param>
    public BulkheadRejectedException(string message, Exception? innerException)
        : this(message, 0, 0, 0, innerException)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BulkheadRejectedException"/> class with policy name and bulkhead state.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="currentExecutions">The current number of executions in the bulkhead.</param>
    /// <param name="maxExecutions">The maximum number of executions allowed in the bulkhead.</param>
    /// <param name="queuedRequests">The number of requests currently queued waiting for execution.</param>
    public BulkheadRejectedException(string policyName, int currentExecutions, int maxExecutions, int queuedRequests)
        : this(policyName, currentExecutions, maxExecutions, queuedRequests, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BulkheadRejectedException"/> class with policy name, bulkhead state, and an inner exception.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="currentExecutions">The current number of executions in the bulkhead.</param>
    /// <param name="maxExecutions">The maximum number of executions allowed in the bulkhead.</param>
    /// <param name="queuedRequests">The number of requests currently queued waiting for execution.</param>
    /// <param name="innerException">The exception that caused the bulkhead rejection, if any.</param>
    public BulkheadRejectedException(string policyName, int currentExecutions, int maxExecutions, int queuedRequests, Exception? innerException)
        : base(ConstructMessage(policyName, currentExecutions, maxExecutions, queuedRequests), innerException, policyName, "Bulkhead")
    {
        CurrentExecutions = currentExecutions;
        MaxExecutions = maxExecutions;
        QueuedRequests = queuedRequests;
    }

    private static string ConstructMessage(string? policyName, int currentExecutions, int maxExecutions, int queuedRequests)
    {
        return $"Bulkhead '{policyName}' is saturated ({currentExecutions}/{maxExecutions} slots in use, {queuedRequests} queued).";
    }
}

/// <summary>
/// Thrown when an operation exceeds its timeout.
/// </summary>
public sealed class OperationTimeoutException : ResiliencyException
{
    /// <summary>
    /// Gets or sets the timeout value that was exceeded.
    /// </summary>
    public TimeSpan Timeout { get; set; }

    /// <summary>
    /// Gets or sets the actual execution time in milliseconds when the timeout occurred.
    /// </summary>
    public long ActualExecutionTimeMs { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="OperationTimeoutException"/> class.
    /// </summary>
    public OperationTimeoutException()
        : this(null!, TimeSpan.Zero, 0)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OperationTimeoutException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    public OperationTimeoutException(string message)
        : this(message, TimeSpan.Zero, 0)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OperationTimeoutException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="innerException">The exception that is the cause of the current exception, or a null reference if no inner exception is specified.</param>
    public OperationTimeoutException(string message, Exception? innerException)
        : this(message, TimeSpan.Zero, 0, innerException)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OperationTimeoutException"/> class with policy name and timeout details.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="timeout">The timeout value that was exceeded.</param>
    /// <param name="actualTimeMs">The actual execution time in milliseconds when the timeout occurred.</param>
    public OperationTimeoutException(string policyName, TimeSpan timeout, long actualTimeMs)
        : this(policyName, timeout, actualTimeMs, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OperationTimeoutException"/> class with policy name, timeout details, and an inner exception.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="timeout">The timeout value that was exceeded.</param>
    /// <param name="actualTimeMs">The actual execution time in milliseconds when the timeout occurred.</param>
    /// <param name="innerException">The exception that caused the timeout, if any.</param>
    public OperationTimeoutException(string policyName, TimeSpan timeout, long actualTimeMs, Exception? innerException)
        : base(ConstructMessage(policyName, timeout, actualTimeMs), innerException, policyName, "Timeout")
    {
        Timeout = timeout;
        ActualExecutionTimeMs = actualTimeMs;
    }

    private static string ConstructMessage(string? policyName, TimeSpan timeout, long actualTimeMs)
    {
        return $"Operation exceeded timeout of {timeout.TotalSeconds:F2} seconds ({actualTimeMs}ms).";
    }
}

/// <summary>
/// Thrown when all retry attempts have been exhausted.
/// </summary>
public sealed class MaxRetriesExceededException : ResiliencyException
{
    /// <summary>
    /// Gets or sets the number of retry attempts that were made before failing.
    /// </summary>
    public int AttemptCount { get; set; }

    /// <summary>
    /// Gets or sets the list of exceptions that occurred during each retry attempt.
    /// </summary>
    public List<Exception>? AttemptExceptions { get; set; } = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="MaxRetriesExceededException"/> class.
    /// </summary>
    public MaxRetriesExceededException()
        : this(null!, 0, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MaxRetriesExceededException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    public MaxRetriesExceededException(string message)
        : this(message, 0, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MaxRetriesExceededException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="innerException">The exception that is the cause of the current exception, or a null reference if no inner exception is specified.</param>
    public MaxRetriesExceededException(string message, Exception? innerException)
        : this(message, 0, null, innerException)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MaxRetriesExceededException"/> class with policy name and attempt details.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="attemptCount">The number of retry attempts that were made before failing.</param>
    /// <param name="exceptions">The list of exceptions that occurred during each retry attempt.</param>
    public MaxRetriesExceededException(string policyName, int attemptCount, List<Exception>? exceptions)
        : this(policyName, attemptCount, exceptions, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MaxRetriesExceededException"/> class with policy name, attempt details, and an inner exception.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="attemptCount">The number of retry attempts that were made before failing.</param>
    /// <param name="exceptions">The list of exceptions that occurred during each retry attempt.</param>
    /// <param name="innerException">The exception that caused the final retry failure, if any.</param>
    public MaxRetriesExceededException(string policyName, int attemptCount, List<Exception>? exceptions, Exception? innerException)
        : base(ConstructMessage(policyName, attemptCount), innerException, policyName, "Retry")
    {
        AttemptCount = attemptCount;
        AttemptExceptions = exceptions;
    }

    private static string ConstructMessage(string? policyName, int attemptCount)
    {
        return $"All {attemptCount} retry attempts failed.";
    }
}

/// <summary>
/// Thrown when fallback execution fails.
/// </summary>
public sealed class FallbackFailedException : ResiliencyException
{
    /// <summary>
    /// Gets or sets the exception that occurred during the primary operation.
    /// </summary>
    public Exception? PrimaryException { get; set; }

    /// <summary>
    /// Gets or sets the exception that occurred during the fallback operation.
    /// </summary>
    public Exception? FallbackException { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="FallbackFailedException"/> class.
    /// </summary>
    public FallbackFailedException()
        : this(null!, null, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FallbackFailedException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    public FallbackFailedException(string message)
        : this(message, null, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FallbackFailedException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="innerException">The exception that is the cause of the current exception, or a null reference if no inner exception is specified.</param>
    public FallbackFailedException(string message, Exception? innerException)
        : this(message, null, null, innerException)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FallbackFailedException"/> class with policy name and exception details.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="primaryEx">The exception that occurred during the primary operation.</param>
    /// <param name="fallbackEx">The exception that occurred during the fallback operation.</param>
    public FallbackFailedException(string policyName, Exception? primaryEx, Exception? fallbackEx)
        : this(policyName, primaryEx, fallbackEx, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FallbackFailedException"/> class with policy name, exception details, and an inner exception.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="primaryEx">The exception that occurred during the primary operation.</param>
    /// <param name="fallbackEx">The exception that occurred during the fallback operation.</param>
    /// <param name="innerException">The exception that caused the fallback failure, if any.</param>
    public FallbackFailedException(string policyName, Exception? primaryEx, Exception? fallbackEx, Exception? innerException)
        : base(ConstructMessage(policyName, primaryEx, fallbackEx), innerException, policyName, "Fallback")
    {
        PrimaryException = primaryEx;
        FallbackException = fallbackEx;
    }

    private static string ConstructMessage(string? policyName, Exception? primaryEx, Exception? fallbackEx)
    {
        return $"Both primary operation and fallback failed. Primary: {primaryEx?.Message}, Fallback: {fallbackEx?.Message}";
    }
}

/// <summary>
/// Thrown when a policy configuration is invalid.
/// </summary>
public sealed class InvalidPolicyConfigurationException : ResiliencyException
{
    /// <summary>
    /// Gets or sets the list of configuration errors that caused this exception.
    /// </summary>
    public List<string>? ConfigurationErrors { get; set; } = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="InvalidPolicyConfigurationException"/> class.
    /// </summary>
    public InvalidPolicyConfigurationException()
        : this(null!, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="InvalidPolicyConfigurationException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    public InvalidPolicyConfigurationException(string message)
        : this(message, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="InvalidPolicyConfigurationException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="innerException">The exception that is the cause of the current exception, or a null reference if no inner exception is specified.</param>
    public InvalidPolicyConfigurationException(string message, Exception? innerException)
        : base(message, innerException, null, "Configuration")
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="InvalidPolicyConfigurationException"/> class with policy name and configuration errors.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="errors">The list of configuration errors that caused this exception.</param>
    public InvalidPolicyConfigurationException(string policyName, string message, List<string>? errors = null)
        : this(policyName, message, errors, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="InvalidPolicyConfigurationException"/> class with policy name, configuration errors, and an inner exception.
    /// </summary>
    /// <param name="policyName">The name of the policy that threw this exception.</param>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="errors">The list of configuration errors that caused this exception.</param>
    /// <param name="innerException">The exception that caused the configuration error, if any.</param>
    public InvalidPolicyConfigurationException(string policyName, string message, List<string>? errors, Exception? innerException)
        : base(message, innerException, policyName, "Configuration")
    {
        if (errors is not null)
            ConfigurationErrors = errors;
    }
}

/// <summary>
/// Thrown when pipeline execution encounters an unrecoverable error.
/// </summary>
public sealed class PipelineExecutionException : ResiliencyException
{
    /// <summary>
    /// Gets or sets the unique identifier for this pipeline execution.
    /// </summary>
    public string? ExecutionId { get; set; }

    /// <summary>
    /// Gets or sets the list of policies that were applied during execution.
    /// </summary>
    public List<string>? AppliedPolicies { get; set; } = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PipelineExecutionException"/> class.
    /// </summary>
    public PipelineExecutionException()
        : this(null!, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PipelineExecutionException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    public PipelineExecutionException(string message)
        : this(message, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PipelineExecutionException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="innerException">The exception that is the cause of the current exception, or a null reference if no inner exception is specified.</param>
    public PipelineExecutionException(string message, Exception? innerException)
        : base(message, innerException, null, "Pipeline")
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PipelineExecutionException"/> class with the specified message, execution ID, and applied policies.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="executionId">The unique identifier for this pipeline execution.</param>
    /// <param name="appliedPolicies">The list of policies that were applied during execution.</param>
    public PipelineExecutionException(string message, string executionId, List<string>? appliedPolicies)
        : this(message, null, executionId, appliedPolicies)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PipelineExecutionException"/> class with the specified message, inner exception, execution ID, and applied policies.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that is the cause of the current exception.</param>
    /// <param name="executionId">The unique identifier for this pipeline execution.</param>
    /// <param name="appliedPolicies">The list of policies that were applied during execution.</param>
    public PipelineExecutionException(string message, Exception? innerException, string executionId, List<string>? appliedPolicies)
        : base(message, innerException, "", "Pipeline")
    {
        ExecutionId = executionId;
        AppliedPolicies = appliedPolicies;
    }
}
