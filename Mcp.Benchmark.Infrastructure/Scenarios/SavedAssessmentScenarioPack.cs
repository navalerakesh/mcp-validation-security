using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Infrastructure.Scenarios;

public sealed class SavedAssessmentScenarioPack(ToolTestingConfig configuration) : IValidationScenarioPack
{
    public ValidationPackDescriptor Descriptor => new()
    {
        Key = new("scenario-pack/saved-assessment"), Kind = ValidationPackKind.ScenarioPack,
        Revision = new(SavedAssessmentPlans.Revision), DisplayName = "Saved assessment cases",
        Stability = ValidationStability.Stable, Lane = EvaluationLane.Baseline
    };
    public ValidationApplicability Applicability => new();
    public IReadOnlyList<IValidationScenario> GetScenarios() =>
        SavedAssessmentPlans.Capture(configuration).Select(item => (IValidationScenario)new CaseScenario(item)).ToArray();

    internal static ValidationScenarioExecutionResult Project(ValidationScenarioDescriptor descriptor, ValidationResult result, bool cancelled)
    {
        var evidence = result.ToolValidation?.AssessmentCases?.SingleOrDefault(item => item.Scope == descriptor.Key.Value);
        var outcome = evidence == null ? (cancelled ? ValidationOutcome.Cancelled : ValidationOutcome.Inconclusive)
            : SavedAssessmentPlans.EffectiveOutcome(evidence);
        var summary = (evidence?.Summary ?? "Case did not produce completed evidence.") +
            $" Recorded effect: {evidence?.Effect ?? "not-dispatched"}." +
            (evidence?.OutstandingCleanup == true ? " Cleanup remains outstanding; recovery requires separate approval." : "");
        var mapped = ValidationCoverageFactory.FromOutcome(SavedAssessmentPlans.LayerId, descriptor.Key.Value, outcome);
        return new()
        {
            Scenario = new()
            {
                ScenarioId = descriptor.Key.Value, DisplayName = descriptor.DisplayName, Summary = summary,
                Status = outcome == ValidationOutcome.Succeeded ? TestStatus.Passed :
                    outcome == ValidationOutcome.Failed ? TestStatus.Failed : outcome == ValidationOutcome.Cancelled ? TestStatus.Cancelled :
                    outcome == ValidationOutcome.AuthRequired ? TestStatus.AuthRequired : TestStatus.Inconclusive
            },
            Coverage = [new()
            {
                LayerId = SavedAssessmentPlans.LayerId, Scope = descriptor.Key.Value, Status = mapped.Status,
                ObservedOutcome = outcome, Blocker = mapped.Blocker, Confidence = mapped.Confidence, Reason = summary,
                Lane = EvaluationLane.Baseline, Origin = EvidenceOrigin.DeterministicObservation
            }],
            Observations = [new()
            {
                Id = descriptor.Key.Value + "/observation", ScenarioId = descriptor.Key.Value, LayerId = SavedAssessmentPlans.LayerId,
                Component = descriptor.Key.Value,
                ObservationKind = "saved-assessment-case", Lane = EvaluationLane.Baseline, Origin = EvidenceOrigin.DeterministicObservation,
                Metadata = new(StringComparer.Ordinal)
                {
                    ["revision"] = SavedAssessmentPlans.Revision, ["effect"] = evidence?.Effect ?? "not-dispatched",
                    ["outstandingCleanup"] = (evidence?.OutstandingCleanup == true).ToString()
                }
            }]
        };
    }

    private sealed class CaseScenario(CapturedAssessmentCase item) : IValidationScenario
    {
        public ValidationScenarioDescriptor Descriptor => new()
        {
            Key = new(SavedAssessmentPlans.Scope(item.Id)), Revision = new(SavedAssessmentPlans.Revision),
            DisplayName = $"Saved assessment case: {item.Id}", LayerKey = SavedAssessmentPlans.LayerId,
            Lane = EvaluationLane.Baseline, Stability = ValidationStability.Stable,
            MutatesState = item.Operation is AssessmentOperation.Create or AssessmentOperation.Update or AssessmentOperation.Cleanup
        };
        public Task<ValidationScenarioExecutionResult> ExecuteAsync(ValidationScenarioContext context, CancellationToken cancellationToken) =>
            Task.FromResult(Project(Descriptor, context.ValidationResult, cancellationToken.IsCancellationRequested));
    }
}
