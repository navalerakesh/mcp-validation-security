using FluentAssertions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Xunit;

namespace Mcp.Benchmark.Tests.Unit.Services;

public class ValidationCalibrationTests
{
    [Theory]
    [InlineData(McpServerProfile.Public, 9, 9)]
    [InlineData(McpServerProfile.Public, 10, 2)]
    [InlineData(McpServerProfile.Public, 11, 3)]
    [InlineData(McpServerProfile.Authenticated, 11, 11)]
    public void InitialCalibrationOnlyReducesLargePublicProbesAndRoundsUp(
        McpServerProfile profile, int requested, int expected)
    {
        ValidationCalibration.GetInitialPerformanceProbeConcurrency(new() { Profile = profile }, requested)
            .Should().Be(expected);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public void AnyObservedFailurePreventsIncreasingPublicProbePressure(int failed, int limited, int transient)
    {
        ValidationCalibration.ShouldEscalatePerformanceProbe(new() { Profile = McpServerProfile.Public },
            2, 10, failed, limited, transient).Should().BeFalse();
    }

    [Theory]
    [InlineData(McpServerProfile.Public, 3, 10, 20)]
    [InlineData(McpServerProfile.Public, 6, 10, 30)]
    [InlineData(McpServerProfile.Public, 10, 10, 50)]
    [InlineData(McpServerProfile.Authenticated, 6, 10, 50)]
    public void ProbePopulationUsesTheAdmittedRoundRatherThanFullTargetPressure(
        McpServerProfile profile, int current, int target, int requests)
    {
        ValidationCalibration.GetPerformanceProbeRequestCount(new() { Profile = profile }, current, target)
            .Should().Be(requests);
    }

    [Theory]
    [InlineData("initialize", false)]
    [InlineData("tools/list", false)]
    [InlineData("resources/list", false)]
    [InlineData("prompts/list", false)]
    [InlineData("tools/call", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData(null, false)]
    public void StrictAuthenticationAttributionDistinguishesDiscoveryFromActiveOperations(string? method, bool sensitive)
    {
        ValidationCalibration.IsSensitiveMethod(method).Should().Be(sensitive);
        var scenario = new AuthenticationScenario
        {
            Method = method!, TestType = "Invalid Token",
            AssessmentDisposition = AuthenticationAssessmentDisposition.Insecure
        };
        ValidationCalibration.IsBlockingAuthenticationFailure(scenario, McpServerProfile.Enterprise).Should().Be(sensitive);
        ValidationCalibration.GetAuthenticationVulnerabilitySeverity(scenario, McpServerProfile.Enterprise)
            .Should().Be(sensitive ? VulnerabilitySeverity.Critical : VulnerabilitySeverity.High);
        scenario.TestType = "vALid tOKen";
        ValidationCalibration.IsBlockingAuthenticationFailure(scenario, McpServerProfile.Enterprise).Should().BeFalse();
        scenario.AssessmentDisposition = AuthenticationAssessmentDisposition.Inconclusive;
        ValidationCalibration.GetAuthenticationVulnerabilitySeverity(scenario, McpServerProfile.Enterprise)
            .Should().Be(VulnerabilitySeverity.Low);
    }

    [Theory]
    [InlineData(17, 20, 500, true)]
    [InlineData(16, 20, 500, false)]
    [InlineData(17, 20, 501, false)]
    [InlineData(0, 0, 0, false)]
    public void AdvisoryCalibrationRequiresTheInclusiveObservedPopulationAndLatencyBounds(
        int successful, int total, double latency, bool advisory)
    {
        var result = new PerformanceTestResult
        {
            Status = TestStatus.Failed,
            LoadTesting = new()
            {
                TotalRequests = total, SuccessfulRequests = successful,
                FailedRequests = total - successful, AverageResponseTimeMs = latency
            }
        };
        ValidationCalibration.ShouldTreatPerformanceAsAdvisory(new() { Profile = McpServerProfile.Public }, result)
            .Should().Be(advisory);
    }

    [Theory]
    [InlineData(0, 10, 20, 5, 0)]
    [InlineData(1, 10, 0, 5, 0)]
    [InlineData(1, 4, 20, 4, 8)]
    [InlineData(1, 3, 20, 4, 9.3)]
    [InlineData(5, 4, 20, 4, 20)]
    [InlineData(1, 0, 20, 4, 20)]
    public void ExposurePenaltyUsesBoundedCoverageAndRetainsItsMinimum(
        int affected, int total, double maximum, double minimum, double expected)
    {
        ValidationCalibration.CalculateRelativeExposurePenalty(affected, total, maximum, minimum).Should().Be(expected);
    }

    [Theory]
    [InlineData("authentication")]
    [InlineData("attack")]
    [InlineData("finding")]
    [InlineData("vulnerability")]
    public void OneBlockingSecurityObservationCannotBeHiddenByUnrelatedNonblockingEvidence(string kind)
    {
        var result = new ValidationResult { ServerProfile = McpServerProfile.Enterprise, SecurityTesting = new() };
        var security = result.SecurityTesting;
        security.AuthenticationTestResult = new() { TestScenarios = [new() { AssessmentDisposition = AuthenticationAssessmentDisposition.Inconclusive }] };
        security.AttackSimulations.Add(new() { AttackSuccessful = false, DefenseSuccessful = false });
        security.Findings.Add(new() { GateOverride = GateOutcome.Note });
        security.Vulnerabilities.Add(new() { Severity = VulnerabilitySeverity.High });
        ValidationCalibration.HasBlockingSecurityFailure(result).Should().BeFalse();
        switch (kind)
        {
            case "authentication":
                security.AuthenticationTestResult.TestScenarios.Add(new()
                {
                    Method = "tools/call", TestType = "Invalid Token",
                    AssessmentDisposition = AuthenticationAssessmentDisposition.Insecure
                });
                break;
            case "attack": security.AttackSimulations.Add(new() { AttackSuccessful = true, DefenseSuccessful = false }); break;
            case "finding": security.Findings.Add(new() { GateOverride = GateOutcome.Reject }); break;
            case "vulnerability": security.Vulnerabilities.Add(new() { Severity = VulnerabilitySeverity.Critical }); break;
        }
        ValidationCalibration.HasBlockingSecurityFailure(result).Should().BeTrue();
    }

    [Fact]
    public void GetFunctionalProbeConcurrency_WithAuthenticatedProfile_ShouldSerializeFunctionalProbes()
    {
        var serverConfig = new McpServerConfig { Profile = McpServerProfile.Authenticated };

        var concurrency = ValidationCalibration.GetFunctionalProbeConcurrency(serverConfig, 10);

        concurrency.Should().Be(1);
    }

    [Fact]
    public void GetInitialPerformanceProbeConcurrency_WithPublicProfile_ShouldStartAtReducedCalibrationLevel()
    {
        var serverConfig = new McpServerConfig { Profile = McpServerProfile.Public };

        var initialConcurrency = ValidationCalibration.GetInitialPerformanceProbeConcurrency(serverConfig, 100);

        initialConcurrency.Should().Be(20);
    }

    [Fact]
    public void ShouldEscalatePerformanceProbe_WithStablePublicCalibrationRound_ShouldEscalate()
    {
        var serverConfig = new McpServerConfig { Profile = McpServerProfile.Public };

        var shouldEscalate = ValidationCalibration.ShouldEscalatePerformanceProbe(
            serverConfig,
            currentConcurrency: 20,
            targetConcurrency: 100,
            failedRequests: 0,
            rateLimitedRequests: 0,
            transientFailures: 0);

        shouldEscalate.Should().BeTrue();
    }

    [Fact]
    public void ShouldEscalatePerformanceProbe_WithNonPublicProfile_ShouldNotEscalate()
    {
        var serverConfig = new McpServerConfig { Profile = McpServerProfile.Authenticated };

        var shouldEscalate = ValidationCalibration.ShouldEscalatePerformanceProbe(
            serverConfig,
            currentConcurrency: 20,
            targetConcurrency: 100,
            failedRequests: 0,
            rateLimitedRequests: 0,
            transientFailures: 0);

        shouldEscalate.Should().BeFalse();
    }

    [Fact]
    public void GetOperationalReadinessScore_WithPublicPartialFailuresAndStableMetrics_ShouldUseAdvisoryFloor()
    {
        var serverConfig = new McpServerConfig { Profile = McpServerProfile.Public };
        var performanceResult = new PerformanceTestResult
        {
            Status = TestStatus.Failed,
            Score = 55,
            LoadTesting = new LoadTestResult
            {
                TotalRequests = 20,
                SuccessfulRequests = 18,
                FailedRequests = 2,
                AverageResponseTimeMs = 250,
                ConnectionErrors = new List<string>()
            }
        };

        var readiness = ValidationCalibration.GetOperationalReadinessScore(serverConfig, performanceResult);

        readiness.Should().Be(ValidationCalibration.AdvisoryPerformanceScore);
    }

    [Fact]
    public void ApplyPerformanceOutcomeCalibration_WithPublicPartialFailures_ShouldRecordStructuredOverrideAudit()
    {
        var serverConfig = new McpServerConfig { Profile = McpServerProfile.Public };
        var performanceResult = new PerformanceTestResult
        {
            Status = TestStatus.Failed,
            Score = 55,
            LoadTesting = new LoadTestResult
            {
                TotalRequests = 20,
                SuccessfulRequests = 18,
                FailedRequests = 2,
                AverageResponseTimeMs = 250,
                ConnectionErrors = new List<string>()
            }
        };

        ValidationCalibration.ApplyPerformanceOutcomeCalibration(serverConfig, performanceResult);
        ValidationCalibration.ApplyPerformanceOutcomeCalibration(serverConfig, performanceResult);

        performanceResult.Status.Should().Be(TestStatus.Skipped);
        performanceResult.Score.Should().Be(ValidationCalibration.AdvisoryPerformanceScore);
        performanceResult.CalibrationOverrides.Should().ContainSingle();

        var overrideRecord = performanceResult.CalibrationOverrides.Single();
        overrideRecord.RuleId.Should().Be(ValidationFindingRuleIds.PerformancePublicRemoteAdvisory);
        overrideRecord.AffectedTests.Should().ContainSingle().Which.Should().Be("performance/load-testing");
        overrideRecord.BeforeStatus.Should().Be(TestStatus.Failed);
        overrideRecord.AfterStatus.Should().Be(TestStatus.Skipped);
        overrideRecord.BeforeScore.Should().Be(55);
        overrideRecord.AfterScore.Should().Be(ValidationCalibration.AdvisoryPerformanceScore);
        overrideRecord.BeforeSeverity.Should().Be(ValidationFindingSeverity.Medium);
        overrideRecord.AfterSeverity.Should().Be(ValidationFindingSeverity.Info);
        overrideRecord.ChangedComponentStatus.Should().BeTrue();
        overrideRecord.ChangedDeterministicVerdict.Should().BeFalse();
        overrideRecord.Inputs.Should().Contain("serverProfile", "Public");
        overrideRecord.Inputs.Should().Contain("totalRequests", "20");
        overrideRecord.Inputs.Should().Contain("successfulRequests", "18");
        overrideRecord.Inputs.Should().Contain("failedRequests", "2");
        overrideRecord.Inputs.Should().Contain("successRatio", "0.900");
        overrideRecord.Inputs.Should().Contain("averageResponseTimeMs", "250.0");
        overrideRecord.Inputs.Should().Contain("advisoryScoreFloor", "70.0");

        var finding = performanceResult.Findings.Should()
            .ContainSingle(finding => finding.RuleId == ValidationFindingRuleIds.PerformancePublicRemoteAdvisory)
            .Subject;
        finding.Metadata.Should().Contain("calibrationOverride", "true");
        finding.Metadata.Should().Contain("beforeSeverity", "Medium");
        finding.Metadata.Should().Contain("afterSeverity", "Info");
        finding.Metadata.Should().Contain("changedDeterministicVerdict", "false");
        finding.Summary.Should().NotBeNullOrWhiteSpace();
        finding.Recommendation.Should().NotBeNullOrWhiteSpace();
        finding.Category.Should().Be("Performance");
        finding.Component.Should().Be("load-testing");
        performanceResult.PerformanceBottlenecks.Should().ContainSingle().Which.Should().Be(performanceResult.Message);
    }

    [Fact]
    public void ApplyPerformanceOutcomeCalibration_WithPublicTimeoutAndNoMeasurements_ShouldRecordOriginalReason()
    {
        var serverConfig = new McpServerConfig { Profile = McpServerProfile.Public };
        var performanceResult = new PerformanceTestResult
        {
            Status = TestStatus.Failed,
            Score = 0,
            MeasurementDisposition = PerformanceMeasurementDisposition.TimedOut,
            CriticalErrors = ["The performance probe timed out before samples were captured."],
            LoadTesting = new LoadTestResult
            {
                TotalRequests = 5,
                FailedRequests = 5
            }
        };

        ValidationCalibration.ApplyPerformanceOutcomeCalibration(serverConfig, performanceResult);

        var overrideRecord = performanceResult.CalibrationOverrides.Should().ContainSingle().Subject;
        overrideRecord.RuleId.Should().Be(ValidationFindingRuleIds.PerformancePublicRemoteTimeoutAdvisory);
        overrideRecord.BeforeSeverity.Should().Be(ValidationFindingSeverity.Critical);
        overrideRecord.AfterSeverity.Should().Be(ValidationFindingSeverity.Info);
        overrideRecord.Inputs.Should().Contain("metricsCaptured", "False");
        overrideRecord.Inputs.Should().Contain("unavailableReason", "The performance probe timed out before samples were captured.");
    }

    [Fact]
    public void ApplyPerformanceOutcomeCalibration_TimeoutWordsWithoutTypedDisposition_ShouldNotReclassify()
    {
        var serverConfig = new McpServerConfig { Profile = McpServerProfile.Public };
        var performanceResult = new PerformanceTestResult
        {
            Status = TestStatus.Error,
            MeasurementDisposition = PerformanceMeasurementDisposition.Unavailable,
            Message = "timed out cancelled canceled"
        };

        ValidationCalibration.ApplyPerformanceOutcomeCalibration(serverConfig, performanceResult);

        performanceResult.Status.Should().Be(TestStatus.Error);
        performanceResult.CalibrationOverrides.Should().BeEmpty();
    }

    [Fact]
    public void GetOperationalReadinessScore_WithObservedCalibrationPressureButHealthyFinalRound_ShouldPreserveFinalScore()
    {
        var serverConfig = new McpServerConfig { Profile = McpServerProfile.Public };
        var performanceResult = new PerformanceTestResult
        {
            Status = TestStatus.Passed,
            Score = 88,
            LoadTesting = new LoadTestResult
            {
                TotalRequests = 20,
                SuccessfulRequests = 20,
                FailedRequests = 0,
                AverageResponseTimeMs = 180,
                ProbeRoundsExecuted = 3,
                ObservedRateLimitedRequests = 4,
                ObservedTransientFailures = 1
            }
        };

        var readiness = ValidationCalibration.GetOperationalReadinessScore(serverConfig, performanceResult);

        readiness.Should().Be(88);
    }
}