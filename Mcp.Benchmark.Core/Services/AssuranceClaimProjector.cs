using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Utilities;
using System.Globalization;
using System.Text.Json;

namespace Mcp.Benchmark.Core.Services;

public static class AssuranceClaimProjector
{
    // The retained-assessment reader uses this historical ambiguity check. New
    // projections below use exact v2 identities; changing reader admission needs migration.
    internal static string GetExternalCheckClaimId(string scenarioId, string checkId, int? sourceIndex) => sourceIndex is { } index
        ? $"official:{LegacyClaimToken(scenarioId)}:check:{index}"
        : $"official:{LegacyClaimToken(scenarioId)}:{LegacyClaimToken(checkId)}";

    private static string LegacyClaimToken(string? value) => string.IsNullOrWhiteSpace(value)
        ? "unknown"
        : new string(value.Trim().ToLowerInvariant().Select(character => char.IsLetterOrDigit(character) ? character : '-').ToArray()).Trim('-');

    public static IReadOnlyList<AssuranceClaim> Project(ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var claims = new List<AssuranceClaim>();
        ProjectProtocolViolations(result, claims);
        ProjectStructuredFindings(result, claims);
        ProjectSecurityVulnerabilities(result, claims);
        ProjectAttackOutcomes(result, claims);
        ProjectCoverage(result, claims);
        ProjectExternalConformance(result, claims);
        ProjectExtensions(result, claims);
        ProjectClientCompatibility(result, claims);
        return claims
            .GroupBy(claim => claim.ClaimId, StringComparer.Ordinal)
            .Select(MergeObservations)
            .OrderBy(claim => claim.ClaimId, StringComparer.Ordinal)
            .ToArray();
    }

