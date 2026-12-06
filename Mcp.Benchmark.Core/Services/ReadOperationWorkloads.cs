using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.Core.Services;

public static class ReadOperationWorkloads
{
    public const int MaximumNameCharacters = 128;
    public const string LayerId = "performance-read-workload";
    public const string Revision = "1.0.0";

    public static string Scope(string name, string toolName) => ValidationEvidenceIdBuilder.ForClaim(LayerId, name, toolName);

    public static bool IsWorkloadClaim(AssuranceClaim claim) =>
        claim.Authority == AssuranceAuthority.ProviderPolicy && claim.Dimension == AssuranceDimension.Operations &&
        claim.Metadata.GetValueOrDefault("layerId") == LayerId;

    public static ValidationOutcome EffectiveOutcome(PerformanceTestResult performance)
    {
        if (performance.ReadWorkload is not { } workload) return ValidationOutcome.Inconclusive;
        if (performance.Status == TestStatus.Failed)
        {
            var observed = performance.LoadTesting;
            var latencyBreach = observed != null && observed.TotalRequests > 0 &&
                observed.SuccessfulRequests == workload.RequestedMeasurements &&
                observed.TotalRequests == workload.RequestedMeasurements &&
                observed.TimingSampleCount == workload.RequestedMeasurements &&
                workload.ResponseTimeThresholdMs > 0 && double.IsFinite(observed.AverageResponseTimeMs) &&
                observed.AverageResponseTimeMs > workload.ResponseTimeThresholdMs;
            return observed?.FailedRequests > 0 || workload.Warmup?.FailedRequests > 0 || latencyBreach
                ? ValidationOutcome.Failed : ValidationOutcome.Inconclusive;
        }
        if (performance.Status != TestStatus.Passed)
            return performance.Status switch
            {
                TestStatus.Error => ValidationOutcome.Error,
                TestStatus.Cancelled => ValidationOutcome.Cancelled,
                TestStatus.AuthRequired => ValidationOutcome.AuthRequired,
                _ => ValidationOutcome.Inconclusive
            };
        if (performance.LoadTesting is not { } measured || workload.Warmup is not { } warmup)
            return ValidationOutcome.Inconclusive;
        return performance.MeasurementDisposition == PerformanceMeasurementDisposition.Captured &&
            workload.Termination == "count-completed" && workload.RequestedMeasurements > 0 &&
            workload.RequestedWarmups >= 0 && workload.ResponseTimeThresholdMs > 0 &&
            measured.TotalRequests == workload.RequestedMeasurements && measured.SuccessfulRequests == workload.RequestedMeasurements &&
            measured.FailedRequests == 0 && measured.TimingSampleCount == workload.RequestedMeasurements &&
            warmup.TotalRequests == workload.RequestedWarmups && warmup.SuccessfulRequests == workload.RequestedWarmups &&
            warmup.FailedRequests == 0 && workload.UnconfirmedMeasurements == 0 && workload.UnstartedMeasurements == 0 &&
            workload.AssertionFailures == 0 && workload.WarmupAssertionFailures == 0 &&
            measured.ObservationDurationMs is { } duration && double.IsFinite(duration) && duration > 0 &&
            double.IsFinite(measured.AverageResponseTimeMs) && measured.AverageResponseTimeMs >= 0 &&
            measured.AverageResponseTimeMs <= workload.ResponseTimeThresholdMs
                ? ValidationOutcome.Succeeded : ValidationOutcome.Inconclusive;
    }
    public static IReadOnlyList<string> GetConfigurationErrors(PerformanceTestingConfig configuration)
    {
        if (configuration.CustomScenarios is { Count: 0 }) return [];
        if (configuration.CustomScenarios is not { Count: 1 } scenarios || scenarios[0] is not { } scenario)
            return ["PerformanceTesting.CustomScenarios supports exactly one explicitly selected read workload, or an empty list for catalog measurements."];
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(scenario.Name) || scenario.Name.Length > MaximumNameCharacters || scenario.Name.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(scenario.Target) || scenario.Target.Length > ToolScenarioInputs.MaximumToolNameCharacters)
            errors.Add("PerformanceTesting.CustomScenarios requires a bounded name and an exact ToolTesting.CustomScenarios tool name as its target.");
        if (scenario.Parameters is not { Count: 0 })
            errors.Add("Read workload parameters must be empty; supply arguments once in the referenced ToolTesting.CustomScenarios entry.");
        if (scenario.RequestCount is < 1 or > ExecutionPolicyDefaults.MaximumRequests ||
            scenario.WarmupRequests < 0 ||
            (long)scenario.RequestCount + scenario.WarmupRequests > ExecutionPolicyDefaults.MaximumRequests)
            errors.Add("Measured and warm-up read requests must fit the execution request limit, with at least one measured request.");
        if (scenario.ConcurrentUsers is < 1 or > ExecutionPolicyDefaults.MaximumConcurrency)
            errors.Add("Read workload concurrency must fit the execution concurrency limit.");
        if (configuration.LoadTestDurationSeconds == null)
            errors.Add("Set PerformanceTesting.LoadTestDurationSeconds to bound the entire read workload, including warm-up.");
        return errors;
    }

    public static CapturedReadWorkload? Capture(PerformanceTestingConfig configuration, ToolTestingConfig tools)
    {
        configuration.ValidateSupportedWorkload();
        if (!configuration.HasReadWorkload) return null;
        if (!tools.TestToolDiscovery || !tools.TestToolExecution)
            throw new ArgumentException("A read workload requires tool discovery and execution to be enabled.");
        if (tools.AssessmentPlan != null)
            throw new ArgumentException("A read workload references literal custom tool inputs, not saved-plan bindings.");
        var scenario = configuration.CustomScenarios[0];
        var inputs = ToolScenarioInputs.CaptureScenarios(tools);
        if (!inputs.TryGetValue(scenario.Target, out var input))
            throw new ArgumentException("The read workload target must name an explicitly configured ToolTesting.CustomScenarios entry.");
        if (input.ResultAssertion == null)
            throw new ArgumentException("The read workload requires an explicit scalar result assertion on its referenced tool scenario; functional admission must establish a read-only operation before any workload calls.");
        if (input.ClientInputRounds.Count > 0)
            throw new ArgumentException("Read workloads do not admit synthetic client-input exchanges.");
        return new(scenario.Name, scenario.Target, scenario.RequestCount, scenario.WarmupRequests,
            scenario.ConcurrentUsers, configuration.LoadTestDurationSeconds!.Value, configuration.ResponseTimeThresholdMs, input);
    }
}

public sealed record CapturedReadWorkload(string Name, string ToolName, int Requests, int WarmupRequests,
    int Concurrency, int DeadlineSeconds, int ResponseTimeThresholdMs, CapturedToolScenario Input);
