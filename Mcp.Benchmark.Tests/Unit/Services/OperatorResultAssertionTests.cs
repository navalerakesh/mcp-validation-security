using System.Text.Json;
using FluentAssertions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Infrastructure.Scenarios;
using Mcp.Benchmark.Core.Utilities;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class OperatorResultAssertionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AggregateAdmissionIncludesPrivateAssertionBytesAtTheExactLimit(bool exceedsLimit)
    {
        var configuration = new ToolTestingConfig();
        for (var index = 0; index < 16; index++)
            configuration.CustomScenarios.Add(new()
            {
                ToolName = "owned-" + index,
                Parameters = new() { ["x"] = new string('x', 65524) },
                ResultAssertion = new()
                {
                    Pointer = "/ok",
                    Expected = JsonSerializer.SerializeToElement(exceedsLimit && index == 15 ? 10 : 0)
                }
            });
        // Each case has 65,532 argument bytes and four assertion bytes: exactly 1 MiB in total.
        var capture = () => ToolScenarioInputs.CaptureScenarios(configuration);
        if (exceedsLimit)
            capture.Should().Throw<ArgumentException>().WithMessage("*result assertions exceed the aggregate byte limit*");
        else capture().Should().HaveCount(16);
    }

    [Fact]
    public void AssertionAndCanonicalClone_ShouldStripProbeDiagnosticsWhilePreservingIdentityAndOutcome()
    {
        const string privateValue = "private-probe-diagnostic-canary";
        var probe = new ProbeContext
        {
            ProbeId = "owned-probe", RequestId = "owned-request", Method = "tools/call",
            Transport = "http", ProtocolVersion = "2025-11-25", StatusCode = 401,
            ResponseClassification = ProbeResponseClassification.AuthenticationChallenge,
            Reason = privateValue, Metadata = new() { ["diagnostic"] = privateValue }
        };
        var observed = OperatorResultAssertions.Incomplete("owned-tool", TestStatus.AuthRequired, probe: probe);
        JsonSerializer.Serialize(observed).Should().NotContain(privateValue);
        observed.ProbeContext!.RequestId.Should().Be("owned-request");
        observed.Outcome.Should().Be(ValidationOutcome.AuthRequired);
        var unsafeCoverage = new ValidationCoverageDeclaration
        {
            LayerId = OperatorResultAssertions.LayerId, Scope = OperatorResultAssertions.Scope("owned-tool"),
            Status = ValidationCoverageStatus.AuthRequired, ObservedOutcome = ValidationOutcome.AuthRequired,
            ProbeContext = probe
        };
        var result = new ValidationResult
        {
            ToolValidation = new() { ToolResults = [new() { ToolName = "owned-tool", ResultAssertion = unsafeCoverage }] }
        };
        result.Evidence.Coverage.Add(unsafeCoverage);
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory);
        var clone = result.CloneWithoutSecrets();
        JsonSerializer.Serialize(clone).Should().NotContain(privateValue);
        clone.Evidence.Coverage.Single().ProbeContext!.RequestId.Should().Be("owned-request");
        clone.Evidence.Coverage.Single().Outcome.Should().Be(ValidationOutcome.AuthRequired);
        ValidationEvidenceIdBuilder.ForCoverage(unsafeCoverage).Should()
            .Be(ValidationEvidenceIdBuilder.ForCoverage(clone.Evidence.Coverage.Single()));
        clone.Assurance.Claims.Single().EvidenceIds.Should()
            .Contain(ValidationEvidenceIdBuilder.ForCoverage(clone.Evidence.Coverage.Single()));
        probe.Reason.Should().Be(privateValue, "the transient input must not be mutated");
    }

    [Theory]
    [InlineData("/value", "42", """{"value":42}""", ValidationOutcome.Succeeded)]
    [InlineData("/value", "42", """{"value":42.0}""", ValidationOutcome.Succeeded)]
    [InlineData("/value", "1e2", """{"value":100}""", ValidationOutcome.Succeeded)]
    [InlineData("/value", "42", """{"value":"42"}""", ValidationOutcome.Failed)]
    [InlineData("/value", "null", """{"value":null}""", ValidationOutcome.Succeeded)]
    [InlineData("/value", "null", "{}", ValidationOutcome.Failed)]
    [InlineData("/value", "true", """{"value":1}""", ValidationOutcome.Failed)]
    [InlineData("/value", "\"A\"", """{"value":"a"}""", ValidationOutcome.Failed)]
    [InlineData("/a~1b/~0key/0", "false", """{"a/b":{"~key":[false]}}""", ValidationOutcome.Succeeded)]
    [InlineData("/value/01", "42", """{"value":[0,42]}""", ValidationOutcome.Failed)]
    public void ScalarAssertion_ShouldPreserveTypedEqualityAndMissingNullDistinction(
        string pointer, string expected, string payload, ValidationOutcome outcome)
    {
        var captured = OperatorResultAssertions.Capture(new()
        {
            Pointer = pointer, Expected = JsonSerializer.Deserialize<JsonElement>(expected)
        });
        var evidence = OperatorResultAssertions.EvaluateCompleted("owned-tool", captured, JsonSerializer.Deserialize<JsonElement>(payload));
        evidence.Outcome.Should().Be(outcome);
        evidence.Scope.Should().Be(OperatorResultAssertions.Scope("owned-tool"));
        evidence.Lane.Should().Be(EvaluationLane.Baseline);
    }

    [Theory]
    [InlineData("", "42")]
    [InlineData("#/value", "42")]
    [InlineData("value", "42")]
    [InlineData("/value~", "42")]
    [InlineData("/value~2", "42")]
    [InlineData("/value", "{}")]
    [InlineData("/value", "[]")]
    public void InvalidConfiguration_ShouldFailWithoutEchoingPrivateValues(string pointer, string expected)
    {
        var configure = () => OperatorResultAssertions.Capture(new()
        {
            Pointer = pointer, Expected = JsonSerializer.Deserialize<JsonElement>(expected)
        });
        configure.Should().Throw<ArgumentException>().Which.Message.Should().StartWith("ResultAssertion.");
    }

    [Fact]
    public void Capture_ShouldRequireExpectedAndBoundThePrivateDeclaration()
    {
        OperatorResultAssertions.Capture(new()
        {
            Pointer = "/" + new string('x', 511), Expected = JsonSerializer.SerializeToElement(new string('x', 4094))
        }).Expected.GetString().Should().HaveLength(4094);
        FluentActions.Invoking(() => OperatorResultAssertions.Capture(new() { Pointer = "/value" }))
            .Should().Throw<ArgumentException>();
        foreach (var pointer in new[] { "/" + new string('x', 512), string.Concat(Enumerable.Repeat("/x", 17)) })
            FluentActions.Invoking(() => OperatorResultAssertions.Capture(new()
                { Pointer = pointer, Expected = JsonSerializer.SerializeToElement(1) })).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => OperatorResultAssertions.Capture(new()
            { Pointer = "/value", Expected = JsonSerializer.SerializeToElement(new string('x', 4096)) }))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void PublicClone_ShouldRemoveTheAssertionWithoutChangingItsPrivateScopeIdentity()
    {
        var configuration = new McpValidatorConfiguration();
        configuration.Validation.Categories.ToolTesting.CustomScenarios.Add(new()
        {
            ToolName = "owned-tool", ResultAssertion = new()
            {
                Pointer = "/private-pointer-canary", Expected = JsonSerializer.SerializeToElement("private-expected-canary")
            }
        });
        var digest = ValidationComparisonIdentity.ComputeScopeDigest(configuration);
        var clone = configuration.CloneWithoutSecrets();
        var json = JsonSerializer.Serialize(clone);
        json.Should().NotContain("private-pointer-canary").And.NotContain("private-expected-canary");
        configuration.Validation.Categories.ToolTesting.CustomScenarios[0].ResultAssertion.Should().NotBeNull();
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().Be(digest);
        configuration.Validation.Categories.ToolTesting.CustomScenarios[0].ResultAssertion!.Expected = JsonSerializer.SerializeToElement(43);
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().NotBe(digest);
    }

    [Fact]
    public void InputPlanDigest_ShouldPreserveUnassertedScenariosAndBindPrivateAssertions()
    {
        var categories = new ValidationScenarios();
        var scenario = new ToolTestScenario { ToolName = "owned-tool", Parameters = new() { ["query"] = "owned" } };
        categories.ToolTesting.CustomScenarios.Add(scenario);
        var inputs = ToolScenarioInputs.CaptureScenarios(categories.ToolTesting);
        var legacyShape = inputs.ToDictionary(item => item.Key,
            item => new { item.Value.Arguments, item.Value.ClientInputRounds }, StringComparer.Ordinal);
        var original = InvocationSelection.Describe(categories).Single().InputsSha256;
        original.Should().Be(CanonicalJsonDigest.ComputeObject(legacyShape));
        scenario.ResultAssertion = new() { Pointer = "/value", Expected = JsonSerializer.SerializeToElement(42) };
        FluentActions.Invoking(() => ToolScenarioInputs.CapturePositiveScenarios(categories.ToolTesting))
            .Should().Throw<ArgumentException>().WithMessage("*Argument-only capture cannot discard*");
        var withAssertion = InvocationSelection.Describe(categories).Single().InputsSha256;
        withAssertion.Should().NotBe(original);
        scenario.ResultAssertion.Expected = JsonSerializer.SerializeToElement(43);
        InvocationSelection.Describe(categories).Single().InputsSha256.Should().NotBe(withAssertion);
    }

    [Theory]
    [InlineData(true, NativeAssessmentStatus.Satisfied, 0)]
    [InlineData(false, NativeAssessmentStatus.IssuesFound, 1)]
    [InlineData(null, NativeAssessmentStatus.Incomplete, 1)]
    public async Task ScenarioCoverage_ShouldGateOperatorOutcomeWithoutChangingCoreConformance(
        bool? matches, NativeAssessmentStatus expected, int exit)
    {
        var result = await AssessedResult(matches);
        result.Assurance.Assessments.NativeAssessment!.Status.Should().Be(expected);
        result.Assurance.Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Incomplete);
        AssuranceExitCodeMapper.Map(result).Should().Be(exit);
        var claim = result.Assurance.Claims.Single(item => item.Subject == OperatorResultAssertions.Scope("owned-tool"));
        claim.Dimension.Should().Be(AssuranceDimension.Operations);
        claim.Authority.Should().Be(AssuranceAuthority.ProviderPolicy);
        claim.EvidenceIds.Should().ContainSingle();
        claim.Summary.Should().Contain("owned-tool");
        JsonSerializer.Serialize(result.CloneWithoutSecrets()).Should().NotContain("private-pointer-canary");
    }

    [Fact]
    public async Task ComparableReruns_ShouldDetectFailureAndOnlyClearItOnObservedSuccess()
    {
        var baseline = await AssessedResult(true);
        var failed = await AssessedResult(false);
        var unavailable = await AssessedResult(null);
        var restored = await AssessedResult(true);
        var changed = ValidationBaselineEvaluator.Compare(baseline, failed);
        changed.IsComparable.Should().BeTrue();
        changed.IsRegression.Should().BeTrue();
        changed.NewNonSuccessClaims.Should().Contain(item => item.Subject == OperatorResultAssertions.Scope("owned-tool"));
        var missing = ValidationBaselineEvaluator.Compare(failed, unavailable);
        missing.ResolvedNonSuccessClaimIds.Should().BeEmpty();
        var recovered = ValidationBaselineEvaluator.Compare(failed, restored);
        recovered.ResolvedNonSuccessClaimIds.Should().Contain(
            failed.Assurance.Claims.Single(item => item.Subject == OperatorResultAssertions.Scope("owned-tool")).ClaimId);
        recovered.IsRegression.Should().BeFalse();
        var changedExpectation = await AssessedResult(true, 43);
        var incompatible = ValidationBaselineEvaluator.Compare(failed, changedExpectation);
        incompatible.IsComparable.Should().BeFalse();
        incompatible.ResolvedNonSuccessClaimIds.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "balanced", 0)]
    [InlineData(false, "balanced", 1)]
    [InlineData(null, "balanced", 1)]
    [InlineData(null, "strict", 1)]
    [InlineData(null, "advisory", 0)]
    public async Task FirstInventoryRun_ShouldGateTheOptedInAssertionWithoutABaseline(bool? matches, string mode, int exit)
    {
        var result = await AssessedResult(matches);
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory);
        result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, mode);
        AssuranceExitCodeMapper.Map(result).Should().Be(exit);
        var claim = result.Assurance.Claims.Single(item => item.Subject == OperatorResultAssertions.Scope("owned-tool"));
        claim.Outcome.Should().Be(matches == true ? AssuranceClaimOutcome.Satisfied :
            matches == false ? AssuranceClaimOutcome.Violated : AssuranceClaimOutcome.Incomplete);
        if (exit == 1)
        {
            result.PolicyOutcome.BlockingClaimIds.Should().Contain(claim.ClaimId);
            claim.Remediation.Should().NotBeNullOrWhiteSpace();
        }
        else result.PolicyOutcome.BlockingClaimIds.Should().NotContain(claim.ClaimId);
    }

    private static async Task<ValidationResult> AssessedResult(bool? matches, int expectedValue = 42)
    {
        var result = NativeAssessmentEvaluatorTests.CompleteResult();
        var assertion = new ToolResultAssertionConfig { Pointer = "/private-pointer-canary", Expected = JsonSerializer.SerializeToElement(expectedValue) };
        result.ValidationConfig.Validation.Categories.ToolTesting.CustomScenarios.Add(new()
            { ToolName = "owned-tool", ResultAssertion = assertion });
        if (matches.HasValue)
            result.ToolValidation!.ToolResults.Add(new()
            {
                ToolName = "owned-tool", Status = TestStatus.Passed, ExecutionSuccessful = true, ReadOnlyHint = true,
                ResultAssertion = OperatorResultAssertions.EvaluateCompleted("owned-tool", OperatorResultAssertions.Capture(assertion),
                    JsonSerializer.SerializeToElement(new Dictionary<string, int> { ["private-pointer-canary"] = matches.Value ? expectedValue : expectedValue - 1 }))
            });
        var pack = new OperatorResultAssertionScenarioPack(result.ValidationConfig.Validation.Categories.ToolTesting);
        var scenario = pack.GetScenarios().Single();
        var execution = await scenario.ExecuteAsync(new()
        {
            ServerConfig = result.ServerConfig, ValidationResult = result, ValidationConfiguration = result.ValidationConfig,
            ApplicabilityContext = new()
            {
                NegotiatedProtocolVersion = "2025-11-25", SchemaVersion = "2025-11-25", Transport = "http", AccessMode = "public"
            }
        }, CancellationToken.None);
        result.Evidence.Coverage.AddRange(execution.Coverage);
        result.Evidence.Observations.AddRange(execution.Observations);
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native);
        result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, ValidationPolicyModes.Balanced);
        result.Run.TargetIdentitySha256 = new string('a', 64);
        result.Run.AssessmentScopeSha256 = ValidationComparisonIdentity.ComputeScopeDigest(result.ValidationConfig);
        return result;
    }
}
