using System.Text.Json;
using FluentAssertions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class NativeAssessmentEvaluatorTests
{
    [Fact]
    public void CompleteNativeScope_ShouldBeAttainableWithoutClaimingOfficialConformanceOrCertification()
    {
        var result = CompleteResult();
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native);
        result.Assurance.Assessments.NativeAssessment!.Status.Should().Be(NativeAssessmentStatus.Satisfied);
        result.Assurance.Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Incomplete);
        result.Assurance.Profile.CertificateEligible.Should().BeFalse();
        result.Assurance.CertificateEligibility.Status.Should().NotBe(CertificateEligibilityStatus.Eligible);
        AssuranceExitCodeMapper.Map(result).Should().Be(0);
    }

    [Theory]
    [InlineData(ValidationOutcome.Failed, NativeAssessmentStatus.IssuesFound)]
    [InlineData(ValidationOutcome.Error, NativeAssessmentStatus.IssuesFound)]
    [InlineData(ValidationOutcome.AuthRequired, NativeAssessmentStatus.Incomplete)]
    [InlineData(ValidationOutcome.Unavailable, NativeAssessmentStatus.Incomplete)]
    [InlineData(ValidationOutcome.Cancelled, NativeAssessmentStatus.Incomplete)]
    [InlineData(ValidationOutcome.Inconclusive, NativeAssessmentStatus.Incomplete)]
    public void RequiredScope_ShouldRetainObservedOutcome(ValidationOutcome outcome, NativeAssessmentStatus expected)
    {
        var result = CompleteResult();
        result.Evidence.Coverage[0] = ValidationCoverageFactory.FromOutcome("protocol-core", "json-rpc", outcome, "Owned control.");
        NativeAssessmentEvaluator.Evaluate(result).Status.Should().Be(expected);
    }

    [Fact]
    public void MissingNativeEvidence_ShouldNotBeReplacedByAnotherLaneOrBareSatisfiedStatus()
    {
        var result = CompleteResult();
        result.Evidence.Coverage.Clear();
        result.Evidence.Coverage.Add(new()
        {
            LayerId = "protocol-core", Scope = "json-rpc", Status = ValidationCoverageStatus.Covered,
            ObservedOutcome = ValidationOutcome.Succeeded, Lane = EvaluationLane.ExternalConformance
        });
        NativeAssessmentEvaluator.Evaluate(result).Status.Should().Be(NativeAssessmentStatus.Incomplete);
        result.Assurance = new()
        {
            Profile = AssuranceProfileCatalog.Native,
            CertificateEligibility = new() { ProfileId = "native" },
            Assessments = new()
            {
                NativeAssessment = new() { Status = NativeAssessmentStatus.Satisfied, Reason = "No supporting scope." }
            }
        };
        AssuranceExitCodeMapper.Map(result).Should().Be(2);
    }

    [Fact]
    public void MissingCatalogEnumeration_ShouldNotReceiveCreditFromCategoryPass()
    {
        var result = CompleteResult();
        result.ToolValidation!.CatalogEnumeration = null;
        var assessment = NativeAssessmentEvaluator.Evaluate(result);
        assessment.Status.Should().Be(NativeAssessmentStatus.Incomplete);
        assessment.MissingScopes.Should().Contain(item => item.Scope == "tools/list" && item.Reason.Contains("enumeration"));
    }

    [Fact]
    public void MissingBootstrap_ShouldNotReceiveCreditFromDeclaredCoverage()
    {
        var result = CompleteResult();
        result.InitializationHandshake = null;
        var assessment = NativeAssessmentEvaluator.Evaluate(result);
        assessment.Status.Should().Be(NativeAssessmentStatus.Incomplete);
        assessment.MissingScopes.Should().Contain(item => item.Scope == "bootstrap-evidence");
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public void RetainedNativeSuccessLosingBootstrap_ShouldNotOverridePolicyFailure(bool failedPolicy, int expected)
    {
        var result = CompleteResult();
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native);
        result.InitializationHandshake = null;
        result.PolicyOutcome = new() { Passed = !failedPolicy, RecommendedExitCode = failedPolicy ? 1 : 0 };
        AssuranceExitCodeMapper.Map(result).Should().Be(expected);
    }

    [Fact]
    public void UnmeasuredPerformance_ShouldNotReceiveCreditFromCategoryPass()
    {
        var result = CompleteResult();
        result.PerformanceTesting!.MeasurementDisposition = PerformanceMeasurementDisposition.NotEvaluated;
        var assessment = NativeAssessmentEvaluator.Evaluate(result);
        assessment.Status.Should().Be(NativeAssessmentStatus.Incomplete);
        assessment.MissingScopes.Should().Contain(item => item.Scope == "load-testing");
    }

    [Fact]
    public void DisabledMandatoryScope_ShouldNotBecomeAnOptionalExclusion()
    {
        var result = CompleteResult();
        result.ValidationConfig.Validation.Categories.ToolTesting.TestToolDiscovery = false;
        var assessment = NativeAssessmentEvaluator.Evaluate(result);
        assessment.Status.Should().Be(NativeAssessmentStatus.Incomplete);
        assessment.MissingScopes.Should().Contain(item => item.Scope == "tools/list");
    }

    [Theory]
    [InlineData(true, NativeAssessmentStatus.Satisfied)]
    [InlineData(false, NativeAssessmentStatus.Incomplete)]
    public void CatalogAbsence_ShouldRequireRecordedAuthoritativeDeclarations(bool declarationsAvailable, NativeAssessmentStatus expected)
    {
        var result = CompleteResult();
        result.Evidence.Coverage[1] = ValidationCoverageFactory.FromOutcome("tool-surface", "tools/list", ValidationOutcome.Skipped);
        result.ToolValidation!.Status = TestStatus.Skipped;
        result.CapabilitySnapshot = new()
        {
            IsSuccessful = true,
            Payload = new() { CapabilityDeclarationsAvailable = declarationsAvailable, AdvertisedCapabilities = [] }
        };
        var assessment = NativeAssessmentEvaluator.Evaluate(result);
        assessment.Status.Should().Be(expected);
        assessment.RequiredScopes.Single(item => item.Scope == "tools/list").Outcome.Should()
            .Be(declarationsAvailable ? ValidationOutcome.NotApplicable : ValidationOutcome.Skipped);
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native);
        result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, ValidationPolicyModes.Strict);
        result.PolicyOutcome.Passed.Should().Be(declarationsAvailable);
        if (declarationsAvailable) AssuranceExitCodeMapper.Map(result).Should().Be(0);
    }

    [Fact]
    public void DuplicateConflict_ShouldRetainFailureAndBeOrderIndependent()
    {
        var result = CompleteResult();
        result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome("protocol-core", "json-rpc", ValidationOutcome.Failed));
        var before = NativeAssessmentEvaluator.Evaluate(result);
        result.Evidence.Coverage.Reverse();
        var after = NativeAssessmentEvaluator.Evaluate(result);
        before.Status.Should().Be(NativeAssessmentStatus.IssuesFound);
        JsonSerializer.Serialize(after).Should().Be(JsonSerializer.Serialize(before));
    }

    [Fact]
    public void MissingPlannedScenario_ShouldRemainDebtEvenWhenAllRecordedCategoriesPass()
    {
        var result = CompleteResult();
        result.Run.NativeScopeInventory = [new("tool-surface", "missing-runtime-check")];
        var assessment = NativeAssessmentEvaluator.Evaluate(result);
        assessment.Status.Should().Be(NativeAssessmentStatus.Incomplete);
        assessment.MissingScopes.Should().Contain(item => item.Scope == "missing-runtime-check");
        result.Run.NativeScopeInventory = null;
        NativeAssessmentEvaluator.Evaluate(result).MissingScopes.Should().Contain(item => item.Scope == "scenario-inventory");
    }

    [Theory]
    [InlineData(ExecutionMode.Safe)]
    [InlineData((ExecutionMode)999)]
    public void UnadmittedExecutionMode_ShouldNeverSatisfyNative(ExecutionMode mode)
    {
        var result = CompleteResult();
        result.Run.ExecutionMode = mode;
        NativeAssessmentEvaluator.Evaluate(result).Status.Should().Be(NativeAssessmentStatus.Incomplete);
    }

    [Fact]
    public void PolicyFailureAndCancellation_ShouldRetainExitPrecedence()
    {
        var result = CompleteResult();
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native);
        result.PolicyOutcome = new() { Passed = false, RecommendedExitCode = 1 };
        AssuranceExitCodeMapper.Map(result).Should().Be(1);
        result.Run.TerminationOutcome = ValidationOutcome.Cancelled;
        AssuranceExitCodeMapper.Map(result).Should().Be(124);
    }

    [Fact]
    public void StrictNativePolicy_ShouldNotRequireUnselectedOfficialEvidenceOrDisabledOptionalWork()
    {
        var result = CompleteResult();
        var performance = result.ValidationConfig.Validation.Categories.PerformanceTesting;
        performance.TestConcurrentRequests = performance.TestResponseTimes = performance.TestThroughput = false;
        var index = result.Evidence.Coverage.FindIndex(item => item.LayerId == "performance");
        result.Evidence.Coverage[index] = ValidationCoverageFactory.FromOutcome("performance", "load-testing", ValidationOutcome.Skipped);
        result.PerformanceTesting = null;
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native);
        result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, ValidationPolicyModes.Strict);
        result.Assurance.Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Incomplete);
        result.Assurance.Assessments.NativeAssessment!.ExcludedScopes.Should().Contain(item => item.Scope == "load-testing");
        result.PolicyOutcome.Passed.Should().BeTrue();
        AssuranceExitCodeMapper.Map(result).Should().Be(0);
    }

    [Theory]
    [InlineData(EvaluationLane.ExtensionReadiness)]
    [InlineData(EvaluationLane.ExternalConformance)]
    [InlineData(EvaluationLane.ControlledApplication)]
    public void NativePolicy_ShouldRetainObservedIndependentFailures(EvaluationLane lane)
    {
        var result = CompleteResult();
        result.Evidence.Coverage.Add(new()
        {
            LayerId = "independent", Scope = "observed-failure", Lane = lane,
            Status = ValidationCoverageStatus.Covered, ObservedOutcome = ValidationOutcome.Failed
        });
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native);
        result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, ValidationPolicyModes.Strict);
        result.Assurance.Assessments.NativeAssessment!.Status.Should().Be(NativeAssessmentStatus.Satisfied);
        result.PolicyOutcome.Passed.Should().BeFalse();
        AssuranceExitCodeMapper.Map(result).Should().Be(1);
    }

    [Fact]
    public void RequestedExtensionWithoutEvidence_ShouldRemainAnAdditionalPolicyRequirement()
    {
        var result = CompleteResult();
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native,
            new() { RequiredExtensionIds = ["owned.extension"] });
        result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, ValidationPolicyModes.Strict);
        result.Assurance.Assessments.NativeAssessment!.Status.Should().Be(NativeAssessmentStatus.Satisfied);
        result.PolicyOutcome.Passed.Should().BeFalse();
    }

    internal static ValidationResult CompleteResult()
    {
        var result = new ValidationResult
        {
            OverallStatus = ValidationStatus.Passed, ProtocolVersion = "2025-11-25",
            ProtocolCompliance = new() { Status = TestStatus.Passed },
            ToolValidation = new() { Status = TestStatus.Passed, CatalogEnumeration = Enumeration() },
            ResourceTesting = new() { Status = TestStatus.Passed, CatalogEnumeration = Enumeration() },
            PromptTesting = new() { Status = TestStatus.Passed, CatalogEnumeration = Enumeration() },
            SecurityTesting = new() { Status = TestStatus.Passed },
            PerformanceTesting = new()
            {
                Status = TestStatus.Passed, MeasurementDisposition = PerformanceMeasurementDisposition.Captured,
                LoadTesting = new() { TotalRequests = 1, SuccessfulRequests = 1, TimingSampleCount = 1 }
            },
            ErrorHandling = new() { Status = TestStatus.Passed }
        };
        result.ValidationConfig.Assurance.Profile = "native";
        result.ValidationConfig.Execution!.Mode = ExecutionMode.Standard;
        result.Run.ExecutionMode = ExecutionMode.Standard;
        result.Run.NativeScopeInventory = [];
        result.InitializationHandshake = new()
        {
            IsSuccessful = true,
            Payload = new()
            {
                ProtocolVersion = result.ProtocolVersion,
                ServerInfo = new() { Name = "owned-native-fixture", Version = "1" },
                Capabilities = new()
            }
        };
        result.CapabilitySnapshot = new()
        {
            IsSuccessful = true,
            Payload = new() { CapabilityDeclarationsAvailable = true, AdvertisedCapabilities = ["tools", "resources", "prompts"] }
        };
        foreach (var category in ValidationCategoryCoverageCatalog.Get(result.ValidationConfig.Validation.Categories, result))
            result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome(category.LayerId, category.Scope, ValidationOutcome.Succeeded));
        return result;
    }

    private static CatalogEnumerationEvidence Enumeration() => new()
    {
        Termination = CatalogEnumerationTermination.Complete, IsComplete = true, PageAttempts = 1, ParsedPages = 1
    };
}
