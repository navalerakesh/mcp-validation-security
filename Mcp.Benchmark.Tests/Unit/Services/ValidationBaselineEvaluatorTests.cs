using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class ValidationBaselineEvaluatorTests
{
    [Fact]
    public void BaselineAdmission_ShouldRejectMissingInputsExplicitly()
    {
        var result = CreateResult("current", CertificateEligibilityStatus.Eligible);
        FluentActions.Invoking(() => ValidationBaselineEvaluator.Compare(null!, result)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => ValidationBaselineEvaluator.Compare(result, null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => ValidationBaselineEvaluator.HasAssessmentDegradation(null!)).Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("document-type")]
    [InlineData("document-version")]
    [InlineData("profile")]
    [InlineData("revision")]
    public void BaselineAdmission_ShouldRejectEachIndependentContextMismatch(string mismatch)
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Eligible);
        var current = CreateResult("current", CertificateEligibilityStatus.Eligible);
        if (mismatch == "document-type") baseline.DocumentType = "unrelated.document";
        if (mismatch == "document-version") baseline.DocumentSchemaVersion = "1.0.0";
        if (mismatch is "profile" or "revision")
            current = CreateResult("current", CertificateEligibilityStatus.Eligible, profile: new AssuranceProfileManifest
            {
                ProfileId = mismatch == "profile" ? "inventory" : baseline.Assurance.Profile.ProfileId,
                Revision = mismatch == "revision" ? "different-revision" : baseline.Assurance.Profile.Revision
            });
        if (mismatch is "profile" or "revision")
        {
            var comparison = ValidationBaselineEvaluator.Compare(baseline, current);
            comparison.IsComparable.Should().BeFalse();
            comparison.IncompatibilityReason.Should().Contain("same assurance profile");
            return;
        }
        var failure = FluentActions.Invoking(() => ValidationBaselineEvaluator.Compare(baseline, current))
            .Should().Throw<ArgumentException>().Which;
        failure.ParamName.Should().Be("baseline");
        failure.Message.Should().NotBeNullOrWhiteSpace();
        failure.Message.Should().Contain("compatible");
    }

    public static IEnumerable<object[]> ClaimTransitions()
    {
        var outcomes = new[] { AssuranceClaimOutcome.ReviewRequired, AssuranceClaimOutcome.Incomplete, AssuranceClaimOutcome.Violated, AssuranceClaimOutcome.Error };
        for (var before = 0; before < outcomes.Length; before++)
        for (var after = 0; after < outcomes.Length; after++)
            yield return [outcomes[before], outcomes[after], after > before];
    }

    [Theory]
    [MemberData(nameof(ClaimTransitions))]
    public void Compare_ShouldDistinguishWorseningFromImprovementForAnExistingClaim(AssuranceClaimOutcome before, AssuranceClaimOutcome after, bool regression)
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Eligible, "same-claim", before);
        var current = CreateResult("current", CertificateEligibilityStatus.Eligible, "same-claim", after);
        var comparison = ValidationBaselineEvaluator.Compare(baseline, current);
        comparison.IsRegression.Should().Be(regression);
        comparison.NewNonSuccessClaims.Should().HaveCount(regression ? 1 : 0);
        comparison.ResolvedNonSuccessClaimIds.Should().BeEmpty();
        if (regression)
            comparison.NewNonSuccessClaims[0].Should().Be(new BaselineClaimChange("same-claim", AssuranceDimension.Security,
                AssuranceAuthority.DeterministicSecurity, after, "component"));
    }

    public static IEnumerable<object[]> AssessmentTransitions() =>
        from area in Enumerable.Range(0, 4)
        from before in Enumerable.Range(0, 3)
        from after in Enumerable.Range(0, 3)
        select new object[] { area, before, after };

    [Theory]
    [MemberData(nameof(AssessmentTransitions))]
    public void AssessmentDegradation_ShouldRespectEachIndependentOrderedLane(int area, int before, int after)
    {
        var core = new[] { CoreConformanceStatus.Nonconformant, CoreConformanceStatus.Incomplete, CoreConformanceStatus.Conformant };
        var security = new[] { SecurityAssuranceStatus.IssuesFound, SecurityAssuranceStatus.Incomplete, SecurityAssuranceStatus.Verified };
        var operations = new[] { OperationalReadinessStatus.NotReady, OperationalReadinessStatus.Incomplete, OperationalReadinessStatus.Ready };
        var certificate = new[] { CertificateEligibilityStatus.Ineligible, CertificateEligibilityStatus.ReviewRequired, CertificateEligibilityStatus.Eligible };
        var comparison = new AssuranceBaselineComparison
        {
            ProfileId = "provider", ProfileRevision = "fixture",
            CoreConformanceBefore = core[area == 0 ? before : 2], CoreConformanceAfter = core[area == 0 ? after : 2],
            SecurityAssuranceBefore = security[area == 1 ? before : 2], SecurityAssuranceAfter = security[area == 1 ? after : 2],
            OperationalReadinessBefore = operations[area == 2 ? before : 2], OperationalReadinessAfter = operations[area == 2 ? after : 2],
            CertificateEligibilityBefore = certificate[area == 3 ? before : 2], CertificateEligibilityAfter = certificate[area == 3 ? after : 2]
        };
        ValidationBaselineEvaluator.HasAssessmentDegradation(comparison).Should().Be(after < before);
    }

    [Fact]
    public void Compare_ShouldRetainSourceVersionSignedDeltasAndStableChangeOrdering()
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Eligible,
            claimSet: [Claim("z-old", AssuranceClaimOutcome.Violated), Claim("a-old", AssuranceClaimOutcome.Incomplete)],
            evidence: new() { EvidenceCoverageRatio = 0.25, EvidenceConfidenceRatio = 0.8 });
        baseline.Run.SourceDocumentSchemaVersion = "2.1.0";
        var current = CreateResult("current", CertificateEligibilityStatus.Eligible,
            claimSet: [Claim("z-new", AssuranceClaimOutcome.Error), Claim("a-new", AssuranceClaimOutcome.Violated)],
            evidence: new() { EvidenceCoverageRatio = 0.876543, EvidenceConfidenceRatio = 0.3 });
        var comparison = ValidationBaselineEvaluator.Compare(baseline, current);
        comparison.BaselineValidationId.Should().Be("baseline");
        comparison.BaselineDocumentSchemaVersion.Should().Be("2.1.0");
        comparison.ProfileId.Should().Be(current.Assurance.Profile.ProfileId);
        comparison.ProfileRevision.Should().Be(current.Assurance.Profile.Revision);
        comparison.EvidenceCoverageDelta.Should().Be(0.6265);
        comparison.EvidenceConfidenceDelta.Should().Be(-0.5);
        comparison.NewNonSuccessClaims.Select(claim => claim.ClaimId).Should().Equal("a-new", "z-new");
        comparison.ResolvedNonSuccessClaimIds.Should().BeEmpty();
        comparison.NotObservedClaimIds.Should().Equal("a-old", "z-old");
    }

    [Fact]
    public void Compare_NewViolatedClaim_ShouldReportRegression()
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Eligible);
        var current = CreateResult("current", CertificateEligibilityStatus.Ineligible, "claim:new");

        var comparison = ValidationBaselineEvaluator.Compare(baseline, current);

        comparison.IsRegression.Should().BeTrue();
        comparison.NewNonSuccessClaims.Should().ContainSingle(change => change.ClaimId == "claim:new");
        comparison.CertificateEligibilityBefore.Should().Be(CertificateEligibilityStatus.Eligible);
        comparison.CertificateEligibilityAfter.Should().Be(CertificateEligibilityStatus.Ineligible);
    }

    [Fact]
    public void Compare_ResolvedClaimAndImprovedAssessment_ShouldNotReportRegression()
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Ineligible, "claim:old");
        var current = CreateResult("current", CertificateEligibilityStatus.Eligible, "claim:old", AssuranceClaimOutcome.Satisfied);

        var comparison = ValidationBaselineEvaluator.Compare(baseline, current);

        comparison.IsRegression.Should().BeFalse();
        comparison.ResolvedNonSuccessClaimIds.Should().Equal("claim:old");
    }

    [Theory]
    [InlineData("target")]
    [InlineData("protocol")]
    [InlineData("scope")]
    [InlineData("historical")]
    public void Compare_ShouldRejectIncomparableScopeInsteadOfTreatingFindingsAsResolved(string mismatch)
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Ineligible, "old-failure");
        var current = CreateResult("current", CertificateEligibilityStatus.Eligible);
        if (mismatch == "target") current.Run.TargetIdentitySha256 = new string('c', 64);
        if (mismatch == "protocol") current.ProtocolVersion = "2026-07-28";
        if (mismatch == "scope") current.Run.AssessmentScopeSha256 = new string('d', 64);
        if (mismatch == "historical") baseline.Run.AssessmentScopeSha256 = null;
        var comparison = ValidationBaselineEvaluator.Compare(baseline, current);
        comparison.IsComparable.Should().BeFalse();
        comparison.IncompatibilityReason.Should().Contain("matching recorded target, protocol and material assessment scope");
        comparison.ResolvedNonSuccessClaimIds.Should().BeEmpty();
        comparison.NewNonSuccessClaims.Should().BeEmpty();
    }

    [Fact]
    public void Compare_DisappearedEvidence_ShouldRemainUnresolvedAndBlockRegressionGate()
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Ineligible, "old-failure");
        var current = CreateResult("current", CertificateEligibilityStatus.Ineligible);
        var comparison = ValidationBaselineEvaluator.Compare(baseline, current);
        comparison.ResolvedNonSuccessClaimIds.Should().BeEmpty();
        comparison.NotObservedClaimIds.Should().Equal("old-failure");
        comparison.IsRegression.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, 0.7, true)]
    [InlineData(false, 0.7, true)]
    [InlineData(true, 0.8, false)]
    [InlineData(false, 0.8, false)]
    [InlineData(true, 0.9, false)]
    [InlineData(false, 0.9, false)]
    public void EvidenceOnlyChange_ShouldIndependentlyControlRegressionWithoutNewClaims(bool coverage, double currentRatio, bool regression)
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Eligible,
            evidence: new() { EvidenceCoverageRatio = 0.8, EvidenceConfidenceRatio = 0.8 });
        var current = CreateResult("current", CertificateEligibilityStatus.Eligible,
            evidence: new()
            {
                EvidenceCoverageRatio = coverage ? currentRatio : 0.8,
                EvidenceConfidenceRatio = coverage ? 0.8 : currentRatio
            });
        var comparison = ValidationBaselineEvaluator.Compare(baseline, current);
        comparison.IsRegression.Should().Be(regression);
        comparison.NewNonSuccessClaims.Should().BeEmpty();
        comparison.NotObservedClaimIds.Should().BeEmpty();
        comparison.ResolvedNonSuccessClaimIds.Should().BeEmpty();
    }

    [Theory]
    [InlineData("target", null)]
    [InlineData("target", "")]
    [InlineData("target", "not-a-digest")]
    [InlineData("scope", null)]
    [InlineData("scope", "")]
    [InlineData("scope", "not-a-digest")]
    [InlineData("protocol", null)]
    [InlineData("protocol", " \t")]
    public void MatchingMissingOrMalformedIdentities_ShouldNotEstablishComparability(string field, string? value)
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Eligible);
        var current = CreateResult("current", CertificateEligibilityStatus.Eligible);
        if (field == "target") baseline.Run.TargetIdentitySha256 = current.Run.TargetIdentitySha256 = value;
        if (field == "scope") baseline.Run.AssessmentScopeSha256 = current.Run.AssessmentScopeSha256 = value;
        if (field == "protocol") baseline.ProtocolVersion = current.ProtocolVersion = value;
        var comparison = ValidationBaselineEvaluator.Compare(baseline, current);
        comparison.IsComparable.Should().BeFalse();
        comparison.IncompatibilityReason.Should().Contain("matching recorded target, protocol and material assessment scope");
    }

    [Fact]
    public void ConflictingCurrentClaim_ShouldNotCloseThePreviouslyObservedFailure()
    {
        var baseline = CreateResult("baseline", CertificateEligibilityStatus.Ineligible, "same-claim");
        var current = CreateResult("current", CertificateEligibilityStatus.Ineligible,
            claimSet: [Claim("same-claim", AssuranceClaimOutcome.Satisfied), Claim("same-claim", AssuranceClaimOutcome.Incomplete)]);
        var comparison = ValidationBaselineEvaluator.Compare(baseline, current);
        comparison.ResolvedNonSuccessClaimIds.Should().BeEmpty();
        comparison.NotObservedClaimIds.Should().BeEmpty();
    }

    [Fact]
    public void ComparisonScope_ShouldBindSelectionsAndInputsButNotPrivateCredentialsOrRunDestinations()
    {
        var configuration = new McpValidatorConfiguration();
        configuration.Execution!.Mode = ExecutionMode.Standard;
        configuration.Validation.Categories.ToolTesting.CustomScenarios =
        [
            new() { ToolName = "read", Parameters = new Dictionary<string, object> { ["key"] = "original" } }
        ];
        var original = ValidationComparisonIdentity.ComputeScopeDigest(configuration);
        configuration.Server.Authentication = new AuthenticationConfig { Token = "private-token" };
        configuration.Reporting.OutputDirectory = "/another/report/path";
        configuration.Execution.DryRun = true;
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().Be(original);
        configuration.Validation.Categories.ToolTesting.CustomScenarios[0].Parameters!["key"] = "changed";
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().NotBe(original);
        configuration.Validation.Categories.ToolTesting.TestToolExecution = false;
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().NotBe(original);
    }

    [Theory]
    [InlineData("calibration")]
    [InlineData("retries")]
    [InlineData("response-bound")]
    [InlineData("catalog-budget")]
    [InlineData("request-budget")]
    public void ComparisonScope_ShouldBindCalibrationAndCollectionEnvelope(string change)
    {
        var configuration = new McpValidatorConfiguration();
        var original = ValidationComparisonIdentity.ComputeScopeDigest(configuration);
        if (change == "calibration") configuration.Server.Profile = McpServerProfile.Enterprise;
        if (change == "retries") configuration.TestExecution.RetryAttempts = 0;
        if (change == "response-bound") configuration.Execution!.MaxResponseBytes = 2048;
        if (change == "catalog-budget") configuration.Execution!.MaxCatalogPayloadCharacters = 2048;
        if (change == "request-budget") configuration.Execution!.MaxRequests = 16;
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().NotBe(original);
    }

    [Fact]
    public void EquivalentScopeSets_ShouldRemainComparableAcrossOrderingDuplicatesAndOriginSpelling()
    {
        var configuration = new McpValidatorConfiguration();
        configuration.Validation.Extensions = ["owned.b", "owned.a", "owned.a"];
        configuration.Execution!.AllowedHosts = ["EXAMPLE.test", "other.test"];
        configuration.Execution.AllowedOrigins = ["https://EXAMPLE.test:443/", "https://other.test"];
        var original = ValidationComparisonIdentity.ComputeScopeDigest(configuration);
        configuration.Validation.Extensions = ["owned.a", "owned.b"];
        configuration.Execution.AllowedHosts = ["other.test", "example.test", "example.test"];
        configuration.Execution.AllowedOrigins = ["https://other.test/", "https://example.test"];
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().Be(original);
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("consent")]
    [InlineData("private-addresses")]
    [InlineData("concurrency")]
    [InlineData("request-timeout")]
    [InlineData("server-timeout")]
    [InlineData("run-deadline")]
    [InlineData("backoff")]
    [InlineData("hosts")]
    [InlineData("origins")]
    public void MaterialAdmissionOrCollectionChange_ShouldChangeComparisonIdentity(string change)
    {
        var configuration = new McpValidatorConfiguration();
        var original = ValidationComparisonIdentity.ComputeScopeDigest(configuration);
        switch (change)
        {
            case "mode": configuration.Execution!.Mode = ExecutionMode.Standard; break;
            case "consent": configuration.Execution!.ConfirmElevatedRisk = true; break;
            case "private-addresses": configuration.Execution!.AllowPrivateAddresses = true; break;
            case "concurrency": configuration.Execution!.MaxConcurrency = 1; break;
            case "request-timeout": configuration.Execution!.TimeoutSeconds = 15; break;
            case "server-timeout": configuration.Server.TimeoutMs = 15000; break;
            case "run-deadline": configuration.TestExecution.GlobalTimeoutMinutes = 2; break;
            case "backoff": configuration.TestExecution.RetryDelayMs = 50; break;
            case "hosts": configuration.Execution!.AllowedHosts = ["owned.example"]; break;
            case "origins": configuration.Execution!.AllowedOrigins = ["https://owned.example"]; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().NotBe(original);
    }

    private static ValidationResult CreateResult(
        string id,
        CertificateEligibilityStatus eligibility,
        string? claimId = null,
        AssuranceClaimOutcome outcome = AssuranceClaimOutcome.Violated,
        IReadOnlyList<AssuranceClaim>? claimSet = null,
        AssuranceProfileManifest? profile = null,
        EvidenceCoverageSummary? evidence = null)
    {
        var claims = new List<AssuranceClaim>();
        if (claimId != null)
        {
            claims.Add(Claim(claimId, outcome));
        }

        var result = new ValidationResult
        {
            ValidationId = id,
            ProtocolVersion = "2025-11-25",
            Assurance = new AssuranceEvaluation
            {
                Profile = profile ?? Mcp.Benchmark.Core.Constants.AssuranceProfileCatalog.Provider,
                Claims = claimSet ?? claims,
                EvidenceSummary = evidence ?? new(),
                Assessments = new AssuranceAssessmentSet
                {
                    CoreConformance = new CoreConformanceAssessment { Status = eligibility == CertificateEligibilityStatus.Eligible ? CoreConformanceStatus.Conformant : CoreConformanceStatus.Incomplete },
                    SecurityAssurance = new SecurityAssuranceAssessment { Status = eligibility == CertificateEligibilityStatus.Eligible ? SecurityAssuranceStatus.Verified : SecurityAssuranceStatus.Incomplete },
                    OperationalReadiness = new OperationalReadinessAssessment { Status = eligibility == CertificateEligibilityStatus.Eligible ? OperationalReadinessStatus.Ready : OperationalReadinessStatus.Incomplete }
                },
                CertificateEligibility = new CertificateEligibilityAssessment
                {
                    ProfileId = "provider",
                    Status = eligibility
                }
            }
        };
        result.Run.TargetIdentitySha256 = new string('a', 64);
        result.Run.AssessmentScopeSha256 = new string('b', 64);
        return result;
    }

    private static AssuranceClaim Claim(string id, AssuranceClaimOutcome outcome) => new()
    {
        ClaimId = id, Subject = "component", Dimension = AssuranceDimension.Security,
        RequirementLevel = AssuranceRequirementLevel.SecurityControl, Authority = AssuranceAuthority.DeterministicSecurity,
        Source = new AssuranceSourceReference { Revision = "test" }, Outcome = outcome, Summary = "Test claim."
    };
}
