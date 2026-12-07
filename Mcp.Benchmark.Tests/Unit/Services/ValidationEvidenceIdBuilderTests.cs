using FluentAssertions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Core.Utilities;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Infrastructure.Services.Reporting;
using System.Text.Json;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class ValidationEvidenceIdBuilderTests
{
    [Fact]
    public void ConflictingAttackObservationsKeepDistinctIdentityAcrossCanonicalReplay()
    {
        var observations = new[] { ValidationOutcome.Succeeded, ValidationOutcome.Failed }
            .Select(outcome => new AttackSimulationResult
            {
                AttackVector = "owned-control", Description = "Observed control decision",
                Outcome = outcome, AttackSuccessful = outcome == ValidationOutcome.Failed,
                DefenseSuccessful = outcome == ValidationOutcome.Succeeded
            }).ToList();
        var result = new ValidationResult { SecurityTesting = new() { AttackSimulations = observations } };
        var ids = observations.Select(ValidationEvidenceIdBuilder.ForAttackSimulation).ToArray();
        ids.Should().OnlyHaveUniqueItems().And.OnlyContain(id => !string.IsNullOrWhiteSpace(id));
        var replay = JsonSerializer.Deserialize<ValidationResult>(JsonSerializer.Serialize(result.CloneWithoutSecrets()))!;
        replay.SecurityTesting!.AttackSimulations.Select(ValidationEvidenceIdBuilder.ForAttackSimulation)
            .Should().Equal(ids);
    }

    [Fact]
    public void CanonicalReplayAndSarif_ShouldResolveEvidenceIdsAfterTransientAssessmentDataIsRemoved()
    {
        var probe = new ProbeContext
        {
            ProbeId = "probe-one", RequestId = "request-one", Method = "tools/call",
            Metadata = new() { ["rawContent"] = "private-payload" }, Reason = "private-payload"
        };
        var result = new ValidationResult
        {
            ProtocolCompliance = new ComplianceTestResult
            {
                Violations = [new ComplianceViolation
                {
                    CheckId = "RULE.Protocol", Category = "JSON-RPC", Description = "Invalid envelope",
                    Severity = ViolationSeverity.High,
                    Context = new() { ["requestHeaders"] = new { Authorization = "private-payload" } }
                }]
            },
            SecurityTesting = new SecurityTestResult
            {
                Vulnerabilities = [new SecurityVulnerability
                {
                    Id = "RULE.Vulnerability", AffectedComponent = "Search", Name = "Control failure",
                    Description = "Observed vulnerability", IsExploitable = true, Severity = VulnerabilitySeverity.High,
                    ProofOfConcept = "private-payload", ProbeContexts = [probe]
                }],
                AttackSimulations = [new AttackSimulationResult
                {
                    AttackVector = "Control.Search", Description = "Observed control failure", Outcome = ValidationOutcome.Failed,
                    Authority = ValidationRuleSource.Spec, ServerResponse = "private-payload", ProbeContexts = [probe],
                    Evidence = new() { ["request"] = "private-payload" }
                }]
            },
            ToolValidation = new ToolTestResult
            {
                ContentSafetyFindings = [new ContentSafetyFinding
                {
                    ItemName = "Search", Reason = "Observed content concern",
                    Context = new() { ["rawContent"] = "private-payload" }
                }]
            }
        };
        string[] EvidenceIds(ValidationResult source) =>
        [
            ValidationEvidenceIdBuilder.ForComplianceViolation(source.ProtocolCompliance!.Violations.Single()),
            ValidationEvidenceIdBuilder.ForSecurityVulnerability(source.SecurityTesting!.Vulnerabilities.Single()),
            ValidationEvidenceIdBuilder.ForAttackSimulation(source.SecurityTesting.AttackSimulations.Single()),
            ValidationEvidenceIdBuilder.ForContentSafetyFinding(source.ToolValidation!.ContentSafetyFindings.Single())
        ];
        var originalIds = EvidenceIds(result);
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory);
        var canonical = result.CloneWithoutSecrets();
        var json = JsonSerializer.Serialize(canonical);
        var replay = JsonSerializer.Deserialize<ValidationResult>(json)!;

        json.Should().NotContain("private-payload");
        canonical.ProtocolCompliance!.Violations.Single().Context.Should().BeEmpty();
        canonical.SecurityTesting!.Vulnerabilities.Single().ProbeContexts.Should().BeEmpty();
        canonical.SecurityTesting.AttackSimulations.Single().Evidence.Should().BeEmpty();
        result.SecurityTesting.Vulnerabilities.Single().ProbeContexts.Should().ContainSingle();
        result.ProtocolCompliance.Violations.Single().Context.Should().ContainKey("requestHeaders");
        foreach (var retained in new[] { canonical, replay, replay.CloneWithoutSecrets() })
            EvidenceIds(retained).Should().Equal(originalIds);

        using var sarif = JsonDocument.Parse(new ValidationReportRenderer().GenerateSarifReport(replay));
        var rows = sarif.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray().ToArray();
        foreach (var evidenceId in originalIds.Take(3))
        {
            var claim = replay.Assurance.Claims.Single(item => item.EvidenceIds.Contains(evidenceId, StringComparer.Ordinal));
            var row = rows.Single(item => item.GetProperty("properties").GetProperty("claimId").GetString() == claim.ClaimId);
            row.GetProperty("properties").GetProperty("evidenceIds").EnumerateArray().Select(item => item.GetString())
                .Should().Contain(evidenceId);
        }
        replay.SecurityTesting!.Vulnerabilities.Single().AffectedComponent = "search";
        ValidationEvidenceIdBuilder.ForSecurityVulnerability(replay.SecurityTesting.Vulnerabilities.Single())
            .Should().NotBe(originalIds[1], "retained exact component identity must not be weakened by sanitization");
    }

    [Theory]
    [InlineData(ValidationOutcome.Succeeded)]
    [InlineData(ValidationOutcome.Failed)]
    [InlineData(ValidationOutcome.Blocked)]
    public void OptimizedScalarIdentities_ShouldPreserveCanonicalDigestBytes(ValidationOutcome outcome)
    {
        var coverage = ValidationCoverageFactory.FromOutcome("layer-é", "Search.\"/\\\n", outcome, "Observed debt");
        var expected = CanonicalJsonDigest.ComputeObject(new
        {
            coverage.LayerId, coverage.Scope, coverage.Lane, coverage.Origin, coverage.Status,
            coverage.ObservedOutcome, coverage.Blocker, coverage.Confidence, coverage.Reason, Probe = (string?)null
        });
        ValidationEvidenceIdBuilder.ForCoverage(coverage).Should().Be($"coverage:v2:{expected}");
        string?[] identity = ["RULE", "Search.\"/\\\n", null, ""];
        ValidationEvidenceIdBuilder.ForClaim("finding", identity)
            .Should().Be($"finding:v2:{CanonicalJsonDigest.ComputeObject(identity)}");
    }

    [Fact]
    public void FindingIdentity_ShouldIncludeStructuredOutcomeAndExactMetadataButNotItsOwnReference()
    {
        var finding = new ValidationFinding
        {
            RuleId = "RULE.One", Component = "Search", Summary = "Same display text",
            Metadata = new() { ["probe"] = "a", ["scope"] = "b" }
        };
        var original = ValidationEvidenceIdBuilder.ForFinding(finding);
        finding.Metadata = new() { ["scope"] = "b", ["evidenceId"] = original, ["probe"] = "a" };
        ValidationEvidenceIdBuilder.ForFinding(finding).Should().Be(original);
        finding.GateOverride = GateOutcome.CoverageDebt;
        var debt = ValidationEvidenceIdBuilder.ForFinding(finding);
        debt.Should().NotBe(original);
        finding.GateOverride = GateOutcome.Reject;
        ValidationEvidenceIdBuilder.ForFinding(finding).Should().NotBe(debt);
        finding.GateOverride = null;
        finding.Metadata["probe"] = "A";
        ValidationEvidenceIdBuilder.ForFinding(finding).Should().NotBe(original);
        finding.Metadata["probe"] = "a";
        finding.Component = "search";
        ValidationEvidenceIdBuilder.ForFinding(finding).Should().NotBe(original);
        finding.Component = "Search";
        finding.Severity = ValidationFindingSeverity.Critical;
        ValidationEvidenceIdBuilder.ForFinding(finding).Should().NotBe(original);
    }

    [Fact]
    public void CoverageIdentity_ShouldDistinguishObservedSuccessFailureAndMissingEvidence()
    {
        var outcomes = new[] { ValidationOutcome.Succeeded, ValidationOutcome.Failed, ValidationOutcome.Error, ValidationOutcome.Unavailable };
        var ids = outcomes.Select(outcome => ValidationEvidenceIdBuilder.ForCoverage(
            ValidationCoverageFactory.FromOutcome("tools", "Search", outcome))).ToArray();
        ids.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void ProbeIdentity_ShouldRetainCorrelationButExcludePrivateDiagnostics()
    {
        var first = new ProbeContext { ProbeId = "same", Method = "tools/call", Metadata = new() { ["tool"] = "Search" } };
        var second = new ProbeContext { ProbeId = "same", Method = "tools/call", Metadata = new() { ["tool"] = "search" } };
        ValidationEvidenceIdBuilder.ForProbe(first).Should().Be(ValidationEvidenceIdBuilder.ForProbe(second));
        var differentRequest = new ProbeContext { ProbeId = "same", Method = "tools/call", RequestId = "other-request" };
        ValidationEvidenceIdBuilder.ForProbe(first).Should().NotBe(ValidationEvidenceIdBuilder.ForProbe(differentRequest));
        var differentOutcome = new ProbeContext
        { ProbeId = "same", Method = "tools/call", ResponseClassification = ProbeResponseClassification.AuthenticationChallenge };
        ValidationEvidenceIdBuilder.ForProbe(first).Should().NotBe(ValidationEvidenceIdBuilder.ForProbe(differentOutcome));
        ValidationEvidenceIdBuilder.ForExecutionError("a.b").Should().NotBe(ValidationEvidenceIdBuilder.ForExecutionError("a-b"));
    }

    [Fact]
    public void FindingIdentity_ShouldTreatImpactAreasAsASet()
    {
        var finding = new ValidationFinding { ImpactAreas = [ImpactArea.DataExposure, ImpactArea.UnsafeAutonomy] };
        var original = ValidationEvidenceIdBuilder.ForFinding(finding);
        finding.ImpactAreas = [ImpactArea.UnsafeAutonomy, ImpactArea.DataExposure, ImpactArea.DataExposure];
        ValidationEvidenceIdBuilder.ForFinding(finding).Should().Be(original);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void PartialAttribution_ShouldChangeEvidenceIdentityWithoutChangingClaimIdentity(
        bool requirement, bool revision, bool outcome)
    {
        var finding = new ValidationFinding { RuleId = "owned-rule", Component = "owned-component" };
        var result = new ValidationResult { ToolValidation = new() { Findings = [finding] } };
        var originalEvidence = ValidationEvidenceIdBuilder.ForFinding(finding);
        var originalClaim = AssuranceClaimProjector.Project(result).Single().ClaimId;
        if (requirement) finding.Requirement = ProtocolRuleRequirement.Must;
        if (revision) finding.RequirementRevision = "2025-11-25";
        if (outcome) finding.ObservedOutcome = ValidationOutcome.Unavailable;

        var attributed = ValidationEvidenceIdBuilder.ForFinding(finding);
        attributed.Should().NotBe(originalEvidence);
        attributed.Should().StartWith("structured-finding:v2:");
        AssuranceClaimProjector.Project(result).Single().ClaimId.Should().Be(originalClaim);
        ValidationEvidenceIdBuilder.ForFinding(result.CloneWithoutSecrets().ToolValidation!.Findings.Single())
            .Should().Be(attributed);
    }

    [Fact]
    public void CoverageIdentity_ShouldBindRetainedProbeFactsButNotTransientPayload()
    {
        ValidationCoverageDeclaration Coverage(string method, string raw) => new()
        {
            LayerId = "tool-surface", Scope = "owned-tool", Status = ValidationCoverageStatus.Covered,
            ObservedOutcome = ValidationOutcome.Succeeded,
            ProbeContext = new() { ProbeId = "owned-probe", Method = method, Metadata = new() { ["rawContent"] = raw } }
        };
        var first = Coverage("tools/call", "first-private-fixture");
        ValidationEvidenceIdBuilder.ForCoverage(first)
            .Should().Be(ValidationEvidenceIdBuilder.ForCoverage(Coverage("tools/call", "second-private-fixture")));
        ValidationEvidenceIdBuilder.ForCoverage(first)
            .Should().NotBe(ValidationEvidenceIdBuilder.ForCoverage(Coverage("tools/list", "first-private-fixture")));
    }
}
