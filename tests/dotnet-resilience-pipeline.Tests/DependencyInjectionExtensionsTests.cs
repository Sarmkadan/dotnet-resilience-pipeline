#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetResiliencePipeline.Configuration;
using DotNetResiliencePipeline.Data;
using DotNetResiliencePipeline.Domain.Policies;
using DotNetResiliencePipeline.Exceptions;
using DotNetResiliencePipeline.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using static DotNetResiliencePipeline.Configuration.DotnetResiliencePipelineOptions;

/// <summary>
/// Tests for the DependencyInjectionExtensions class.
/// </summary>
public sealed class DependencyInjectionExtensionsTests
{
    [Fact]
    public void AddResiliencePipeline_RegistersServices_Successfully()
    {
        var services = new ServiceCollection();

        // Register required dependency for ResiliencyPipelineService
        services.AddSingleton<ResiliencyPipelineService>();

        services.AddResiliencePipeline(builder =>
        {
            builder.AllowCustomOrder().WithTimeout("test-timeout", TimeSpan.FromSeconds(1));
        });

        var provider = services.BuildServiceProvider();

        provider.GetService<PolicyRepository>().Should().NotBeNull();
        provider.GetService<CircuitBreakerService>().Should().NotBeNull();
        provider.GetService<ResiliencyPipelineService>().Should().NotBeNull();
    }

    [Fact]
    public void AddResiliencePipeline_WithNullServices_ThrowsArgumentNullException()
    {
        IServiceCollection? services = null;

        Action act = () => services!.AddResiliencePipeline();

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void AddResiliencePipelineWithOptions_RegistersServices_Successfully()
    {
        var services = new ServiceCollection();

        // Register required dependency for ResiliencyPipelineService
        services.AddSingleton<ResiliencyPipelineService>();

        services.AddResiliencePipelineWithOptions(options =>
        {
            options.Timeout.TimeoutSeconds = 10;
            // Initialize other options to avoid potential null issues in ToPolicy
            options.CircuitBreaker = new CircuitBreakerOptions();
            options.Retry = new RetryOptions();
            options.Bulkhead = new BulkheadOptions();
            options.Fallback = new FallbackOptions();
        });

        var provider = services.BuildServiceProvider();

        provider.GetService<PolicyRepository>().Should().NotBeNull();
        provider.GetService<CircuitBreakerService>().Should().NotBeNull();
        provider.GetService<ResiliencyPipelineService>().Should().NotBeNull();
    }

    [Fact]
    public void AddResiliencePipelineWithOptions_WithNullServices_ThrowsArgumentNullException()
    {
        IServiceCollection? services = null;

        Action act = () => services!.AddResiliencePipelineWithOptions(_ => { });

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void AddResiliencePipelineTConfig_RegistersServices_Successfully()
    {
        var services = new ServiceCollection();
        var config = new object();

        // Register required dependency for ResiliencyPipelineService
        services.AddSingleton<ResiliencyPipelineService>();

        services.AddResiliencePipeline(config, (c, builder) =>
        {
            builder.AllowCustomOrder().WithTimeout("test-timeout", TimeSpan.FromSeconds(1));
        });

        var provider = services.BuildServiceProvider();

        provider.GetService<PolicyRepository>().Should().NotBeNull();
        provider.GetService<ResiliencyPipelineService>().Should().NotBeNull();
        provider.GetService<object>().Should().Be(config);
    }

    [Fact]
    public void AddPolicy_RegistersPolicy_Successfully()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ResiliencyPipelineService>(); // Need this for AddPolicy

        // Use a dummy policy type for testing
        var policy = new TestPolicy("test-policy");

        services.AddPolicy<TestPolicy>(_ => policy);

        var provider = services.BuildServiceProvider();
        var registeredPolicy = provider.GetService<TestPolicy>();

        registeredPolicy.Should().NotBeNull();
        registeredPolicy.Should().Be(policy);
    }

    [Fact]
    public async Task AddResiliencePipelineWithOptions_ConfigurationValues_ReachBulkheadPolicyAndCircuitBreakerService()
    {
        // Arrange
        var configuration = BuildResilienceConfiguration(
            ("Bulkhead:MaxQueueWaitTimeoutSeconds", "45"),
            ("CircuitBreaker:HalfOpenMaxProbes", "2"));

        var services = new ServiceCollection();
        services.Configure<DotnetResiliencePipelineOptions>(configuration.GetSection("DotnetResiliencePipeline"));
        services.AddResiliencePipelineWithOptions(_ => { });
        using var provider = services.BuildServiceProvider();

        // Act
        var pipeline = provider.GetRequiredService<ResiliencyPipelineService>();
        var bulkhead = pipeline.GetPolicyByName("default-bulkhead") as BulkheadPolicy;
        var circuitBreakerService = provider.GetRequiredService<CircuitBreakerService>();

        // Assert: the pipeline's bulkhead policy carries the configured queue wait
        bulkhead.Should().NotBeNull();
        bulkhead!.MaxQueueWaitTimeout.Should().Be(TimeSpan.FromSeconds(45));

        // Assert: two probes are admitted concurrently in half-open, a third is rejected
        var policy = new CircuitBreakerPolicy("cb-di-probes")
        {
            FailureThreshold = 1,
            OpenDuration = TimeSpan.Zero
        };
        policy.RecordFailure();
        policy.AttemptReset();

        var probeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probesStarted = 0;
        Func<CancellationToken, Task<int>> probe = async ct =>
        {
            Interlocked.Increment(ref probesStarted);
            await probeGate.Task.ConfigureAwait(false);
            return 1;
        };

        var admittedProbes = new List<Task<int>>
        {
            circuitBreakerService.ExecuteAsync(policy, probe),
            circuitBreakerService.ExecuteAsync(policy, probe)
        };

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref probesStarted) < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        Func<Task> thirdProbe = () => circuitBreakerService.ExecuteAsync(policy, probe);
        await thirdProbe.Should().ThrowAsync<CircuitBreakerOpenException>();

        probeGate.SetResult();
        await Task.WhenAll(admittedProbes);
    }

    [Fact]
    public void AddResiliencePipelineWithOptions_InvalidConfigurationValues_FailOptionsValidation()
    {
        // Arrange
        var configuration = BuildResilienceConfiguration(
            ("Bulkhead:MaxQueueWaitTimeoutSeconds", "0"),
            ("CircuitBreaker:HalfOpenMaxProbes", "0"));

        var services = new ServiceCollection();
        services.Configure<DotnetResiliencePipelineOptions>(configuration.GetSection("DotnetResiliencePipeline"));
        services.AddResiliencePipelineWithOptions(_ => { });
        using var provider = services.BuildServiceProvider();

        // Act
        Action act = () => _ = provider.GetRequiredService<IOptions<DotnetResiliencePipelineOptions>>().Value;

        // Assert
        act.Should().Throw<OptionsValidationException>();
    }

    private static IConfiguration BuildResilienceConfiguration(params (string Key, string Value)[] values)
    {
        var entries = values.ToDictionary(v => $"DotnetResiliencePipeline:{v.Key}", v => (string?)v.Value);
        return new ConfigurationBuilder()
            .AddInMemoryCollection(entries)
            .Build();
    }

    private class TestPolicy : ResiliencyPolicy
    {
        public TestPolicy(string name) : base(name) { }
    }
}
