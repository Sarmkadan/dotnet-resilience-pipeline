#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetResiliencePipeline.Domain;
using DotNetResiliencePipeline.Domain.Policies;
using DotNetResiliencePipeline.Formatters;
using FluentAssertions;
using Xunit;

namespace DotNetResiliencePipeline.Tests;

/// <summary>
/// Provides unit tests for the <see cref="MetricsExporter"/> class to verify JSON, CSV, and Prometheus metric export functionality.
/// </summary>
public sealed class MetricsExporterTests
{
    /// <summary>
    /// Creates a test <see cref="PipelineMetricsSnapshot"/> with configurable number of policies for testing export functionality.
    /// </summary>
    /// <param name="policies">The number of policies to include in the snapshot. Defaults to 2.</param>
    /// <returns>A configured <see cref="PipelineMetricsSnapshot"/> with sample metrics data.</returns>
    private static PipelineMetricsSnapshot BuildSnapshot(int policies = 2) =>
        new PipelineMetricsSnapshot
        {
            TotalExecutions = 1000,
            SuccessfulExecutions = 950,
            FailedExecutions = 50,
            SuccessRate = 95.0,
            RetryCount = 30,
            CircuitBreakerTrips = 2,
            TimeoutCount = 5,
            PolicySnapshots = Enumerable.Range(0, policies).Select(i =>
                new PolicySnapshot
                {
                    PolicyId = $"id-{i}",
                    PolicyName = $"policy-{i}",
                    PolicyType = i == 0 ? nameof(CircuitBreakerPolicy) : nameof(RetryPolicy),
                    IsEnabled = true,
                    TotalExecutions = 500,
                    SuccessfulExecutions = 475,
                    FailedExecutions = 25,
                    SuccessRate = 95.0,
                    SnapshotTime = DateTime.UtcNow,
                    Metadata = i == 0
                        ? new Dictionary<string, object> { { "CircuitState", "Closed" } }
                        : null
                }).ToList()
        };

    // ─── JSON ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Tests that exporting a valid metrics snapshot produces non-empty JSON output containing expected fields.
    /// </summary>
    [Fact]
    public void ExportJson_ValidSnapshot_ProducesValidJson()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshot();

        var json = exporter.ExportJson(snapshot);

