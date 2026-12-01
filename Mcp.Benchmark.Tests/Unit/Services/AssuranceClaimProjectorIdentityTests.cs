using System.Text.Json;
using FluentAssertions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class AssuranceClaimProjectorIdentityTests
{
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

    private static ValidationFinding Finding(string component) => new()
    {
        RuleId = "RULE.Contract", Component = component, Category = "Tool", Source = ValidationRuleSource.Spec,
        Severity = ValidationFindingSeverity.High, Summary = "Observed contract issue."
    };

    private static ValidationResult Result(params ValidationFinding[] findings) =>
        new() { ToolValidation = new ToolTestResult { Findings = findings.ToList() } };
}