    private static void ProjectProtocolViolations(ValidationResult result, ICollection<AssuranceClaim> claims)
    {
        foreach (var violation in result.ProtocolCompliance?.Violations ?? [])
        {
            var claimId = string.IsNullOrWhiteSpace(violation.CheckId)
                ? ValidationEvidenceIdBuilder.ForClaim("protocol", violation.Category, violation.Rule, violation.SpecReference)
                : ValidationEvidenceIdBuilder.ForClaim("protocol", violation.CheckId, violation.Category);
            claims.Add(new AssuranceClaim
            {
                ClaimId = claimId,
                Subject = string.IsNullOrWhiteSpace(violation.Category) ? "protocol" : violation.Category,
                Dimension = AssuranceDimension.CoreProtocol,
                RequirementLevel = ResolveProtocolRequirement(violation.Requirement, violation.RequirementRevision, violation.SpecReference),
                Authority = AssuranceAuthority.OfficialSpecification,
                Source = new AssuranceSourceReference
                {
                    Uri = violation.SpecReference,
                    Revision = violation.RequirementRevision ?? "unknown"
                },
                Outcome = AssuranceClaimOutcome.Violated,
                Confidence = EvidenceConfidenceLevel.High,
                EvidenceIds = string.IsNullOrWhiteSpace(violation.CheckId)
                    ? [ValidationEvidenceIdBuilder.ForComplianceViolation(violation)]
                    : [ValidationEvidenceIdBuilder.ForComplianceViolation(violation), $"protocol/{violation.CheckId}"],
                Summary = violation.Description,
                Remediation = violation.Recommendation,
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ruleId"] = string.IsNullOrWhiteSpace(violation.CheckId) ? claimId : violation.CheckId,
                    ["severity"] = violation.Severity.ToString()
                }
            });
        }
    }

    private static void ProjectStructuredFindings(ValidationResult result, ICollection<AssuranceClaim> claims)
    {
        AddFindings(result.ProtocolCompliance?.Findings, AssuranceDimension.CoreProtocol);
        AddFindings(result.ToolValidation?.Findings, AssuranceDimension.CapabilityContract);
        AddFindings(result.ToolValidation?.AiReadinessFindings, AssuranceDimension.CapabilityContract);
        AddFindings(result.ToolValidation?.AuthenticationSecurity?.StructuredFindings, AssuranceDimension.Security);
        AddFindings(result.ToolValidation?.ToolResults.SelectMany(tool => tool.Findings), AssuranceDimension.CapabilityContract);
        AddFindings(result.ResourceTesting?.Findings, AssuranceDimension.CapabilityContract);
        AddFindings(result.ResourceTesting?.ResourceResults.SelectMany(resource => resource.Findings), AssuranceDimension.CapabilityContract);
        AddFindings(result.PromptTesting?.Findings, AssuranceDimension.CapabilityContract);
        AddFindings(result.PromptTesting?.PromptResults.SelectMany(prompt => prompt.Findings), AssuranceDimension.CapabilityContract);
        AddFindings(result.SecurityTesting?.Findings, AssuranceDimension.Security);
        AddFindings(result.PerformanceTesting?.Findings, AssuranceDimension.Operations);
        AddFindings(result.ErrorHandling?.Findings, AssuranceDimension.Operations);

        void AddFindings(IEnumerable<ValidationFinding>? findings, AssuranceDimension defaultDimension)
        {
            foreach (var finding in findings ?? [])
            {
                var authority = finding.EffectiveSource switch
                {
                    ValidationRuleSource.Spec => AssuranceAuthority.OfficialSpecification,
                    ValidationRuleSource.Heuristic => AssuranceAuthority.Heuristic,
                    _ => AssuranceAuthority.ProviderPolicy
                };
                var dimension = ResolveFindingDimension(finding, defaultDimension);
                var requirement = ResolveFindingRequirement(finding, authority, dimension);
                var outcome = ResolveFindingOutcome(finding, authority);
                var ruleId = string.IsNullOrWhiteSpace(finding.RuleId)
                    ? ValidationEvidenceIdBuilder.ForClaim("unidentified", finding.Category, finding.Component)
                    : finding.RuleId;
                var metadata = new Dictionary<string, string>(finding.Metadata, StringComparer.Ordinal)
                {
                    ["ruleId"] = ruleId,
                    ["severity"] = finding.Severity.ToString()
                };
                claims.Add(new AssuranceClaim
                {
                    ClaimId = ValidationEvidenceIdBuilder.ForClaim("finding", ruleId, finding.Component, dimension.ToString(), authority.ToString()),
                    Subject = string.IsNullOrWhiteSpace(finding.Component) ? defaultDimension.ToString() : finding.Component,
                    Dimension = dimension,
                    RequirementLevel = requirement,
                    Authority = authority,
                    Source = new AssuranceSourceReference
                    {
                        Uri = finding.EffectiveSpecReference,
                        Revision = finding.RequirementRevision ?? (finding.Metadata.TryGetValue("ruleRevision", out var revision)
                            ? revision
                            : "unknown")
                    },
                    Applicability = outcome == AssuranceClaimOutcome.NotApplicable
                        ? AssuranceApplicability.NotApplicable : AssuranceApplicability.Applicable,
                    ApplicabilityReason = outcome == AssuranceClaimOutcome.NotApplicable ? finding.Summary : null,
                    Outcome = outcome,
                    Confidence = authority is AssuranceAuthority.OfficialSpecification
                        ? EvidenceConfidenceLevel.High
                        : EvidenceConfidenceLevel.Medium,
                    EvidenceIds = FindingEvidenceIds(finding),
                    Summary = finding.Summary,
                    Remediation = finding.Recommendation,
                    Metadata = metadata
                });
            }
        }
    }

    private static void ProjectSecurityVulnerabilities(ValidationResult result, ICollection<AssuranceClaim> claims)
    {
        foreach (var vulnerability in result.SecurityTesting?.Vulnerabilities ?? [])
        {
            var ruleId = string.IsNullOrWhiteSpace(vulnerability.Id)
                ? ValidationEvidenceIdBuilder.ForClaim("security", vulnerability.Category, vulnerability.Name)
                : vulnerability.Id;
            var deterministic = vulnerability.IsExploitable;
            claims.Add(new AssuranceClaim
            {
                ClaimId = ValidationEvidenceIdBuilder.ForClaim("vulnerability", ruleId, vulnerability.AffectedComponent),
                Subject = string.IsNullOrWhiteSpace(vulnerability.AffectedComponent) ? "security" : vulnerability.AffectedComponent,
                Dimension = AssuranceDimension.Security,
                RequirementLevel = AssuranceRequirementLevel.SecurityControl,
                Authority = deterministic ? AssuranceAuthority.DeterministicSecurity : AssuranceAuthority.Heuristic,
                Source = new AssuranceSourceReference { Revision = ValidationFindingRuleIds.CatalogVersion },
                Outcome = deterministic ? AssuranceClaimOutcome.Violated : AssuranceClaimOutcome.ReviewRequired,
                Confidence = deterministic ? EvidenceConfidenceLevel.High : EvidenceConfidenceLevel.Medium,
                EvidenceIds = (vulnerability.ProbeContexts?.Select(context => context.ProbeId) ?? [])
                    .Append(ValidationEvidenceIdBuilder.ForSecurityVulnerability(vulnerability)).ToArray(),
                Summary = vulnerability.Description,
                Remediation = vulnerability.Remediation,
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ruleId"] = ruleId,
                    ["severity"] = vulnerability.Severity.ToString(),
                    ["exploitable"] = vulnerability.IsExploitable.ToString()
                }
            });
        }
    }

    private static void ProjectAttackOutcomes(ValidationResult result, ICollection<AssuranceClaim> claims)
    {
        foreach (var attack in result.SecurityTesting?.AttackSimulations ?? [])
        {
            var authority = attack.Authority == ValidationRuleSource.Spec
                ? AssuranceAuthority.OfficialSpecification
                : attack.Authority == ValidationRuleSource.Heuristic
                    ? AssuranceAuthority.Heuristic
                    : AssuranceAuthority.DeterministicSecurity;
            if (attack.Outcome == ValidationOutcome.Succeeded && authority == AssuranceAuthority.Heuristic) continue;
            claims.Add(new AssuranceClaim
            {
                ClaimId = ValidationEvidenceIdBuilder.ForClaim("attack", attack.AttackVector, authority.ToString()),
                Subject = attack.AttackVector,
                Dimension = AssuranceDimension.Security,
                RequirementLevel = AssuranceRequirementLevel.SecurityControl,
                Authority = authority,
                Source = new AssuranceSourceReference { Revision = ValidationFindingRuleIds.CatalogVersion },
                Outcome = attack.Outcome switch
                {
                    ValidationOutcome.Succeeded => AssuranceClaimOutcome.Satisfied,
                    ValidationOutcome.Failed when authority != AssuranceAuthority.Heuristic => AssuranceClaimOutcome.Violated,
                    ValidationOutcome.Error => AssuranceClaimOutcome.Error,
                    ValidationOutcome.Inconclusive or ValidationOutcome.Unavailable or ValidationOutcome.Blocked => AssuranceClaimOutcome.Incomplete,
                    _ => AssuranceClaimOutcome.ReviewRequired
                },
                Confidence = authority == AssuranceAuthority.Heuristic ? EvidenceConfidenceLevel.Medium : EvidenceConfidenceLevel.High,
                EvidenceIds = (attack.ProbeContexts?.Select(context => context.ProbeId) ?? [])
                    .Append(ValidationEvidenceIdBuilder.ForAttackSimulation(attack)).ToArray(),
                Summary = attack.Description
            });
        }
    }

    private static void ProjectCoverage(ValidationResult result, ICollection<AssuranceClaim> claims)
    {
        var conflicts = result.Evidence.Observations.Where(observation =>
            observation?.ObservationKind == ValidationObservation.CoverageConflictKind).ToArray();
        var unscoredExternalScopes = new HashSet<string>(StringComparer.Ordinal);
        if (result.Assessments.OfficialConformance is { VerificationStatus: OfficialConformanceVerificationStatus.Verified } external)
        {
            OfficialConformanceContract.ValidateCheckIdentities(external);
            foreach (var scenario in external.Scenarios.Where(scenario => scenario.ScoringDisposition == OfficialConformanceScoringDisposition.NotScored))
                foreach (var check in scenario.Checks)
                    unscoredExternalScopes.Add(OfficialConformanceContract.GetCheckEvidenceId(scenario.ScenarioId, check.Id, check.SourceIndex));
        }
        var savedCases = (result.ToolValidation?.AssessmentCases ?? [])
            .GroupBy(item => item.Scope, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        foreach (var coverage in result.Evidence.Coverage)
        {
            var dimension = DimensionForLayer(coverage.LayerId, coverage.Lane);
            var savedCase = coverage.LayerId == SavedAssessmentPlans.LayerId
                ? savedCases.GetValueOrDefault(coverage.Scope) : null;
            var readWorkload = coverage.LayerId == ReadOperationWorkloads.LayerId && result.PerformanceTesting?.ReadWorkload is { } measured &&
                ReadOperationWorkloads.Scope(measured.Name, measured.ToolName) == coverage.Scope ? measured : null;
            claims.Add(new AssuranceClaim
            {
                ClaimId = ValidationEvidenceIdBuilder.ForClaim("coverage", coverage.LayerId, coverage.Scope, coverage.Lane?.ToString()),
                Subject = readWorkload?.Name ?? (string.IsNullOrWhiteSpace(savedCase?.CaseId) ? coverage.Scope : savedCase.CaseId),
                Dimension = dimension,
                RequirementLevel = dimension == AssuranceDimension.ExternalConformance && unscoredExternalScopes.Contains(coverage.Scope)
                    ? AssuranceRequirementLevel.May : dimension switch
                {
                    AssuranceDimension.Operations => AssuranceRequirementLevel.OperationalObjective,
                    AssuranceDimension.Security => AssuranceRequirementLevel.SecurityControl,
                    _ => AssuranceRequirementLevel.Policy
                },
                Authority = AssuranceAuthority.ProviderPolicy,
                Source = new AssuranceSourceReference { Revision = coverage.LayerId == OperatorResultAssertions.LayerId
                    ? OperatorResultAssertions.Revision : coverage.LayerId == SavedAssessmentPlans.LayerId
                        ? SavedAssessmentPlans.Revision : coverage.LayerId == ReadOperationWorkloads.LayerId
                            ? ReadOperationWorkloads.Revision : AssuranceProfileCatalog.Revision },
                Applicability = coverage.Status == ValidationCoverageStatus.NotApplicable
                    ? AssuranceApplicability.NotApplicable
                    : AssuranceApplicability.Applicable,
                ApplicabilityReason = coverage.Status == ValidationCoverageStatus.NotApplicable ? coverage.Reason : null,
                Outcome = CoverageOutcome(coverage),
                Confidence = coverage.Confidence,
                EvidenceIds = conflicts.Length == 0 ? [ValidationEvidenceIdBuilder.ForCoverage(coverage)]
                    : new[] { ValidationEvidenceIdBuilder.ForCoverage(coverage) }
                        .Concat(ConflictEvidenceIds(coverage, conflicts)).ToArray(),
                Summary = coverage.Reason ?? $"Coverage outcome: {coverage.Outcome}.",
                Remediation = coverage.LayerId == OperatorResultAssertions.LayerId
                    ? OperatorResultAssertions.Remediation(coverage.Outcome) : coverage.LayerId == SavedAssessmentPlans.LayerId
                        ? savedCase?.BindingFailure != null
                            ? "Review the private result pointer, scalar type and approved URL identity. Separately approve identity/state verification before recovery; do not replay this report."
                            : "Review the private recovery journal and original target configuration. Separately approve identity/state verification before any recovery mutation. Do not replay the public report."
                        : coverage.LayerId == ReadOperationWorkloads.LayerId && coverage.Outcome != ValidationOutcome.Succeeded
                            ? "Resolve the recorded workload prerequisite, interruption or failed objective, then approve a bounded rerun on the owned target. Keep the original expectation and budget when verifying a repair; changing the objective does not prove a fix."
                            : null,
                Metadata = coverage.LayerId == OperatorResultAssertions.LayerId
                    ? new(StringComparer.Ordinal) { ["layerId"] = OperatorResultAssertions.LayerId,
                        ["assertionRevision"] = OperatorResultAssertions.Revision }
                    : coverage.LayerId == SavedAssessmentPlans.LayerId
                        ? new(StringComparer.Ordinal)
                        {
                            ["layerId"] = SavedAssessmentPlans.LayerId, ["planRevision"] = SavedAssessmentPlans.Revision,
                            ["caseId"] = savedCase?.CaseId ?? "", ["effect"] = savedCase?.Effect ?? "not-recorded",
                            ["outstandingCleanup"] = savedCase?.OutstandingCleanup.ToString() ?? "not-recorded",
                            ["bindingFailure"] = savedCase?.BindingFailure?.ToString() ?? "not-recorded"
                        }
                        : coverage.LayerId == ReadOperationWorkloads.LayerId
                            ? new(StringComparer.Ordinal) { ["layerId"] = ReadOperationWorkloads.LayerId,
                                ["workloadRevision"] = ReadOperationWorkloads.Revision }
                            : new(StringComparer.Ordinal)
            });
        }
    }

    private static IEnumerable<string> ConflictEvidenceIds(
        ValidationCoverageDeclaration coverage, IReadOnlyList<ValidationObservation> conflicts) =>
        // Scenario ownership rejects case aliases as conflicts. Both original observations
        // explain that debt; this association does not case-fold server/claim identity.
        conflicts.Where(observation =>
            string.Equals(observation.LayerId, coverage.LayerId, StringComparison.OrdinalIgnoreCase) &&
            observation.Metadata is { } metadata &&
            metadata.TryGetValue(ValidationObservation.CoverageScopeMetadataKey, out var scope) &&
            string.Equals(scope, coverage.Scope, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(observation.Id))
        .Select(observation => observation.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    private static void ProjectExternalConformance(ValidationResult result, ICollection<AssuranceClaim> claims)
    {
        var assessment = result.Assessments.OfficialConformance;
        if (assessment == null) return;
        OfficialConformanceContract.ValidateCheckIdentities(assessment);

        foreach (var scenario in assessment.Scenarios)
        {
            foreach (var check in scenario.Checks)
            {
                claims.Add(new AssuranceClaim
                {
                    ClaimId = ValidationEvidenceIdBuilder.ForClaim("official", scenario.ScenarioId, check.Id,
                        check.SourceIndex?.ToString(CultureInfo.InvariantCulture)),
                    Subject = scenario.ScenarioId,
                    Dimension = AssuranceDimension.ExternalConformance,
                    RequirementLevel = scenario.ScoringDisposition == OfficialConformanceScoringDisposition.Required
                        ? AssuranceRequirementLevel.Must
                        : AssuranceRequirementLevel.May,
                    Authority = AssuranceAuthority.OfficialConformance,
                    Applicability = check.Status == OfficialConformanceCheckStatus.Info && !check.PrerequisiteMissing
                        ? check.Applicability : AssuranceApplicability.Applicable,
                    Source = new AssuranceSourceReference
                    {
                        Revision = assessment.RequirementSet.Revision,
                        Sha256 = assessment.RequirementSet.Sha256
                    },
                    Outcome = assessment.VerificationStatus != OfficialConformanceVerificationStatus.Verified || check.PrerequisiteMissing
                        ? AssuranceClaimOutcome.Incomplete
                        : check.Status == OfficialConformanceCheckStatus.Info && check.Applicability == AssuranceApplicability.NotApplicable
                            ? AssuranceClaimOutcome.NotApplicable
                        : check.Status switch
                        {
                            OfficialConformanceCheckStatus.Success => AssuranceClaimOutcome.Satisfied,
                            OfficialConformanceCheckStatus.Failure => AssuranceClaimOutcome.Violated,
                            OfficialConformanceCheckStatus.Skipped => AssuranceClaimOutcome.Incomplete,
                            _ => AssuranceClaimOutcome.ReviewRequired
                        },
                    Confidence = assessment.VerificationStatus == OfficialConformanceVerificationStatus.Verified
                        ? EvidenceConfidenceLevel.High
                        : EvidenceConfidenceLevel.None,
                    EvidenceIds = [OfficialConformanceContract.GetCheckEvidenceId(scenario.ScenarioId, check.Id, check.SourceIndex)],
                    Summary = check.Description
                });
            }
        }

        foreach (var decision in assessment.Decisions)
        {
            claims.Add(new AssuranceClaim
            {
                ClaimId = ValidationEvidenceIdBuilder.ForClaim("official-decision", decision.DecisionId),
                Subject = decision.Component,
                Dimension = AssuranceDimension.ExternalConformance,
                RequirementLevel = AssuranceRequirementLevel.Must,
                Authority = AssuranceAuthority.OfficialConformance,
                Source = new AssuranceSourceReference
                {
                    Uri = decision.SpecReference,
                    Revision = assessment.RequirementSet.Revision,
                    Sha256 = assessment.RequirementSet.Sha256
                },
                Outcome = decision.Gate == GateOutcome.Reject
                    ? AssuranceClaimOutcome.Violated
                    : AssuranceClaimOutcome.ReviewRequired,
                Confidence = assessment.VerificationStatus == OfficialConformanceVerificationStatus.Verified
                    ? EvidenceConfidenceLevel.High : EvidenceConfidenceLevel.None,
                EvidenceIds = decision.RelatedEvidenceIds,
                Summary = decision.Summary,
                Metadata = new Dictionary<string, string>(decision.Metadata, StringComparer.Ordinal)
                {
                    ["category"] = decision.Category
                }
            });
        }
    }

    private static void ProjectExtensions(ValidationResult result, ICollection<AssuranceClaim> claims)
    {
        var conflicts = result.Evidence.Observations.Where(observation =>
            observation?.ObservationKind == ValidationObservation.CoverageConflictKind).ToArray();
        foreach (var extension in result.Assessments.Extensions)
        {
            var coverageOutcomes = extension.Coverage.Select(CoverageOutcome).ToArray();
            var hasCoverageFailure = coverageOutcomes.Contains(AssuranceClaimOutcome.Violated);
            var hasCoverageError = coverageOutcomes.Contains(AssuranceClaimOutcome.Error);
            var hasSpecFailure = extension.Findings.Any(finding =>
                finding.EffectiveSource == ValidationRuleSource.Spec &&
                ResolveFindingOutcome(finding, AssuranceAuthority.OfficialSpecification) == AssuranceClaimOutcome.Violated);
            var hasReviewFinding = extension.Findings.Count > 0;
            var evidenceIncomplete = coverageOutcomes.Length == 0 ||
                coverageOutcomes.Any(outcome => outcome is AssuranceClaimOutcome.Incomplete or AssuranceClaimOutcome.ReviewRequired) ||
                extension.EvidenceSummary.ApplicableDeclarations > 0 &&
                extension.EvidenceSummary.Covered < extension.EvidenceSummary.ApplicableDeclarations;
            claims.Add(new AssuranceClaim
            {
                ClaimId = $"{ValidationEvidenceIdBuilder.ForClaim("extension", extension.ExtensionId)}:assessment",
                Subject = extension.ExtensionId,
                Dimension = AssuranceDimension.Extension,
                RequirementLevel = AssuranceRequirementLevel.Policy,
                Authority = AssuranceAuthority.ProviderPolicy,
                Source = new AssuranceSourceReference
                {
                    Revision = extension.SpecificationRevision,
                    Sha256 = extension.SpecificationSha256
                },
                Outcome = hasSpecFailure || hasCoverageFailure
                    ? AssuranceClaimOutcome.Violated
                    : hasCoverageError
                        ? AssuranceClaimOutcome.Error
                    : evidenceIncomplete
                        ? AssuranceClaimOutcome.Incomplete
                        : hasReviewFinding
                            ? AssuranceClaimOutcome.ReviewRequired
                            : AssuranceClaimOutcome.Satisfied,
                Confidence = extension.EvidenceSummary.ConfidenceLevel,
                EvidenceIds = extension.Coverage.Select(ValidationEvidenceIdBuilder.ForCoverage)
                    .Concat(extension.Findings.SelectMany(FindingEvidenceIds))
                    .Concat(extension.Coverage.SelectMany(coverage => ConflictEvidenceIds(coverage, conflicts)))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                Summary = hasSpecFailure || hasCoverageFailure || hasCoverageError
                    ? "Extension has recorded assessment failures."
                    : evidenceIncomplete
                        ? "Extension evidence is incomplete."
                        : hasReviewFinding
                            ? "Extension findings require review."
                            : "Extension evidence satisfies the assessed server requirements."
            });
            foreach (var finding in extension.Findings)
            {
                claims.Add(new AssuranceClaim
                {
                    ClaimId = ValidationEvidenceIdBuilder.ForClaim("extension", extension.ExtensionId, finding.RuleId, finding.Component, finding.EffectiveSource.ToString()),
                    Subject = extension.ExtensionId,
                    Dimension = AssuranceDimension.Extension,
                    RequirementLevel = finding.EffectiveSource == ValidationRuleSource.Spec
                        ? ResolveProtocolRequirement(finding.Requirement, finding.RequirementRevision, finding.EffectiveSpecReference)
                        : AssuranceRequirementLevel.SecurityControl,
                    Authority = finding.EffectiveSource == ValidationRuleSource.Spec
                        ? AssuranceAuthority.OfficialSpecification
                        : AssuranceAuthority.Heuristic,
                    Source = new AssuranceSourceReference
                    {
                        Uri = finding.SpecReference,
                        Revision = finding.RequirementRevision ?? extension.SpecificationRevision,
                        Sha256 = finding.RequirementRevision == null || finding.RequirementRevision == extension.SpecificationRevision
                            ? extension.SpecificationSha256 : null
                    },
                    Outcome = ResolveFindingOutcome(finding, finding.EffectiveSource == ValidationRuleSource.Spec
                        ? AssuranceAuthority.OfficialSpecification : AssuranceAuthority.Heuristic),
                    Confidence = finding.Source == ValidationRuleSource.Spec ? EvidenceConfidenceLevel.High : EvidenceConfidenceLevel.Medium,
                    EvidenceIds = FindingEvidenceIds(finding),
                    Summary = finding.Summary,
                    Remediation = finding.Recommendation,
                    Metadata = new Dictionary<string, string>(finding.Metadata, StringComparer.Ordinal)
                    {
                        ["ruleId"] = finding.RuleId,
                        ["severity"] = finding.Severity.ToString()
                    }
                });
            }
        }
    }

    private static void ProjectClientCompatibility(ValidationResult result, ICollection<AssuranceClaim> claims)
    {
        foreach (var profile in result.ClientCompatibility?.Assessments ?? [])
        {
            claims.Add(new AssuranceClaim
            {
                ClaimId = ValidationEvidenceIdBuilder.ForClaim("client", profile.ProfileId),
                Subject = profile.ProfileId,
                Dimension = AssuranceDimension.ClientCompatibility,
                RequirementLevel = AssuranceRequirementLevel.Policy,
                Authority = AssuranceAuthority.ProviderPolicy,
                Source = new AssuranceSourceReference { Uri = profile.DocumentationUrl, Revision = profile.Revision },
                Outcome = profile.Status switch
                {
                    ClientProfileCompatibilityStatus.Compatible => AssuranceClaimOutcome.Satisfied,
                    ClientProfileCompatibilityStatus.Incompatible => AssuranceClaimOutcome.Violated,
                    _ => AssuranceClaimOutcome.ReviewRequired
                },
                Confidence = EvidenceConfidenceLevel.Medium,
                Summary = profile.Summary
            });
        }
    }

    private static AssuranceClaimOutcome CoverageOutcome(ValidationCoverageDeclaration coverage) => coverage.Status switch
    {
        ValidationCoverageStatus.Covered => coverage.ObservedOutcome switch
        {
            ValidationOutcome.Succeeded => AssuranceClaimOutcome.Satisfied,
            ValidationOutcome.Failed => AssuranceClaimOutcome.Violated,
            ValidationOutcome.Error => AssuranceClaimOutcome.Error,
            _ => AssuranceClaimOutcome.Incomplete
        },
        ValidationCoverageStatus.NotApplicable => AssuranceClaimOutcome.NotApplicable,
        _ => AssuranceClaimOutcome.Incomplete
    };

    private static AssuranceDimension DimensionForLayer(string layerId, EvaluationLane? lane)
    {
        if (lane == EvaluationLane.ControlledApplication) return AssuranceDimension.ControlledApplication;
        if (lane == EvaluationLane.ExtensionReadiness) return AssuranceDimension.Extension;
        if (lane == EvaluationLane.ClientCompatibility) return AssuranceDimension.ClientCompatibility;
        if (lane == EvaluationLane.ExternalConformance) return AssuranceDimension.ExternalConformance;
        if (layerId.Contains("security", StringComparison.OrdinalIgnoreCase)) return AssuranceDimension.Security;
        if (layerId == OperatorResultAssertions.LayerId || layerId == SavedAssessmentPlans.LayerId ||
            layerId.Contains("performance", StringComparison.OrdinalIgnoreCase) || layerId.Contains("error", StringComparison.OrdinalIgnoreCase))
            return AssuranceDimension.Operations;
        return AssuranceDimension.CoreProtocol;
    }

    private static AssuranceDimension ResolveFindingDimension(
        ValidationFinding finding,
        AssuranceDimension defaultDimension)
    {
        if (finding.ImpactAreas?.Contains(ImpactArea.OperationalResilience) == true) return AssuranceDimension.Operations;
        if (finding.ImpactAreas?.Any(area => area is ImpactArea.AuthenticationBoundary or ImpactArea.DataExposure or ImpactArea.UnsafeAutonomy) == true)
            return AssuranceDimension.Security;
        if (finding.ImpactAreas?.Contains(ImpactArea.ProtocolInteroperability) == true) return AssuranceDimension.CoreProtocol;
        if (finding.ImpactAreas?.Contains(ImpactArea.CapabilityContract) == true) return AssuranceDimension.CapabilityContract;
        if (finding.Category.Contains("security", StringComparison.OrdinalIgnoreCase) ||
            finding.Category.Contains("auth", StringComparison.OrdinalIgnoreCase))
            return AssuranceDimension.Security;
        return defaultDimension;
    }

    private static AssuranceRequirementLevel ResolveFindingRequirement(
        ValidationFinding finding,
        AssuranceAuthority authority,
        AssuranceDimension dimension)
    {
        if (authority == AssuranceAuthority.OfficialSpecification &&
            dimension is not (AssuranceDimension.Security or AssuranceDimension.Operations))
            return ResolveProtocolRequirement(finding.Requirement, finding.RequirementRevision, finding.EffectiveSpecReference);
        // Historical policy metadata may describe objectives, but cannot confer specification authority.
        if (finding.Metadata.TryGetValue("requirementLevel", out var requirementLevel) &&
            Enum.TryParse<AssuranceRequirementLevel>(requirementLevel, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            if (parsed is not (AssuranceRequirementLevel.Must or AssuranceRequirementLevel.Should))
                return parsed;
        if (dimension == AssuranceDimension.Security) return AssuranceRequirementLevel.SecurityControl;
        if (dimension == AssuranceDimension.Operations) return AssuranceRequirementLevel.OperationalObjective;
        if (finding.Requirement.HasValue)
            return ResolveProtocolRequirement(finding.Requirement, finding.RequirementRevision, finding.EffectiveSpecReference);
        return AssuranceRequirementLevel.Policy;
    }

    private static AssuranceRequirementLevel ResolveProtocolRequirement(
        ProtocolRuleRequirement? requirement, string? revision, string? reference)
    {
        if (string.IsNullOrWhiteSpace(revision) || string.IsNullOrWhiteSpace(reference))
            return AssuranceRequirementLevel.Unspecified;
        return requirement switch
        {
            ProtocolRuleRequirement.Must => AssuranceRequirementLevel.Must,
            ProtocolRuleRequirement.Should => AssuranceRequirementLevel.Should,
            ProtocolRuleRequirement.May => AssuranceRequirementLevel.May,
            _ => AssuranceRequirementLevel.Unspecified
        };
    }

    private static AssuranceClaimOutcome ResolveFindingOutcome(
        ValidationFinding finding,
        AssuranceAuthority authority)
    {
        if (finding.GateOverride == GateOutcome.CoverageDebt ||
            finding.ObservedOutcome is ValidationOutcome.Blocked or ValidationOutcome.Unavailable or ValidationOutcome.Inconclusive or
                ValidationOutcome.Skipped or ValidationOutcome.AuthRequired or ValidationOutcome.Cancelled or
                ValidationOutcome.NotEvaluated or ValidationOutcome.Running)
            return AssuranceClaimOutcome.Incomplete;
        if (authority == AssuranceAuthority.ProviderPolicy && finding.GateOverride == GateOutcome.Reject &&
            finding.ObservedOutcome == ValidationOutcome.Failed)
            return AssuranceClaimOutcome.Violated;
        if (finding.ObservedOutcome == ValidationOutcome.NotApplicable && finding.GateOverride == GateOutcome.Note)
            return AssuranceClaimOutcome.NotApplicable;
        if (authority is AssuranceAuthority.Heuristic or AssuranceAuthority.ProviderPolicy)
            return AssuranceClaimOutcome.ReviewRequired;
        return finding.ObservedOutcome switch
        {
            ValidationOutcome.Failed => AssuranceClaimOutcome.Violated,
            ValidationOutcome.Succeeded => AssuranceClaimOutcome.Satisfied,
            ValidationOutcome.Error => AssuranceClaimOutcome.Error,
            _ => AssuranceClaimOutcome.ReviewRequired
        };
    }

    private static string[] FindingEvidenceIds(ValidationFinding finding) =>
        finding.Metadata.TryGetValue("evidenceId", out var id)
            ? [ValidationEvidenceIdBuilder.ForFinding(finding), id]
            : [ValidationEvidenceIdBuilder.ForFinding(finding)];

    private static AssuranceClaim MergeObservations(IGrouping<string, AssuranceClaim> group)
    {
        if (group.Count() == 1) return CanonicalizeObservation(group.First());

        var observations = group.Select(CanonicalizeObservation)
            .GroupBy(claim => CanonicalJsonDigest.ComputeObject(claim), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => group.First()).ToArray();

        if (observations.Length == 1) return observations[0];

        // Reduction controls the verdict, not retention: every distinct observation and
        // all of its references survive, including debt alongside deterministic failure.
        var representative = observations.OrderByDescending(claim => OutcomePriority(claim.Outcome))
            .ThenBy(claim => claim.RequirementLevel)
            .ThenByDescending(claim => claim.Metadata.TryGetValue("severity", out var severity) &&
                Enum.TryParse<ValidationFindingSeverity>(severity, out var parsed) ? parsed : ValidationFindingSeverity.Info)
            .ThenBy(claim => CanonicalJsonDigest.ComputeObject(claim), StringComparer.Ordinal).First();
        var requirementConflict = observations.Select(claim => claim.RequirementLevel).Distinct().Count() > 1;
        var conflicting = requirementConflict ||
            observations.Select(claim => (claim.Outcome, claim.Applicability)).Distinct().Count() > 1;
        var metadata = new Dictionary<string, string>(representative.Metadata, StringComparer.Ordinal)
        {
            ["observationCount"] = observations.Length.ToString(CultureInfo.InvariantCulture),
            ["observationConflict"] = conflicting ? "true" : "false",
            ["observations"] = JsonSerializer.Serialize(observations)
        };
        return new AssuranceClaim
        {
            ClaimId = group.Key, Subject = representative.Subject, Dimension = representative.Dimension,
            RequirementLevel = requirementConflict ? AssuranceRequirementLevel.Unspecified : representative.RequirementLevel,
            Authority = representative.Authority, Source = representative.Source,
            Applicability = observations.Any(claim => claim.Applicability == AssuranceApplicability.Applicable)
                ? AssuranceApplicability.Applicable : AssuranceApplicability.NotApplicable,
            ApplicabilityReason = representative.ApplicabilityReason,
            Outcome = conflicting && representative.Outcome is AssuranceClaimOutcome.Satisfied or AssuranceClaimOutcome.NotApplicable
                ? AssuranceClaimOutcome.ReviewRequired : representative.Outcome,
            Confidence = representative.Confidence,
            EvidenceIds = observations.SelectMany(claim => claim.EvidenceIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Summary = representative.Summary, Remediation = representative.Remediation, Metadata = metadata
        };
    }

    private static AssuranceClaim CanonicalizeObservation(AssuranceClaim claim)
    {
        if (claim.Metadata.Count == 0 && (claim.EvidenceIds.Count == 0 ||
            claim.EvidenceIds.Count == 1 && !string.IsNullOrWhiteSpace(claim.EvidenceIds[0])))
            return claim;

        return new AssuranceClaim
        {
            ClaimId = claim.ClaimId, Subject = claim.Subject, Dimension = claim.Dimension,
            RequirementLevel = claim.RequirementLevel, Authority = claim.Authority, Source = claim.Source,
            Applicability = claim.Applicability, ApplicabilityReason = claim.ApplicabilityReason,
            Outcome = claim.Outcome, Confidence = claim.Confidence, Summary = claim.Summary, Remediation = claim.Remediation,
            EvidenceIds = claim.EvidenceIds.Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Metadata = claim.Metadata.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
        };
    }

    private static int OutcomePriority(AssuranceClaimOutcome outcome) => outcome switch
    {
        AssuranceClaimOutcome.Violated => 5,
        AssuranceClaimOutcome.Error => 4,
        AssuranceClaimOutcome.Incomplete => 3,
        AssuranceClaimOutcome.ReviewRequired => 2,
        AssuranceClaimOutcome.Satisfied => 1,
        _ => 0
    };
}