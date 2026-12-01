using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Constants;
using System.Text.Json;

namespace Mcp.Benchmark.Core.Services;

public static class OfficialConformanceReconciler
{
    public static OfficialConformanceReconciliationResult Reconcile(
        OfficialConformanceAssessment assessment,
        IReadOnlyList<AssuranceClaim>? nativeClaims)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        if (nativeClaims == null)
        {
            return OfficialConformanceReconciliationResult.Empty;
        }

        var nativeFailures = nativeClaims
            .Where(claim => claim.Outcome is AssuranceClaimOutcome.ReviewRequired or AssuranceClaimOutcome.Violated or AssuranceClaimOutcome.Error)
            .Select(claim => (Claim: claim, RuleId: claim.Metadata.GetValueOrDefault("ruleId")))
            .Where(item => !string.IsNullOrWhiteSpace(item.RuleId))
            .GroupBy(item => item.RuleId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Claim)
                .OrderBy(claim => claim.ClaimId, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        var conflicts = new List<OfficialConformanceConflict>();
        var decisions = new List<DecisionRecord>();

        foreach (var scenario in assessment.Scenarios)
        {
            foreach (var check in scenario.Checks.Where(check => check.Status == OfficialConformanceCheckStatus.Success))
            {
                if (!nativeFailures.TryGetValue(check.Id, out var matchingFailures))
                {
                    continue;
                }

                var officialEvidenceId = OfficialConformanceContract.GetCheckEvidenceId(scenario.ScenarioId, check.Id, check.SourceIndex);
                var conflictId = check.SourceIndex.HasValue
                    ? $"evidence-conflict/{officialEvidenceId}"
                    : $"evidence-conflict/{scenario.ScenarioId}/{check.Id}";
                var nativeClaimIds = matchingFailures.Select(claim => claim.ClaimId)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var relatedEvidence = matchingFailures.SelectMany(claim => claim.EvidenceIds)
                    .Append(officialEvidenceId)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(value => value, StringComparer.Ordinal)
                    .ToArray();
                conflicts.Add(new OfficialConformanceConflict
                {
                    ConflictId = conflictId,
                    Component = scenario.ScenarioId,
                    Summary = $"Official check '{check.Id}' succeeded while native claim(s) '{string.Join("', '", nativeClaimIds)}' require review or rejection.",
                    EvidenceIds = relatedEvidence
                });
                decisions.Add(new DecisionRecord
                {
                    DecisionId = $"external:{conflictId}",
                    RelatedEvidenceIds = relatedEvidence,
                    RuleId = check.Id,
                    RuleRevision = assessment.RequirementSet.Revision,
                    Lane = EvaluationLane.ExternalConformance,
                    Authority = ValidationRuleSource.Spec,
                    Origin = EvidenceOrigin.ExternalConformanceCheck,
                    Gate = GateOutcome.ReviewRequired,
                    Severity = ValidationFindingSeverity.High,
                    Category = "EvidenceConflict",
                    Component = scenario.ScenarioId,
                    Summary = "Official conformance and native validation evidence disagree; manual review is required.",
                    SpecReference = check.SpecReferences.Select(reference => reference.Url).FirstOrDefault(url => !string.IsNullOrWhiteSpace(url)),
                    ImpactAreas = [ImpactArea.CoverageIntegrity, ImpactArea.ProtocolInteroperability],
                    Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["officialCheckId"] = check.Id,
                        ["nativeClaimId"] = nativeClaimIds[0],
                        ["nativeClaimIds"] = JsonSerializer.Serialize(nativeClaimIds)
                    }
                });
            }
        }

        return new OfficialConformanceReconciliationResult(
            conflicts.OrderBy(conflict => conflict.ConflictId, StringComparer.Ordinal).ToArray(),
            decisions.OrderBy(decision => decision.DecisionId, StringComparer.Ordinal).ToArray());
    }
}

public sealed record OfficialConformanceReconciliationResult(
    IReadOnlyList<OfficialConformanceConflict> Conflicts,
    IReadOnlyList<DecisionRecord> Decisions)
{
    public static OfficialConformanceReconciliationResult Empty { get; } = new(
        Array.Empty<OfficialConformanceConflict>(),
        Array.Empty<DecisionRecord>());
}