        json.Should().NotBeNullOrWhiteSpace();
        json.Should().Contain("\"successRate\"");
        json.Should().Contain("\"totalExecutions\"");
    }

    /// <summary>
    /// Tests that JSON export includes all pipeline-level counters like retry count, circuit breaker trips, and timeout count.
    /// </summary>
    [Fact]
    public void ExportJson_IncludesAllPipelineLevelCounters()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshot();

        var json = exporter.ExportJson(snapshot);

        json.Should().Contain("\"retryCount\"");
        json.Should().Contain("\"circuitBreakerTrips\"");
        json.Should().Contain("\"timeoutCount\"");
    }

    /// <summary>
    /// Tests that passing null to JSON export method throws <see cref="ArgumentNullException"/>.
    /// </summary>
    [Fact]
    public void ExportJson_NullSnapshot_ThrowsArgumentNullException()
    {
        var exporter = new MetricsExporter();

        Action act = () => exporter.ExportJson(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    // ─── CSV ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Tests that CSV export for a valid snapshot includes the required header row with column names.
    /// </summary>
    [Fact]
    public void ExportCsv_ValidSnapshot_HasHeaderRow()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshot();

        var csv = exporter.ExportCsv(snapshot);

        csv.Should().StartWith("PolicyId,PolicyName,PolicyType");
    }

    /// <summary>
    /// Tests that CSV export with two policies produces three lines (1 header + 2 data rows).
    /// </summary>
    /// <param name="policies">Number of policies in the snapshot.</param>
    [Fact]
    public void ExportCsv_TwoPolicies_ProducesThreeLines()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshot(policies: 2);

        var lines = exporter.ExportCsv(snapshot)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // 1 header + 2 data rows
        lines.Should().HaveCount(3);
    }

    /// <summary>
    /// Tests that CSV export includes the success rate value in the output.
    /// </summary>
    [Fact]
    public void ExportCsv_SuccessRateIncluded()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshot(policies: 1);

        var csv = exporter.ExportCsv(snapshot);

        csv.Should().Contain("95.0000");
    }

    // ─── Prometheus ───────────────────────────────────────────────────────────

    /// <summary>
    /// Tests that Prometheus export includes pipeline-level metrics like total executions, success rate, and circuit breaker trips.
    /// </summary>
    [Fact]
    public void ExportPrometheus_ContainsPipelineLevelMetrics()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshot();

        var prom = exporter.ExportPrometheus(snapshot);

        prom.Should().Contain("resilience_pipeline_executions_total");
        prom.Should().Contain("resilience_pipeline_success_rate");
        prom.Should().Contain("resilience_pipeline_circuit_breaker_trips_total");
    }

    /// <summary>
    /// Tests that Prometheus export includes per-policy metrics with policy names as labels.
    /// </summary>
    [Fact]
    public void ExportPrometheus_ContainsPerPolicyMetrics()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshot();

        var prom = exporter.ExportPrometheus(snapshot);

        prom.Should().Contain("resilience_policy_executions_total");
        prom.Should().Contain("policy_name=\"policy-0\"");
    }

    /// <summary>
    /// Tests that Prometheus export includes circuit breaker state gauge metrics.
    /// </summary>
    [Fact]
    public void ExportPrometheus_CircuitBreakerStateGaugeIncluded()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshot();

        var prom = exporter.ExportPrometheus(snapshot);

        prom.Should().Contain("resilience_circuit_breaker_state");
    }

    /// <summary>
    /// Tests that passing null to Prometheus export method throws <see cref="ArgumentNullException"/>.
    /// </summary>
    [Fact]
    public void ExportPrometheus_NullSnapshot_ThrowsArgumentNullException()
    {
        var exporter = new MetricsExporter();

        Action act = () => exporter.ExportPrometheus(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    /// <summary>
    /// Tests that Prometheus sample values use '.' as the decimal separator under the de-DE culture and contain no ','.
    /// </summary>
    [Fact]
    public void ExportPrometheus_DeDeCulture_SampleValuesUseDotDecimalSeparator()
    {
        var originalCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            // Guard: if culture data is unavailable the fallback would make this test pass without proving anything.
            System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator.Should().Be(",");

            var exporter = new MetricsExporter();
            var snapshot = BuildSnapshotWithSuccessRate(99.5);

            var prom = exporter.ExportPrometheus(snapshot);

            prom.Should().Contain("resilience_pipeline_success_rate 99.5 ");
            prom.Should().Contain("} 99.5000 ");

            var sampleValues = prom
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.StartsWith('#'))
                .Select(ExtractSampleValue)
                .ToList();

            sampleValues.Should().NotBeEmpty();
            sampleValues.Should().OnlyContain(v => !v.Contains(','));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = originalCulture;
        }
    }

    /// <summary>
    /// Tests that a policy name containing a double quote is escaped in Prometheus label values.
    /// </summary>
    [Fact]
    public void ExportPrometheus_PolicyNameWithQuote_IsEscaped()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshotWithPolicy(policyName: "say \"hi\"");

        var prom = exporter.ExportPrometheus(snapshot);

        prom.Should().Contain("policy_name=\"say \\\"hi\\\"\"");
        prom.Should().NotContain("policy_name=\"say \"hi\"\"");
    }

    /// <summary>
    /// Tests that a policy identifier containing a double quote is escaped in Prometheus label values.
    /// </summary>
    [Fact]
    public void ExportPrometheus_PolicyIdWithQuote_IsEscaped()
    {
        var exporter = new MetricsExporter();
        var snapshot = BuildSnapshotWithPolicy(policyId: "id\"x");

        var prom = exporter.ExportPrometheus(snapshot);

        prom.Should().Contain("policy_id=\"id\\\"x\"");
    }

    /// <summary>
    /// Builds a snapshot with one circuit breaker policy and the given success rate for both pipeline and policy levels.
    /// </summary>
    /// <param name="successRate">Success rate (0–100) assigned to the pipeline and the policy.</param>
    /// <returns>A configured <see cref="PipelineMetricsSnapshot"/>.</returns>
    private static PipelineMetricsSnapshot BuildSnapshotWithSuccessRate(double successRate) =>
        BuildSnapshotWithPolicy(successRate: successRate);

    /// <summary>
    /// Builds a snapshot containing one circuit breaker policy with the given identifiers and success rate.
    /// </summary>
    /// <param name="policyId">Policy identifier written into the label set.</param>
    /// <param name="policyName">Policy name written into the label set.</param>
    /// <param name="successRate">Success rate (0–100) assigned to the pipeline and the policy.</param>
    /// <returns>A configured <see cref="PipelineMetricsSnapshot"/>.</returns>
    private static PipelineMetricsSnapshot BuildSnapshotWithPolicy(
        string policyId = "id-0", string policyName = "policy-0", double successRate = 95.0) =>
        new PipelineMetricsSnapshot
        {
            TotalExecutions = 1000,
            SuccessfulExecutions = 995,
            FailedExecutions = 5,
            SuccessRate = successRate,
            RetryCount = 30,
            CircuitBreakerTrips = 2,
            TimeoutCount = 5,
            PolicySnapshots = new List<PolicySnapshot>
            {
                new PolicySnapshot
                {
                    PolicyId = policyId,
                    PolicyName = policyName,
                    PolicyType = nameof(CircuitBreakerPolicy),
                    IsEnabled = true,
                    TotalExecutions = 500,
                    SuccessfulExecutions = 497,
                    FailedExecutions = 3,
                    SuccessRate = successRate,
                    SnapshotTime = DateTime.UtcNow,
                    Metadata = new Dictionary<string, object> { { "CircuitState", "Closed" } }
                }
            }
        };

    /// <summary>
    /// Extracts the sample value token from a Prometheus sample line, skipping the label set and taking the first token after it.
    /// </summary>
    /// <param name="line">A non-comment sample line in the form <c>name{labels} value [timestamp]</c>.</param>
    /// <returns>The raw value token as written by the exporter.</returns>
    private static string ExtractSampleValue(string line)
    {
        var afterLabels = line.Contains('}')
            ? line[(line.LastIndexOf('}') + 1)..]
            : line[(line.IndexOf(' ') + 1)..];
        return afterLabels.Trim().Split(' ')[0];
    }
}
