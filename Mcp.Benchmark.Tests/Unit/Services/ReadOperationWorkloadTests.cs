using FluentAssertions;
using System.Text.Json;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Scenarios;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class ReadOperationWorkloadTests
{
    [Fact]
    public void CaptureReusesAndFreezesExactToolInputsWithoutSelectingCatalogWork()
    {
        var (performance, tools) = Configuration();
        var captured = ReadOperationWorkloads.Capture(performance, tools)!;
        tools.CustomScenarios[0].Parameters!["key"] = "changed";
        performance.CustomScenarios[0].RequestCount = 99;
        captured.Input.Arguments.GetProperty("key").GetString().Should().Be("owned");
        captured.Requests.Should().Be(4);
        performance.HasWork.Should().BeTrue();
        performance.HasCatalogWork.Should().BeFalse();
    }

    [Theory]
    [InlineData("missing-input")]
    [InlineData("missing-assertion")]
    [InlineData("execution-disabled")]
    [InlineData("duplicate-input")]
    [InlineData("extra-parameters")]
    [InlineData("missing-deadline")]
    [InlineData("request-overflow")]
    [InlineData("concurrency-overflow")]
    [InlineData("saved-plan")]
    [InlineData("client-input")]
    [InlineData("control-name")]
    public void InvalidWorkloadsRefuseBeforeExecution(string invalid)
    {
        var (performance, tools) = Configuration();
        var scenario = performance.CustomScenarios[0];
        switch (invalid)
        {
            case "missing-input": tools.CustomScenarios.Clear(); break;
            case "missing-assertion": tools.CustomScenarios[0].ResultAssertion = null; break;
            case "execution-disabled": tools.TestToolExecution = false; break;
            case "duplicate-input": tools.CustomScenarios.Add(tools.CustomScenarios[0]); break;
            case "extra-parameters": scenario.Parameters["key"] = "different"; break;
            case "missing-deadline": performance.LoadTestDurationSeconds = null; break;
            case "request-overflow": scenario.WarmupRequests = int.MaxValue; break;
            case "concurrency-overflow": scenario.ConcurrentUsers = int.MaxValue; break;
            case "saved-plan": tools.AssessmentPlan = new(); break;
            case "client-input":
                tools.CustomScenarios[0].ClientInputRounds = [new()
                {
                    ExpectedRequests = JsonSerializer.SerializeToElement(new { roots = new { method = "roots/list" } }),
                    Responses = JsonSerializer.SerializeToElement(new { roots = new { } })
                }];
                break;
            case "control-name": scenario.Name = "read\nworkload"; break;
        }
        var exception = Record.Exception(() => ReadOperationWorkloads.Capture(performance, tools));
        Assert.True(exception is ArgumentException or NotSupportedException);
        exception!.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void WorkloadSelectionDoesNotSilentlyChooseOneOfMultiplePlans(int count)
    {
        var (performance, tools) = Configuration();
        var scenario = performance.CustomScenarios.Single();
        performance.CustomScenarios = Enumerable.Repeat(scenario, count).ToList();
        if (count == 0) ReadOperationWorkloads.Capture(performance, tools).Should().BeNull();
        else FluentActions.Invoking(() => ReadOperationWorkloads.Capture(performance, tools))
            .Should().Throw<NotSupportedException>().WithMessage("*exactly one*");
    }

    [Fact]
    public void MaximalAdmittedNameAndRequestPopulationRemainExecutableInputs()
    {
        var (performance, tools) = Configuration();
        var scenario = performance.CustomScenarios.Single();
        scenario.Name = new string('n', ReadOperationWorkloads.MaximumNameCharacters);
        scenario.Target = tools.CustomScenarios[0].ToolName = new string('t', ToolScenarioInputs.MaximumToolNameCharacters);
        scenario.RequestCount = Mcp.Benchmark.Core.Constants.ExecutionPolicyDefaults.MaximumRequests;
        scenario.WarmupRequests = 0;
        var captured = ReadOperationWorkloads.Capture(performance, tools)!;
        captured.Name.Should().Be(scenario.Name);
        captured.ToolName.Should().Be(scenario.Target);
        captured.Requests.Should().Be(scenario.RequestCount);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unrelated")]
    [InlineData("empty-success")]
    [InlineData("empty-failure")]
    public void PlannedWorkloadCannotDisappearOrUseUnboundSuccess(string observation)
    {
        var (performance, tools) = Configuration();
        var workload = ReadOperationWorkloads.Capture(performance, tools)!;
        var descriptor = new ReadWorkloadScenarioPack(workload).GetScenarios().Single().Descriptor;
        var result = new ValidationResult();
        if (observation != "missing")
            result.PerformanceTesting = new()
            {
                Status = observation == "empty-failure" ? TestStatus.Failed : TestStatus.Passed,
                MeasurementDisposition = PerformanceMeasurementDisposition.Captured,
                ReadWorkload = new()
                {
                    Name = observation == "unrelated" ? "different" : workload.Name,
                    ToolName = workload.ToolName,
                    RequestedMeasurements = workload.Requests,
                    Termination = "count-completed"
                }
            };
        var projected = ReadWorkloadScenarioPack.Project(descriptor, result, false);
        projected.Coverage.Should().ContainSingle().Which.Outcome.Should().Be(ValidationOutcome.Inconclusive);
        result.Evidence.Coverage.AddRange(projected.Coverage);
        var claim = AssuranceClaimProjector.Project(result).Single(ReadOperationWorkloads.IsWorkloadClaim);
        claim.Outcome.Should().Be(AssuranceClaimOutcome.Incomplete);
    }

    [Theory]
    [InlineData(1, 99999, 128, true)]
    [InlineData(1, 100000, 128, false)]
    [InlineData(0, 1, 1, false)]
    [InlineData(1, 0, 129, false)]
    public void WorkloadAdmissionChecksCombinedRequestAndWorkerBoundaries(int requests, int warmups, int workers, bool valid)
    {
        var (performance, tools) = Configuration();
        var scenario = performance.CustomScenarios[0];
        scenario.RequestCount = requests;
        scenario.WarmupRequests = warmups;
        scenario.ConcurrentUsers = workers;
        var exception = Record.Exception(() => ReadOperationWorkloads.Capture(performance, tools));
        if (valid) Assert.Null(exception);
        else Assert.IsType<NotSupportedException>(exception);
    }

    [Theory]
    [InlineData("missing-samples")]
    [InlineData("missing-duration")]
    [InlineData("invalid-latency")]
    [InlineData("over-budget")]
    [InlineData("warmup-incomplete")]
    [InlineData("warmup-failed")]
    [InlineData("failed-read")]
    [InlineData("wrong-result")]
    [InlineData("unconfirmed")]
    [InlineData("unstarted")]
    [InlineData("not-captured")]
    [InlineData("not-completed")]
    [InlineData("missing-measurements")]
    [InlineData("missing-warmup")]
    [InlineData("zero-measurements")]
    [InlineData("zero-threshold")]
    [InlineData("zero-duration")]
    public void ARecordedSuccessCannotOverrideContradictoryWorkloadEvidence(string contradiction)
    {
        var performance = new PerformanceTestResult
        {
            Status = TestStatus.Passed, MeasurementDisposition = PerformanceMeasurementDisposition.Captured,
            LoadTesting = new()
            {
                TotalRequests = 3, SuccessfulRequests = 3, TimingSampleCount = 3,
                ObservationDurationMs = 100, AverageResponseTimeMs = 10
            },
            ReadWorkload = new()
            {
                Name = "read", ToolName = "read_record", RequestedMeasurements = 3, RequestedWarmups = 1,
                ResponseTimeThresholdMs = 50, Termination = "count-completed",
                Warmup = new() { TotalRequests = 1, SuccessfulRequests = 1 }
            }
        };
        ReadOperationWorkloads.EffectiveOutcome(performance).Should().Be(ValidationOutcome.Succeeded);
        switch (contradiction)
        {
            case "missing-samples": performance.LoadTesting.TimingSampleCount = null; break;
            case "missing-duration": performance.LoadTesting.ObservationDurationMs = null; break;
            case "invalid-latency": performance.LoadTesting.AverageResponseTimeMs = double.NaN; break;
            case "over-budget": performance.LoadTesting.AverageResponseTimeMs = 51; break;
            case "warmup-incomplete": performance.ReadWorkload.Warmup.SuccessfulRequests = 0; break;
            case "warmup-failed": performance.ReadWorkload.Warmup.FailedRequests = 1; break;
            case "failed-read": performance.LoadTesting.FailedRequests = 1; break;
            case "wrong-result": performance.ReadWorkload.AssertionFailures = 1; break;
            case "unconfirmed": performance.ReadWorkload.UnconfirmedMeasurements = 1; break;
            case "unstarted": performance.ReadWorkload.UnstartedMeasurements = 1; break;
            case "not-captured": performance.MeasurementDisposition = PerformanceMeasurementDisposition.Unavailable; break;
            case "not-completed": performance.ReadWorkload.Termination = "measurement-interrupted"; break;
            case "missing-measurements": performance.LoadTesting = null!; break;
            case "missing-warmup": performance.ReadWorkload.Warmup = null!; break;
            case "zero-measurements":
                performance.ReadWorkload.RequestedMeasurements = 0;
                performance.LoadTesting.TotalRequests = performance.LoadTesting.SuccessfulRequests = 0;
                performance.LoadTesting.TimingSampleCount = 0;
                break;
            case "zero-threshold": performance.ReadWorkload.ResponseTimeThresholdMs = 0; performance.LoadTesting.AverageResponseTimeMs = 0; break;
            case "zero-duration": performance.LoadTesting.ObservationDurationMs = 0; break;
        }
        ReadOperationWorkloads.EffectiveOutcome(performance).Should().Be(ValidationOutcome.Inconclusive);
    }

    [Theory]
    [InlineData("complete", ValidationOutcome.Failed)]
    [InlineData("at-threshold", ValidationOutcome.Inconclusive)]
    [InlineData("missing", ValidationOutcome.Inconclusive)]
    [InlineData("no-attempts", ValidationOutcome.Inconclusive)]
    [InlineData("partial-success", ValidationOutcome.Inconclusive)]
    [InlineData("partial-total", ValidationOutcome.Inconclusive)]
    [InlineData("partial-timing", ValidationOutcome.Inconclusive)]
    [InlineData("invalid-threshold", ValidationOutcome.Inconclusive)]
    [InlineData("infinite-latency", ValidationOutcome.Inconclusive)]
    [InlineData("warmup-failure", ValidationOutcome.Failed)]
    public void FailedStatusRequiresObservedFailureRatherThanIncompleteLatencyEvidence(string observation, ValidationOutcome expected)
    {
        var result = new PerformanceTestResult
        {
            Status = TestStatus.Failed,
            ReadWorkload = new() { RequestedMeasurements = 3, ResponseTimeThresholdMs = 50, Warmup = new() },
            LoadTesting = new() { TotalRequests = 3, SuccessfulRequests = 3, TimingSampleCount = 3, AverageResponseTimeMs = 51 }
        };
        switch (observation)
        {
            case "at-threshold": result.LoadTesting.AverageResponseTimeMs = 50; break;
            case "missing": result.LoadTesting = null!; break;
            case "no-attempts": result.LoadTesting.TotalRequests = 0; break;
            case "partial-success": result.LoadTesting.SuccessfulRequests = 2; break;
            case "partial-total": result.LoadTesting.TotalRequests = 2; break;
            case "partial-timing": result.LoadTesting.TimingSampleCount = 2; break;
            case "invalid-threshold": result.ReadWorkload.ResponseTimeThresholdMs = 0; break;
            case "infinite-latency": result.LoadTesting.AverageResponseTimeMs = double.PositiveInfinity; break;
            case "warmup-failure": result.LoadTesting = null!; result.ReadWorkload.Warmup.FailedRequests = 1; break;
        }
        ReadOperationWorkloads.EffectiveOutcome(result).Should().Be(expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public void CapturedMeasurementsAdmitZeroAndInclusiveThresholdLatency(double latency)
    {
        var result = new PerformanceTestResult
        {
            Status = TestStatus.Passed, MeasurementDisposition = PerformanceMeasurementDisposition.Captured,
            ReadWorkload = new()
            {
                RequestedMeasurements = 1, RequestedWarmups = 0, ResponseTimeThresholdMs = 50,
                Termination = "count-completed", Warmup = new()
            },
            LoadTesting = new()
            {
                TotalRequests = 1, SuccessfulRequests = 1, TimingSampleCount = 1,
                ObservationDurationMs = 1, AverageResponseTimeMs = latency
            }
        };
        ReadOperationWorkloads.EffectiveOutcome(result).Should().Be(ValidationOutcome.Succeeded);
    }

    private static (PerformanceTestingConfig, ToolTestingConfig) Configuration() => (new()
    {
        LoadTestDurationSeconds = 10,
        CustomScenarios = [new() { Name = "owned-read", Target = "read_record", RequestCount = 4, WarmupRequests = 1, ConcurrentUsers = 2 }]
    }, new()
    {
        CustomScenarios = [new()
        {
            ToolName = "read_record", Parameters = new() { ["key"] = "owned" },
            ResultAssertion = new() { Pointer = "/structuredContent/value", Expected = JsonSerializer.SerializeToElement(42) }
        }]
    });
}
