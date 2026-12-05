using System.Text.Json;
using FluentAssertions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class AssuranceClaimProjectorIdentityTests
{
    [Fact]
    public void RevisionGuidance_ShouldRemainVisibleWithoutBlockingOrEarningConformanceCredit()
    {
        var positive = Finding("positive");
        positive.ObservedOutcome = ValidationOutcome.Succeeded;
        var note = new ValidationFinding
        {
            RuleId = ValidationFindingRuleIds.ProtocolFeatureRemoved, Component = "logging/setLevel",
            Source = ValidationRuleSource.Spec, GateOverride = GateOutcome.Note,
            ObservedOutcome = ValidationOutcome.NotApplicable, RequirementRevision = "2026-07-28",
            SpecReference = "https://modelcontextprotocol.io/specification/2026-07-28/changelog",
            Summary = "Revision guidance only; no target behavior was assessed."
        };
        var result = Result(positive, note);
        var evaluation = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory);
        evaluation.Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Conformant);
        evaluation.Assessments.CoreConformance.RequiredClaims.Should().Be(1);
        evaluation.Assessments.CoreConformance.SatisfiedRequiredClaims.Should().Be(1);
        var claim = evaluation.Claims.Single(claim => claim.Subject == note.Component);
        claim.Outcome.Should().Be(AssuranceClaimOutcome.NotApplicable);
        claim.Applicability.Should().Be(AssuranceApplicability.NotApplicable);
        claim.ApplicabilityReason.Should().Be(note.Summary);
        claim.EvidenceIds.Should().NotBeEmpty();
        note.GateOverride = GateOutcome.CoverageDebt;
        AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory)
            .Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Incomplete);
        note.ObservedOutcome = ValidationOutcome.Failed;
        note.Requirement = ProtocolRuleRequirement.Must;
        note.GateOverride = GateOutcome.Reject;
        AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory)
            .Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Nonconformant);
    }

    [Theory]
    [InlineData(ValidationRuleSource.Guideline, ValidationOutcome.Failed, GateOutcome.Reject, AssuranceClaimOutcome.Violated)]
    [InlineData(ValidationRuleSource.Guideline, ValidationOutcome.Failed, null, AssuranceClaimOutcome.ReviewRequired)]
    [InlineData(ValidationRuleSource.Guideline, ValidationOutcome.Unavailable, GateOutcome.Reject, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationRuleSource.Guideline, null, GateOutcome.Reject, AssuranceClaimOutcome.ReviewRequired)]
    [InlineData(ValidationRuleSource.Heuristic, ValidationOutcome.Failed, GateOutcome.Reject, AssuranceClaimOutcome.ReviewRequired)]
    public void ExplicitPolicyRejection_ShouldRequireObservedFailureWithoutPromotingHeuristics(
        ValidationRuleSource source, ValidationOutcome? observed, GateOutcome? gate, AssuranceClaimOutcome expected)
    {
        var finding = new ValidationFinding
        {
            RuleId = "owned-operator-objective", Component = "owned-tool", Category = "Operations",
            Source = source, ObservedOutcome = observed, GateOverride = gate,
            ImpactAreas = [ImpactArea.OperationalResilience], Summary = "Recorded operator objective."
        };
        var claim = AssuranceClaimProjector.Project(Result(finding)).Single();
        claim.Outcome.Should().Be(expected);
        claim.RequirementLevel.Should().Be(AssuranceRequirementLevel.OperationalObjective);
        claim.Authority.Should().Be(source == ValidationRuleSource.Heuristic
            ? AssuranceAuthority.Heuristic : AssuranceAuthority.ProviderPolicy);
    }

    [Theory]
    [InlineData(ProtocolRuleRequirement.Must, AssuranceRequirementLevel.Must)]
    [InlineData(ProtocolRuleRequirement.Should, AssuranceRequirementLevel.Should)]
    [InlineData(ProtocolRuleRequirement.May, AssuranceRequirementLevel.May)]
    [InlineData((ProtocolRuleRequirement)999, AssuranceRequirementLevel.Unspecified)]
    [InlineData(null, AssuranceRequirementLevel.Unspecified)]
    public void Project_ProducerRequirement_ShouldNotDependOnSeverity(
        ProtocolRuleRequirement? requirement, AssuranceRequirementLevel expected)
    {
        foreach (var severity in new[] { ValidationFindingSeverity.Low, ValidationFindingSeverity.High })
        {
            var finding = Finding("owned-tool");
            finding.Requirement = requirement;
            finding.Severity = severity;
            var claim = AssuranceClaimProjector.Project(Result(finding)).Single();
            claim.RequirementLevel.Should().Be(expected);
            claim.Outcome.Should().Be(AssuranceClaimOutcome.Violated);

            var result = new ValidationResult { ProtocolCompliance = new ComplianceTestResult { Violations =
            [
                new ComplianceViolation
                {
                    CheckId = "owned-rule", Severity = severity == ValidationFindingSeverity.Low ? ViolationSeverity.Low : ViolationSeverity.High,
                    Requirement = requirement, RequirementRevision = finding.RequirementRevision, SpecReference = finding.SpecReference
                }
            ] } };
            var violation = AssuranceClaimProjector.Project(result).Single();
            violation.RequirementLevel.Should().Be(expected);
            violation.Outcome.Should().Be(AssuranceClaimOutcome.Violated);
        }
    }

    [Theory]
    [InlineData(ValidationOutcome.Succeeded, AssuranceClaimOutcome.Satisfied)]
    [InlineData(ValidationOutcome.Failed, AssuranceClaimOutcome.Violated)]
    [InlineData(ValidationOutcome.Unavailable, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationOutcome.Blocked, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationOutcome.Inconclusive, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationOutcome.Skipped, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationOutcome.AuthRequired, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationOutcome.Cancelled, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationOutcome.NotEvaluated, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationOutcome.Running, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationOutcome.Error, AssuranceClaimOutcome.Error)]
    [InlineData(null, AssuranceClaimOutcome.ReviewRequired)]
    public void Project_ObservedOutcome_ShouldNotBeInferredFromSeverityOrReject(
        ValidationOutcome? outcome, AssuranceClaimOutcome expected)
    {
        var finding = Finding("owned-tool");
        finding.ObservedOutcome = outcome;
        finding.GateOverride = GateOutcome.Reject;
        foreach (var severity in new[] { ValidationFindingSeverity.Low, ValidationFindingSeverity.Critical })
        {
            finding.Severity = severity;
            AssuranceClaimProjector.Project(Result(finding)).Single().Outcome.Should().Be(expected);
        }
        finding.GateOverride = GateOutcome.CoverageDebt;
        AssuranceClaimProjector.Project(Result(finding)).Single().Outcome.Should().Be(AssuranceClaimOutcome.Incomplete);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Evaluate_UnattributedEvidence_ShouldRemainDebtBesideSatisfiedMust(bool missingRevision)
    {
        var positive = Finding("positive");
        positive.ObservedOutcome = ValidationOutcome.Succeeded;
        var unknown = Finding("unknown");
        unknown.Metadata["requirementLevel"] = "Must";
        if (missingRevision) unknown.RequirementRevision = null;
        else unknown.Requirement = null;
        var evaluation = AssuranceAssessmentEngine.Evaluate(Result(positive, unknown), AssuranceProfileCatalog.Inventory);
        evaluation.Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Incomplete);
        evaluation.Assessments.CoreConformance.RequiredClaims.Should().Be(1);
        evaluation.Assessments.CoreConformance.SatisfiedRequiredClaims.Should().Be(1);
        evaluation.Assessments.CoreConformance.IncompleteClaimIds.Should().ContainSingle();
        evaluation.Claims.Should().Contain(claim => claim.Subject == "unknown" &&
            claim.RequirementLevel == AssuranceRequirementLevel.Unspecified && claim.Outcome == AssuranceClaimOutcome.Violated);
    }

    [Theory]
    [InlineData(ProtocolRuleRequirement.Must, CoreConformanceStatus.Nonconformant)]
    [InlineData(ProtocolRuleRequirement.Should, CoreConformanceStatus.Conformant)]
    public void Evaluate_ShouldFailure_ShouldNotBecomeMustFailure(ProtocolRuleRequirement requirement, CoreConformanceStatus expected)
    {
        var positive = Finding("positive");
        positive.ObservedOutcome = ValidationOutcome.Succeeded;
        var negative = Finding("negative");
        negative.Requirement = requirement;
        var evaluation = AssuranceAssessmentEngine.Evaluate(Result(positive, negative), AssuranceProfileCatalog.Inventory);
        evaluation.Assessments.CoreConformance.Status.Should().Be(expected);
        evaluation.Claims.Single(claim => claim.Subject == "negative").Outcome.Should().Be(AssuranceClaimOutcome.Violated);
    }

    [Fact]
    public void Evaluate_FrameworkSchemaDebt_ShouldNotBeCreditedBesideSatisfiedMust()
    {
        var positive = Finding("positive");
        positive.ObservedOutcome = ValidationOutcome.Succeeded;
        var debt = new ValidationFinding
        {
            RuleId = "framework.schema-unavailable", Source = ValidationRuleSource.Guideline,
            Component = "schema", ObservedOutcome = ValidationOutcome.Unavailable, GateOverride = GateOutcome.CoverageDebt
        };
        var evaluation = AssuranceAssessmentEngine.Evaluate(Result(positive, debt), AssuranceProfileCatalog.Inventory);
        evaluation.Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Incomplete);
        evaluation.Assessments.CoreConformance.IncompleteClaimIds.Should().ContainSingle();
    }

    [Fact]
    public void Project_ConflictingAttribution_ShouldRetainBothSourcesAsUnspecified()
    {
        var must = Finding("owned-tool");
        var should = Finding("owned-tool");
        should.Requirement = ProtocolRuleRequirement.Should;
        var claim = AssuranceClaimProjector.Project(Result(must, should)).Single();
        claim.RequirementLevel.Should().Be(AssuranceRequirementLevel.Unspecified);
        claim.Outcome.Should().Be(AssuranceClaimOutcome.Violated);
        claim.Metadata["observationConflict"].Should().Be("true");
        claim.EvidenceIds.Should().HaveCount(2);
    }

    [Fact]
    public void Clone_Attribution_ShouldPreserveExactObservationAndObligationIdentities()
    {
        var finding = Finding("owned-tool");
        var result = Result(finding);
        var originalId = ValidationEvidenceIdBuilder.ForFinding(finding);
        var originalClaim = AssuranceClaimProjector.Project(result).Single();
        var clone = result.CloneWithoutSecrets();
        var retained = clone.ToolValidation!.Findings.Single();
        retained.Requirement.Should().Be(finding.Requirement);
        retained.RequirementRevision.Should().Be(finding.RequirementRevision);
        retained.ObservedOutcome.Should().Be(finding.ObservedOutcome);
        ValidationEvidenceIdBuilder.ForFinding(retained).Should().Be(originalId);
        JsonSerializer.Serialize(AssuranceClaimProjector.Project(clone).Single()).Should().Be(JsonSerializer.Serialize(originalClaim));
        retained.Requirement = ProtocolRuleRequirement.Should;
        ValidationEvidenceIdBuilder.ForFinding(retained).Should().NotBe(originalId);
        AssuranceClaimProjector.Project(clone).Single().ClaimId.Should().Be(originalClaim.ClaimId);
        retained.Requirement = finding.Requirement;
        retained.ObservedOutcome = ValidationOutcome.Unavailable;
        ValidationEvidenceIdBuilder.ForFinding(retained).Should().NotBe(originalId);

        result.ProtocolCompliance = new ComplianceTestResult { Violations =
        [
            new() { CheckId = "protocol", Requirement = ProtocolRuleRequirement.Should,
                RequirementRevision = "2013-01-04", SpecReference = "https://www.jsonrpc.org/specification#conventions" }
        ] };
        var violation = result.ProtocolCompliance.Violations.Single();
        var copied = result.CloneWithoutSecrets().ProtocolCompliance!.Violations.Single();
        ValidationEvidenceIdBuilder.ForComplianceViolation(copied).Should().Be(ValidationEvidenceIdBuilder.ForComplianceViolation(violation));
        copied.Requirement = ProtocolRuleRequirement.Must;
        ValidationEvidenceIdBuilder.ForComplianceViolation(copied).Should().NotBe(ValidationEvidenceIdBuilder.ForComplianceViolation(violation));
    }

    [Theory]
    [InlineData(ProtocolRuleRequirement.Must, AssuranceRequirementLevel.Must)]
    [InlineData(ProtocolRuleRequirement.Should, AssuranceRequirementLevel.Should)]
    [InlineData(null, AssuranceRequirementLevel.Unspecified)]
    public void Project_Extension_ShouldUseProducerRequirementWithoutInferringFromSeverity(
        ProtocolRuleRequirement? requirement, AssuranceRequirementLevel expected)
    {
        foreach (var severity in new[] { ValidationFindingSeverity.Low, ValidationFindingSeverity.High })
        {
            var finding = Finding("extension-tool");
            finding.Requirement = requirement;
            finding.Severity = severity;
            var result = new ValidationResult();
            result.Assessments.Extensions.Add(new ExtensionAssessment
            {
                ExtensionId = "fixture.extension", SpecificationRevision = "2026-01-26",
                SpecificationSha256 = new string('a', 64), Findings = [finding]
            });
            var claims = AssuranceClaimProjector.Project(result);
            claims.Single(claim => !claim.ClaimId.EndsWith(":assessment", StringComparison.Ordinal))
                .RequirementLevel.Should().Be(expected);
            claims.Should().OnlyContain(claim => claim.Outcome == AssuranceClaimOutcome.Violated);
            AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory)
                .Assessments.CoreConformance.RequiredClaims.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Project_FrameworkAliasConflict_ShouldRetainBothSourcesWithoutChangingExactClaimIdentity(bool extension)
    {
        var result = new ValidationResult();
        var coverage = ValidationCoverageFactory.FromOutcome("fixture-layer", "SHARED", ValidationOutcome.Blocked);
        foreach (var scope in new[] { "SHARED", "shared", "shared.other" })
            result.Evidence.Observations.Add(new ValidationObservation
            {
                Id = $"conflict:{scope}", LayerId = "fixture-layer", Component = "scenario-framework",
                ObservationKind = ValidationObservation.CoverageConflictKind,
                Metadata = new() { [ValidationObservation.CoverageScopeMetadataKey] = scope }
            });
        if (extension)
            result.Assessments.Extensions.Add(new ExtensionAssessment
            {
                ExtensionId = "fixture.extension", SpecificationRevision = "fixture-v1",
                SpecificationSha256 = new string('a', 64), Coverage = [coverage]
            });
        else result.Evidence.Coverage.Add(coverage);

        var claim = AssuranceClaimProjector.Project(result).Single();

        claim.Outcome.Should().Be(AssuranceClaimOutcome.Incomplete);
        claim.EvidenceIds.Should().Contain(new[] { "conflict:SHARED", "conflict:shared" });
        claim.EvidenceIds.Should().NotContain("conflict:shared.other");
        if (!extension)
            claim.ClaimId.Should().Be(ValidationEvidenceIdBuilder.ForClaim("coverage", "fixture-layer", "SHARED", null));
    }

    [Fact]
    public void Project_ShouldKeepExactToolIdentitiesAndDelimiterBoundaries()
    {
        var names = new[] { "Search", "search", "search.foo", "search-foo", "search_foo", "search/foo", "", "unknown" };
        var result = Result(names.Select(name => Finding(name)).ToArray());

        var claims = AssuranceClaimProjector.Project(result);

        claims.Should().HaveCount(names.Length);
        claims.Select(claim => claim.ClaimId).Should().OnlyHaveUniqueItems();
        claims.Where(claim => claim.Subject != nameof(AssuranceDimension.CapabilityContract))
            .Select(claim => claim.Subject).Should().BeEquivalentTo(names.Where(name => name.Length > 0));
        ValidationEvidenceIdBuilder.ForClaim("finding", "a:b", "c")
            .Should().NotBe(ValidationEvidenceIdBuilder.ForClaim("finding", "a", "b:c"));
    }

    [Fact]
    public void Project_StrongerAndIncompleteObservations_ShouldRetainAllEvidenceIndependentOfOrder()
    {
        var advisory = Finding("Search");
        advisory.Severity = ValidationFindingSeverity.Low;
        advisory.ObservedOutcome = null;
        advisory.Metadata["evidenceId"] = "advisory";
        var violation = Finding("Search");
        violation.Metadata["evidenceId"] = "failure";
        var debt = Finding("Search");
        debt.GateOverride = GateOutcome.CoverageDebt;
        debt.Metadata["evidenceId"] = "unavailable";
        var forward = AssuranceClaimProjector.Project(Result(advisory, violation, debt, violation)).Single();
        var reverse = AssuranceClaimProjector.Project(Result(violation, debt, violation, advisory)).Single();

        JsonSerializer.Serialize(forward).Should().Be(JsonSerializer.Serialize(reverse));
        forward.Outcome.Should().Be(AssuranceClaimOutcome.Violated);
        forward.RequirementLevel.Should().Be(AssuranceRequirementLevel.Must);
        forward.Metadata["observationConflict"].Should().Be("true");
        forward.Metadata["observationCount"].Should().Be("3");
        forward.EvidenceIds.Should().BeEquivalentTo(new[]
        {
            "advisory", "failure", "unavailable", ValidationEvidenceIdBuilder.ForFinding(advisory),
            ValidationEvidenceIdBuilder.ForFinding(violation), ValidationEvidenceIdBuilder.ForFinding(debt)
        });
        var observations = JsonSerializer.Deserialize<AssuranceClaim[]>(forward.Metadata["observations"])!;
        observations.Select(claim => claim.Outcome).Should().BeEquivalentTo(new[]
        {
            AssuranceClaimOutcome.ReviewRequired, AssuranceClaimOutcome.Violated, AssuranceClaimOutcome.Incomplete
        });
        forward.ClaimId.Should().Be(AssuranceClaimProjector.Project(Result(advisory)).Single().ClaimId);
        forward.ClaimId.Should().Be(AssuranceClaimProjector.Project(Result(debt)).Single().ClaimId);
    }

    [Fact]
    public void Project_DuplicateMetadataOrder_ShouldNotInventAdditionalObservation()
    {
        var first = Finding("Search");
        first.Metadata = new() { ["evidenceId"] = "probe", ["a"] = "one", ["z"] = "two" };
        var second = Finding("Search");
        second.Metadata = new() { ["z"] = "two", ["a"] = "one", ["evidenceId"] = "probe" };

        var claim = AssuranceClaimProjector.Project(Result(first, second)).Single();

        claim.Metadata.Should().NotContainKey("observationConflict");
        claim.EvidenceIds.Should().HaveCount(2).And.Contain("probe");
    }

    [Fact]
    public void Project_SameRuleInDifferentAuthorityLanes_ShouldNotBlendObservations()
    {
        var normative = Finding("Search");
        var heuristic = Finding("Search");
        heuristic.Source = ValidationRuleSource.Heuristic;

        var claims = AssuranceClaimProjector.Project(Result(normative, heuristic));

        claims.Should().HaveCount(2);
        claims.Should().Contain(claim => claim.Authority == AssuranceAuthority.OfficialSpecification && claim.Outcome == AssuranceClaimOutcome.Violated);
        claims.Should().Contain(claim => claim.Authority == AssuranceAuthority.Heuristic && claim.Outcome == AssuranceClaimOutcome.ReviewRequired);
    }

    [Theory]
    [InlineData(ValidationCoverageStatus.Covered, ValidationOutcome.Failed, AssuranceClaimOutcome.Violated)]
    [InlineData(ValidationCoverageStatus.Unavailable, ValidationOutcome.Unavailable, AssuranceClaimOutcome.Incomplete)]
    [InlineData(ValidationCoverageStatus.NotApplicable, ValidationOutcome.NotApplicable, AssuranceClaimOutcome.ReviewRequired)]
    public void Project_CoverageConflict_ShouldKeepObligationIdentityAndAllObservationReferences(
        ValidationCoverageStatus status, ValidationOutcome outcome, AssuranceClaimOutcome expected)
    {
        var success = ValidationCoverageFactory.FromOutcome("protocol", "tools/Search", ValidationOutcome.Succeeded);
        var other = new ValidationCoverageDeclaration { LayerId = "protocol", Scope = "tools/Search", Status = status, ObservedOutcome = outcome };
        var result = new ValidationResult();
        result.Evidence.Coverage.Add(success);
        var originalId = AssuranceClaimProjector.Project(result).Single().ClaimId;
        result.Evidence.Coverage.Add(other);
        var claim = AssuranceClaimProjector.Project(result).Single();

        claim.ClaimId.Should().Be(originalId);
        claim.Outcome.Should().Be(expected);
        claim.Applicability.Should().Be(AssuranceApplicability.Applicable);
        claim.EvidenceIds.Should().BeEquivalentTo(new[] { ValidationEvidenceIdBuilder.ForCoverage(success), ValidationEvidenceIdBuilder.ForCoverage(other) });
        claim.Metadata["observationConflict"].Should().Be("true");
    }

    [Theory]
    [InlineData("tool-auth", AssuranceDimension.Security)]
    [InlineData("resource", AssuranceDimension.CapabilityContract)]
    [InlineData("resource-item", AssuranceDimension.CapabilityContract)]
    [InlineData("prompt", AssuranceDimension.CapabilityContract)]
    [InlineData("prompt-item", AssuranceDimension.CapabilityContract)]
    [InlineData("error-handling", AssuranceDimension.Operations)]
    public void CategoryFindings_ShouldReachClaimsWithTheirEvidenceAndDimension(string placement, AssuranceDimension dimension)
    {
        var finding = Finding("owned-component");
        var result = new ValidationResult();
        switch (placement)
        {
            case "tool-auth": result.ToolValidation = new() { AuthenticationSecurity = new() { StructuredFindings = [finding] } }; break;
            case "resource": result.ResourceTesting = new() { Findings = [finding] }; break;
            case "resource-item": result.ResourceTesting = new() { ResourceResults = [new() { Findings = [finding] }] }; break;
            case "prompt": result.PromptTesting = new() { Findings = [finding] }; break;
            case "prompt-item": result.PromptTesting = new() { PromptResults = [new() { Findings = [finding] }] }; break;
            case "error-handling": result.ErrorHandling = new() { Findings = [finding] }; break;
            default: throw new ArgumentOutOfRangeException(nameof(placement));
        }
        var claim = AssuranceClaimProjector.Project(result).Should().ContainSingle().Subject;
        claim.Dimension.Should().Be(dimension);
        claim.Outcome.Should().Be(AssuranceClaimOutcome.Violated);
        claim.EvidenceIds.Should().Contain(ValidationEvidenceIdBuilder.ForFinding(finding));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("2026-01-26", true)]
    [InlineData("2025-11-25", false)]
    public void ExtensionFinding_ShouldBindDigestOnlyToTheMatchingSourceRevision(string? revision, bool sameSource)
    {
        var finding = Finding("owned-extension");
        finding.RequirementRevision = revision;
        var result = new ValidationResult();
        result.Assessments.Extensions.Add(new()
        {
            ExtensionId = "owned.extension", SpecificationRevision = "2026-01-26",
            SpecificationSha256 = new string('a', 64), Findings = [finding]
        });
        var claims = AssuranceClaimProjector.Project(result);
        var claim = claims.Single(item => !item.ClaimId.EndsWith(":assessment", StringComparison.Ordinal));
        claim.Source.Revision.Should().Be(revision ?? "2026-01-26");
        claim.Source.Sha256.Should().Be(sameSource ? new string('a', 64) : null);
        claim.Metadata["ruleId"].Should().Be(finding.RuleId);
        claim.Metadata["severity"].Should().Be(finding.Severity.ToString());
        claims.Single(item => item.ClaimId.EndsWith(":assessment", StringComparison.Ordinal))
            .EvidenceIds.Should().Contain(ValidationEvidenceIdBuilder.ForFinding(finding));
    }

    [Theory]
    [InlineData("Policy", AssuranceRequirementLevel.Policy)]
    [InlineData("operationalobjective", AssuranceRequirementLevel.OperationalObjective)]
    [InlineData("Must", AssuranceRequirementLevel.SecurityControl)]
    [InlineData("Should", AssuranceRequirementLevel.SecurityControl)]
    [InlineData("999", AssuranceRequirementLevel.SecurityControl)]
    public void HistoricalPolicyMetadata_ShouldNotConferNormativeAuthority(string level, AssuranceRequirementLevel expected)
    {
        var finding = Finding("owned-control");
        finding.Source = ValidationRuleSource.Guideline;
        finding.Category = "Security";
        finding.Metadata["requirementLevel"] = level;
        var claim = AssuranceClaimProjector.Project(Result(finding)).Single();
        claim.Authority.Should().Be(AssuranceAuthority.ProviderPolicy);
        claim.RequirementLevel.Should().Be(expected);
        claim.Outcome.Should().Be(AssuranceClaimOutcome.ReviewRequired);
    }

    [Theory]
    [InlineData(true, AssuranceDimension.Security)]
    [InlineData(false, AssuranceDimension.CapabilityContract)]
    public void ImpactAreas_ShouldOverridePlacementWithoutRequiringEveryAreaToMatch(bool security, AssuranceDimension expected)
    {
        var finding = Finding("owned-control");
        finding.ImpactAreas = security
            ? [ImpactArea.CapabilityContract, ImpactArea.AuthenticationBoundary]
            : [ImpactArea.CapabilityContract];
        var result = new ValidationResult { ProtocolCompliance = new() { Findings = [finding] } };
        AssuranceClaimProjector.Project(result).Single().Dimension.Should().Be(expected);
    }

    [Fact]
    public void AgreeingDistinctObservations_ShouldRetainEvidenceWithoutReportingAConflict()
    {
        var first = Finding("owned-component");
        var second = Finding("owned-component");
        first.Metadata["evidenceId"] = "first-observation";
        second.Metadata["evidenceId"] = "second-observation";
        first.Severity = ValidationFindingSeverity.Low;
        var claim = AssuranceClaimProjector.Project(Result(first, second)).Single();
        claim.Metadata["observationConflict"].Should().Be("false");
        claim.Metadata["observationCount"].Should().Be("2");
        claim.Metadata["severity"].Should().Be(ValidationFindingSeverity.High.ToString());
        claim.EvidenceIds.Should().Contain(["first-observation", "second-observation"]);
        claim.Outcome.Should().Be(AssuranceClaimOutcome.Violated);
    }

    private static ValidationFinding Finding(string component) => new()
    {
        RuleId = "RULE.Contract", Component = component, Category = "Tool", Source = ValidationRuleSource.Spec,
        Requirement = ProtocolRuleRequirement.Must, RequirementRevision = "2025-11-25",
        SpecReference = "https://modelcontextprotocol.io/specification/2025-11-25/schema#tool",
        ObservedOutcome = ValidationOutcome.Failed,
        Severity = ValidationFindingSeverity.High, Summary = "Observed contract issue."
    };

    private static ValidationResult Result(params ValidationFinding[] findings) =>
        new() { ToolValidation = new ToolTestResult { Findings = findings.ToList() } };
}
