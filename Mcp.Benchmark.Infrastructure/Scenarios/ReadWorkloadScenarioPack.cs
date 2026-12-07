using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Infrastructure.Scenarios;

public sealed class ReadWorkloadScenarioPack(CapturedReadWorkload workload) : IValidationScenarioPack
{
    public ValidationPackDescriptor Descriptor => new()
    {
        Key = new("scenario-pack/read-workload"),
        Kind = ValidationPackKind.ScenarioPack,
        Revision = new(ReadOperationWorkloads.Revision),
        DisplayName = "Explicit read workload",
        Stability = ValidationStability.Stable,
        Lane = EvaluationLane.Baseline
    };
    public ValidationApplicability Applicability => new();
    public IReadOnlyList<IValidationScenario> GetScenarios() => [new ReadScenario(workload)];

    internal static ValidationScenarioExecutionResult Project(ValidationScenarioDescriptor descriptor, ValidationResult result, bool cancelled)
    {
        var performance = result.PerformanceTesting;
        var observed = performance?.ReadWorkload;
        var bound = observed != null && ReadOperationWorkloads.Scope(observed.Name, observed.ToolName) == descriptor.Key.Value;
        var outcome = !bound ? cancelled ? ValidationOutcome.Cancelled : ValidationOutcome.Inconclusive :
            ReadOperationWorkloads.EffectiveOutcome(performance!);
        var mapped = ValidationCoverageFactory.FromOutcome(ReadOperationWorkloads.LayerId, descriptor.Key.Value, outcome);
        var reason = !bound ? "The selected read workload did not produce bound measurement evidence."
            : performance!.Status == TestStatus.Passed && outcome != ValidationOutcome.Succeeded
                ? "Recorded workload success lacks complete, consistent measurement evidence." : performance.Message;
        return new()
        {
            Scenario = new()
            {
                ScenarioId = descriptor.Key.Value,
                DisplayName = descriptor.DisplayName,
                Summary = reason,
                Status = outcome switch
                {
                    ValidationOutcome.Succeeded => TestStatus.Passed,
                    ValidationOutcome.Failed => TestStatus.Failed,
                    ValidationOutcome.Error => TestStatus.Error,
                    ValidationOutcome.Cancelled => TestStatus.Cancelled,
                    ValidationOutcome.AuthRequired => TestStatus.AuthRequired,
                    _ => TestStatus.Inconclusive
                }
            },
            Coverage = [new()
            {
                LayerId = ReadOperationWorkloads.LayerId, Scope = descriptor.Key.Value, Status = mapped.Status,
                ObservedOutcome = outcome, Blocker = mapped.Blocker, Confidence = mapped.Confidence, Reason = reason,
                Lane = EvaluationLane.Baseline, Origin = EvidenceOrigin.DeterministicObservation
            }],
            Observations = [new()
            {
                Id = descriptor.Key.Value + "/observation", ScenarioId = descriptor.Key.Value,
                LayerId = ReadOperationWorkloads.LayerId, Component = observed?.ToolName ?? descriptor.Key.Value,
                ObservationKind = "read-workload", Lane = EvaluationLane.Baseline, Origin = EvidenceOrigin.DeterministicObservation,
                Metadata = new(StringComparer.Ordinal)
                {
                    ["revision"] = ReadOperationWorkloads.Revision,
                    ["termination"] = bound ? observed!.Termination : "not-observed",
                    ["population"] = "measured-read-response-latencies",
                    ["warmupIncluded"] = "false",
                    ["targetTelemetry"] = "not-collected",
                    ["generatorSaturation"] = "not-measured"
                }
            }]
        };
    }

    private sealed class ReadScenario(CapturedReadWorkload planned) : IValidationScenario
    {
        public ValidationScenarioDescriptor Descriptor => new()
        {
            Key = new(ReadOperationWorkloads.Scope(planned.Name, planned.ToolName)),
            Revision = new(ReadOperationWorkloads.Revision),
            DisplayName = $"Read-operation workload: {planned.Name}",
            LayerKey = ReadOperationWorkloads.LayerId,
            Lane = EvaluationLane.Baseline,
            Stability = ValidationStability.Stable,
            MutatesState = false
        };
        public Task<ValidationScenarioExecutionResult> ExecuteAsync(ValidationScenarioContext context, CancellationToken cancellationToken) =>
            Task.FromResult(Project(Descriptor, context.ValidationResult, cancellationToken.IsCancellationRequested));
    }
}
