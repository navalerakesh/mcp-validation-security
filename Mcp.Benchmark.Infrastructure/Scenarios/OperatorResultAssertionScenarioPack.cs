using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Infrastructure.Scenarios;

public sealed class OperatorResultAssertionScenarioPack : IValidationScenarioPack
{
    private readonly IReadOnlyList<IValidationScenario> _scenarios;

    public OperatorResultAssertionScenarioPack(ToolTestingConfig configuration)
    {
        _scenarios = ToolScenarioInputs.CaptureScenarios(configuration)
            .Where(item => item.Value.ResultAssertion != null).OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => (IValidationScenario)new AssertionScenario(item.Key)).ToArray();
    }

    public ValidationPackDescriptor Descriptor => new()
    {
        Key = new("scenario-pack/operator-result-assertions"), Kind = ValidationPackKind.ScenarioPack,
        Revision = new(OperatorResultAssertions.Revision), DisplayName = "Operator result assertions",
        Stability = ValidationStability.Stable, Lane = EvaluationLane.Baseline
    };

    public ValidationApplicability Applicability => new();
    public IReadOnlyList<IValidationScenario> GetScenarios() => _scenarios;

    private sealed class AssertionScenario(string toolName) : IValidationScenario
    {
        public ValidationScenarioDescriptor Descriptor => new()
        {
            Key = new(OperatorResultAssertions.Scope(toolName)), Revision = new(OperatorResultAssertions.Revision),
            DisplayName = $"Operator result assertion: {toolName}", LayerKey = OperatorResultAssertions.LayerId,
            Stability = ValidationStability.Stable, Lane = EvaluationLane.Baseline, MutatesState = false
        };

        public Task<ValidationScenarioExecutionResult> ExecuteAsync(ValidationScenarioContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matches = context.ValidationResult.ToolValidation?.ToolResults
                .Where(tool => string.Equals(tool.ToolName, toolName, StringComparison.Ordinal)).Take(2).ToArray() ?? [];
            var tool = matches.Length == 1 ? matches[0] : null;
            var coverage = tool?.ResultAssertion;
            if (coverage == null || coverage.LayerId != OperatorResultAssertions.LayerId || coverage.Scope != Descriptor.Key.Value)
                coverage = OperatorResultAssertions.Incomplete(toolName, tool?.Status ??
                    (context.ValidationResult.ToolValidation?.Status is TestStatus.AuthRequired or TestStatus.Cancelled or TestStatus.Error
                        ? context.ValidationResult.ToolValidation.Status : null),
                    matches.Length > 1 ? "the selected tool's observation identity is ambiguous." : null);
            if (coverage.Outcome is (ValidationOutcome.Succeeded or ValidationOutcome.Failed) &&
                (tool is not { ExecutionSuccessful: true, ReadOnlyHint: true } || tool.DestructiveHint == true))
                coverage = OperatorResultAssertions.Incomplete(toolName, tool?.Status, "no admitted read-only completed operation supports this assertion.");
            var status = coverage.Outcome switch
            {
                ValidationOutcome.Succeeded => TestStatus.Passed,
                ValidationOutcome.Failed => TestStatus.Failed,
                ValidationOutcome.AuthRequired => TestStatus.AuthRequired,
                ValidationOutcome.Cancelled => TestStatus.Cancelled,
                _ => TestStatus.Inconclusive
            };
            return Task.FromResult(new ValidationScenarioExecutionResult
            {
                Scenario = new()
                {
                    ScenarioId = Descriptor.Key.Value, DisplayName = Descriptor.DisplayName,
                    Status = status, Summary = coverage.Reason
                },
                Coverage = [coverage],
                Observations = [new()
                {
                    Id = $"{Descriptor.Key.Value}/observation", LayerId = OperatorResultAssertions.LayerId,
                    Component = toolName, ScenarioId = Descriptor.Key.Value, ObservationKind = "operator-result-assertion",
                    Lane = EvaluationLane.Baseline, Origin = EvidenceOrigin.DeterministicObservation,
                    ProbeContexts = coverage.ProbeContext is { } probe ? [probe] : [],
                    Metadata = new(StringComparer.Ordinal)
                    {
                        ["method"] = ValidationConstants.Methods.ToolsCall,
                        ["assertionRevision"] = OperatorResultAssertions.Revision,
                        ["outcome"] = coverage.Outcome.ToString()
                    }
                }]
            });
        }
    }
}
