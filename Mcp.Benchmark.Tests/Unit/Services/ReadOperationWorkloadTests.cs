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
        }
        var exception = Record.Exception(() => ReadOperationWorkloads.Capture(performance, tools));
        Assert.True(exception is ArgumentException or NotSupportedException);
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
        }
        ReadOperationWorkloads.EffectiveOutcome(performance).Should().Be(ValidationOutcome.Inconclusive);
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
