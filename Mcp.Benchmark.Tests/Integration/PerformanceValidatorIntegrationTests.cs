using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Infrastructure.Validators;
using Mcp.Benchmark.Infrastructure.Scenarios;
using Mcp.Benchmark.Core.Services;
using Microsoft.Extensions.Logging;
using Moq;
using FluentAssertions;
using System.Threading;
using Xunit;
using System.Text.Json;
using System.Net;
using System.Text;
using Moq.Protected;
using Mcp.Benchmark.Infrastructure.Http;
using Mcp.Benchmark.Tests.Fixtures;

namespace Mcp.Benchmark.Tests.Integration;

public class PerformanceValidatorIntegrationTests
{
    private const string ReadCatalog = """
        {"jsonrpc":"2.0","id":"owned","result":{"tools":[{"name":"read_record","inputSchema":{"type":"object","properties":{"key":{"type":"string"}},"required":["key"]},"annotations":{"readOnlyHint":true,"destructiveHint":false}}]}}
        """;

    private static (PerformanceTestingConfig Performance, ToolTestingConfig Tools) ReadWorkloadConfiguration(int threshold = 50) => (new()
    {
        LoadTestDurationSeconds = 10, ResponseTimeThresholdMs = threshold,
        CustomScenarios = [new() { Name = "owned-read", Target = "read_record", RequestCount = 3, WarmupRequests = 1, ConcurrentUsers = 1 }]
    }, new()
    {
        CustomScenarios = [new()
        {
            ToolName = "read_record", Parameters = new() { ["key"] = "private-workload-input" },
            ResultAssertion = new() { Pointer = "/structuredContent/value", Expected = JsonSerializer.SerializeToElement(42) }
        }]
    });

    private static JsonRpcResponse ReadReply(double? elapsed = 50, bool wrong = false, bool applicationError = false) => new()
    {
        StatusCode = 200, IsSuccess = true, ElapsedMs = elapsed,
        RawJson = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = "owned",
            result = new { content = Array.Empty<object>(), structuredContent = new { value = wrong ? 43 : 42 }, isError = applicationError }
        })
    };

    [Theory]
    [InlineData(50, TestStatus.Passed)]
    [InlineData(49, TestStatus.Failed)]
    public async Task ReadWorkload_SeparatesWarmupAndUsesTheExplicitInclusiveLatencyBudget(int threshold, TestStatus expected)
    {
        var (performance, tools) = ReadWorkloadConfiguration(threshold);
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string method, object parameters, AuthenticationConfig _, CancellationToken _) =>
            {
                if (method == ValidationConstants.Methods.ToolsList)
                    return new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = ReadCatalog };
                ValidationInvocationScope.EnsureAllowed(JsonSerializer.SerializeToElement(new { method, @params = parameters }));
                return ReadReply(Interlocked.Increment(ref calls) == 1 ? 900 : 50);
            });
        var measured = await _validator.PerformReadWorkloadAsync(
            new() { Endpoint = "https://owned.invalid/mcp", ProtocolVersion = "2025-11-25", Transport = "http" }, performance, tools);
        measured.Status.Should().Be(expected);
        measured.ReadWorkload!.Warmup.TotalRequests.Should().Be(1);
        measured.ReadWorkload.Warmup.AverageResponseTimeMs.Should().Be(900);
        measured.LoadTesting.TotalRequests.Should().Be(3);
        measured.LoadTesting.SuccessfulRequests.Should().Be(3);
        measured.LoadTesting.TimingSampleCount.Should().Be(3);
        measured.LoadTesting.AverageResponseTimeMs.Should().Be(50);
        measured.Throughput.MeetsPerformanceTargets.Should().Be(expected == TestStatus.Passed);
        calls.Should().Be(4);
        JsonSerializer.Serialize(measured).Should().NotContain("private-workload-input");
    }

    [Theory]
    [InlineData("not-read-only")]
    [InlineData("bad-input")]
    [InlineData("wrong-result")]
    [InlineData("application-error")]
    public async Task ReadWorkload_DoesNotCreditUnadmittedOrUnsuccessfulOperations(string failure)
    {
        var (performance, tools) = ReadWorkloadConfiguration();
        var calls = 0;
        if (failure == "bad-input") tools.CustomScenarios[0].Parameters!["key"] = 42;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string method, object _, AuthenticationConfig _, CancellationToken _) =>
            {
                if (method == ValidationConstants.Methods.ToolsList)
                    return new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = failure == "not-read-only"
                        ? ReadCatalog.Replace("\"readOnlyHint\":true", "\"readOnlyHint\":false", StringComparison.Ordinal) : ReadCatalog };
                Interlocked.Increment(ref calls);
                return ReadReply(wrong: failure == "wrong-result", applicationError: failure == "application-error");
            });
        var measured = await _validator.PerformReadWorkloadAsync(
            new() { Endpoint = "https://owned.invalid/mcp", ProtocolVersion = "2025-11-25" }, performance, tools);
        measured.Status.Should().NotBe(TestStatus.Passed);
        measured.LoadTesting.TotalRequests.Should().Be(0);
        measured.Throughput.MeetsPerformanceTargets.Should().BeFalse();
        calls.Should().Be(failure is "not-read-only" or "bad-input" ? 0 : 1);
    }

    [Fact]
    public async Task ReadWorkload_CancellationRetainsUnconfirmedAttemptAndStopsFurtherDispatch()
    {
        using var cancellation = new CancellationTokenSource();
        var (performance, tools) = ReadWorkloadConfiguration();
        performance.CustomScenarios[0].WarmupRequests = 0;
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string method, object _, AuthenticationConfig _, CancellationToken token) =>
            {
                if (method == ValidationConstants.Methods.ToolsList)
                    return Task.FromResult(new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = ReadCatalog });
                Interlocked.Increment(ref calls);
                cancellation.Cancel();
                return Task.FromCanceled<JsonRpcResponse>(token);
            });
        var measured = await _validator.PerformReadWorkloadAsync(
            new() { Endpoint = "https://owned.invalid/mcp", ProtocolVersion = "2025-11-25" }, performance, tools, cancellation.Token);
        var publicProfile = new McpServerConfig { Profile = McpServerProfile.Public };
        ValidationCalibration.ApplyPerformanceOutcomeCalibration(publicProfile, measured);
        measured.Status.Should().Be(TestStatus.Cancelled);
        ValidationCalibration.GetOperationalReadinessScore(publicProfile, measured).Should().Be(0);
        measured.LoadTesting.TotalRequests.Should().Be(1);
        measured.LoadTesting.SuccessfulRequests.Should().Be(0);
        measured.LoadTesting.FailedRequests.Should().Be(0);
        measured.Throughput.MeetsPerformanceTargets.Should().BeFalse();
        calls.Should().Be(1);
    }

    [Fact]
    public async Task ReadWorkload_MissingLatencyDoesNotBecomeAZeroMillisecondPass()
    {
        var (performance, tools) = ReadWorkloadConfiguration();
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string method, object _, AuthenticationConfig _, CancellationToken _) =>
                method == ValidationConstants.Methods.ToolsList
                    ? new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = ReadCatalog } : ReadReply(null));
        var measured = await _validator.PerformReadWorkloadAsync(
            new() { Endpoint = "https://owned.invalid/mcp", ProtocolVersion = "2025-11-25" }, performance, tools);
        measured.Status.Should().Be(TestStatus.Inconclusive);
        measured.LoadTesting.SuccessfulRequests.Should().Be(3);
        measured.LoadTesting.TimingSampleCount.Should().Be(0);
        measured.Throughput.MeetsPerformanceTargets.Should().BeFalse();
        measured.ReadWorkload!.Termination.Should().Be("latency-samples-incomplete");
    }

    [Fact]
    public async Task ReadWorkloadPartialFailureCannotBeDowngradedByCatalogCalibration()
    {
        var (performance, tools) = ReadWorkloadConfiguration();
        performance.CustomScenarios[0].RequestCount = 10;
        performance.CustomScenarios[0].WarmupRequests = 0;
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string method, object _, AuthenticationConfig _, CancellationToken _) =>
                method == ValidationConstants.Methods.ToolsList
                    ? new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = ReadCatalog }
                    : ReadReply(wrong: Interlocked.Increment(ref calls) == 1));
        var server = new McpServerConfig
        {
            Endpoint = "https://owned.invalid/mcp", ProtocolVersion = "2025-11-25", Profile = McpServerProfile.Public
        };
        var measured = await _validator.PerformReadWorkloadAsync(server, performance, tools);
        measured.LoadTesting.SuccessfulRequests.Should().Be(9);
        measured.LoadTesting.FailedRequests.Should().Be(1);
        ValidationCalibration.ApplyPerformanceOutcomeCalibration(server, measured);
        measured.Status.Should().Be(TestStatus.Failed);
        measured.CalibrationOverrides.Should().BeEmpty();
        ValidationCalibration.GetOperationalReadinessScore(server, measured).Should().Be(measured.Score);
    }

    [Fact]
    public async Task ReadWorkload_UsesBoundedConcurrentWorkersWithoutExceedingTheRequestedCount()
    {
        var (performance, tools) = ReadWorkloadConfiguration();
        performance.CustomScenarios[0].WarmupRequests = 0;
        performance.CustomScenarios[0].ConcurrentUsers = 2;
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new object();
        var active = 0;
        var peak = 0;
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string method, object _, AuthenticationConfig _, CancellationToken token) =>
            {
                if (method == ValidationConstants.Methods.ToolsList)
                    return new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = ReadCatalog };
                lock (sync)
                {
                    calls++;
                    peak = Math.Max(peak, ++active);
                    if (active == 2) together.TrySetResult();
                }
                await together.Task.WaitAsync(token);
                await Task.Yield();
                lock (sync) active--;
                return ReadReply();
            });
        var measured = await _validator.PerformReadWorkloadAsync(
            new() { Endpoint = "https://owned.invalid/mcp", ProtocolVersion = "2025-11-25" }, performance, tools);
        measured.Status.Should().Be(TestStatus.Passed);
        calls.Should().Be(3);
        peak.Should().Be(2);
        measured.LoadTesting.PeakInFlightRequests.Should().Be(2);
    }

    [Fact]
    public async Task ReadWorkload_DeadlineDuringDiscoveryRetainsRequiredUnstartedWork()
    {
        var clock = new LoadClock();
        var validator = new PerformanceValidator(Mock.Of<ILogger<PerformanceValidator>>(), _httpClient.Object, clock);
        var (performance, tools) = ReadWorkloadConfiguration();
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, object _, AuthenticationConfig _, CancellationToken token) =>
            {
                clock.Advance(TimeSpan.FromSeconds(10));
                using var responseWindow = ValidationDispatchBoundary.CreateResponseWindow(token);
                responseWindow.Token.IsCancellationRequested.Should().BeTrue("workload expiry is not explicit-cancellation response grace");
                return Task.FromCanceled<JsonRpcResponse>(token);
            });
        var measured = await validator.PerformReadWorkloadAsync(
            new() { Endpoint = "https://owned.invalid/mcp", ProtocolVersion = "2025-11-25" }, performance, tools);
        measured.MeasurementDisposition.Should().Be(PerformanceMeasurementDisposition.TimedOut);
        measured.ReadWorkload!.UnstartedMeasurements.Should().Be(3);
        measured.LoadTesting.TotalRequests.Should().Be(0);
        measured.Status.Should().Be(TestStatus.Inconclusive);
    }

    [Fact]
    public async Task ReadWorkload_DeadlineAfterWarmupRetainsAllMeasurementsAsUnstarted()
    {
        var clock = new LoadClock();
        var validator = new PerformanceValidator(Mock.Of<ILogger<PerformanceValidator>>(), _httpClient.Object, clock);
        var (performance, tools) = ReadWorkloadConfiguration();
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string method, object _, AuthenticationConfig _, CancellationToken _) =>
            {
                if (method == ValidationConstants.Methods.ToolsList)
                    return new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = ReadCatalog };
                calls++;
                clock.Advance(TimeSpan.FromSeconds(11), fireTimers: false);
                return ReadReply();
            });
        var measured = await validator.PerformReadWorkloadAsync(
            new() { Endpoint = "https://owned.invalid/mcp", ProtocolVersion = "2025-11-25" }, performance, tools);
        measured.MeasurementDisposition.Should().Be(PerformanceMeasurementDisposition.TimedOut);
        measured.Status.Should().Be(TestStatus.Inconclusive);
        measured.ReadWorkload!.Warmup.SuccessfulRequests.Should().Be(1);
        measured.ReadWorkload.UnstartedMeasurements.Should().Be(3);
        measured.ReadWorkload.UnconfirmedMeasurements.Should().Be(0);
        measured.LoadTesting.TotalRequests.Should().Be(0);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task ReadWorkload_ElapsedDeadlineStopsNewAttemptsEvenBeforeTheTimerCallback()
    {
        var clock = new LoadClock();
        var validator = new PerformanceValidator(Mock.Of<ILogger<PerformanceValidator>>(), _httpClient.Object, clock);
        var (performance, tools) = ReadWorkloadConfiguration();
        performance.CustomScenarios[0].WarmupRequests = 0;
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string method, object _, AuthenticationConfig _, CancellationToken token) =>
            {
                if (method == ValidationConstants.Methods.ToolsList)
                    return new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = ReadCatalog };
                calls++;
                clock.Advance(TimeSpan.FromSeconds(11), fireTimers: false);
                token.IsCancellationRequested.Should().BeFalse();
                return ReadReply();
            });
        var measured = await validator.PerformReadWorkloadAsync(
            new() { Endpoint = "https://owned.invalid/mcp", ProtocolVersion = "2025-11-25" }, performance, tools);
        measured.MeasurementDisposition.Should().Be(PerformanceMeasurementDisposition.TimedOut);
        measured.ReadWorkload!.UnstartedMeasurements.Should().Be(2);
        calls.Should().Be(1);
    }

    private static JsonRpcResponse CatalogReply(double? elapsed = 50) => new()
    {
        StatusCode = 200, IsSuccess = true, ElapsedMs = elapsed,
        RawJson = """{"jsonrpc":"2.0","id":"owned","result":{"tools":[]}}"""
    };

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task InvalidLatencyThreshold_ShouldFailAdmissionBeforeDispatch(int threshold)
    {
        var configuration = new McpValidatorConfiguration();
        configuration.Assurance.Profile = "native";
        configuration.Execution!.Mode = ExecutionMode.Standard;
        configuration.Validation.Categories.PerformanceTesting.ResponseTimeThresholdMs = threshold;
        ComprehensiveAssessmentRequirements.GetPreflightErrors(configuration, false)
            .Should().ContainSingle().Which.Should().Contain("ResponseTimeThresholdMs");
        var run = () => _validator.PerformLoadTestingAsync(configuration.Server, configuration.Validation.Categories.PerformanceTesting);
        await run.Should().ThrowAsync<NotSupportedException>();
        _httpClient.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("ci")]
    [InlineData("native")]
    [InlineData("comprehensive")]
    [InlineData("provider")]
    public async Task TargetMemoryRequest_ShouldFailAdmissionWithoutAnObserverForEveryProfile(string profile)
    {
        var configuration = new McpValidatorConfiguration();
        configuration.Assurance.Profile = profile;
        configuration.Execution!.Mode = ExecutionMode.Standard;
        configuration.Validation.Categories.PerformanceTesting.TestMemoryUsage = true;
        ComprehensiveAssessmentRequirements.GetPreflightErrors(configuration, true)
            .Should().Contain(error => error.Contains("target-memory", StringComparison.OrdinalIgnoreCase));
        var run = () => _validator.PerformLoadTestingAsync(configuration.Server, configuration.Validation.Categories.PerformanceTesting);
        await run.Should().ThrowAsync<NotSupportedException>();
        _httpClient.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("2025-11-25", """{"jsonrpc":"2.0","id":"owned","result":{"tools":[]}}""", TestStatus.Passed)]
    [InlineData("2026-07-28", """{"jsonrpc":"2.0","id":"owned","result":{"resultType":"complete","tools":[]}}""", TestStatus.Passed)]
    [InlineData("2026-07-28", """{"jsonrpc":"2.0","id":"owned","result":{"resultType":"input_required","requestState":"owned","inputRequests":{"input":{"method":"roots/list"}}}}""", TestStatus.Inconclusive)]
    [InlineData("2025-11-25", "{}", TestStatus.Failed)]
    [InlineData("2025-11-25", "", TestStatus.Inconclusive)]
    public async Task CatalogCompletion_ShouldDistinguishCompletedInvalidAndUnobservedReplies(string revision, string raw, TestStatus expected)
    {
        var response = CatalogReply();
        response.RawJson = raw;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>())).ReturnsAsync(response);
        var measured = await _validator.PerformLoadTestingAsync(
            new() { Endpoint = "https://owned.invalid/mcp", Transport = "http", ProtocolVersion = revision },
            new() { TestConcurrentRequests = false });
        measured.Status.Should().Be(expected);
        measured.LoadTesting.SuccessfulRequests.Should().Be(expected == TestStatus.Passed ? measured.LoadTesting.TotalRequests : 0);
        if (expected != TestStatus.Passed)
            measured.Findings.Should().Contain(item => item.ObservedOutcome == (expected == TestStatus.Failed ? ValidationOutcome.Failed : ValidationOutcome.Inconclusive));
    }

    [Theory]
    [InlineData(50, 100, true)]
    [InlineData(500, 100, false)]
    [InlineData(100, 100, true)]
    [InlineData(2000, 5000, true)]
    public async Task ConfiguredLatencyObjective_ShouldUseAnInclusiveBoundaryAndPolicyFinding(double elapsed, int threshold, bool met)
    {
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>())).ReturnsAsync(CatalogReply(elapsed));
        var server = new McpServerConfig { Endpoint = "https://owned.invalid/mcp", Transport = "http", Profile = McpServerProfile.Public };
        var measured = await _validator.PerformLoadTestingAsync(server,
            new() { TestConcurrentRequests = false, ResponseTimeThresholdMs = threshold });
        ValidationCalibration.ApplyPerformanceOutcomeCalibration(server, measured);
        measured.Status.Should().Be(met ? TestStatus.Passed : TestStatus.Failed);
        measured.Throughput.MeetsPerformanceTargets.Should().Be(met);
        AssertNativeOutcome(measured, met ? NativeAssessmentStatus.Satisfied : NativeAssessmentStatus.IssuesFound);
        var findings = measured.Findings.Where(item => item.RuleId == ValidationFindingRuleIds.PerformanceResponseTimeThreshold);
        if (met) findings.Should().BeEmpty();
        else
        {
            var finding = findings.Should().ContainSingle().Subject;
            finding.ObservedOutcome.Should().Be(ValidationOutcome.Failed);
            finding.EffectiveSource.Should().Be(ValidationRuleSource.Guideline);
            finding.Requirement.Should().BeNull();
            finding.Metadata["thresholdMs"].Should().Be(threshold.ToString());
            finding.Metadata["comparison"].Should().Be("less-than-or-equal");
            measured.PerformanceBottlenecks.Should().Contain(finding.Summary);
        }
    }

    [Fact]
    public async Task CorrelatedHttpRpcErrors_ShouldNeverBecomeCompletedCatalogSuccess()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage request, CancellationToken token) =>
            {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var json = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id = document.RootElement.GetProperty("id").Clone(),
                    error = new { code = -32601, message = "private-error-canary" }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            });
        using var http = new HttpClient(handler.Object);
        using var client = new McpHttpClient(http, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());
        client.SetProtocolVersion("2025-11-25");
        var validator = new PerformanceValidator(Mock.Of<ILogger<PerformanceValidator>>(), client);
        var measured = await validator.PerformLoadTestingAsync(
            new() { Endpoint = "https://owned.invalid/mcp", Transport = "http", ProtocolVersion = "2025-11-25" },
            new() { TestConcurrentRequests = false });
        measured.Status.Should().Be(TestStatus.Failed);
        measured.LoadTesting.SuccessfulRequests.Should().Be(0);
        measured.LoadTesting.FailedRequests.Should().Be(measured.LoadTesting.TotalRequests);
        measured.LoadTesting.RequestsPerSecond.Should().Be(0);
        measured.Throughput.MeetsPerformanceTargets.Should().BeFalse();
        AssertNativeOutcome(measured, NativeAssessmentStatus.IssuesFound);
        var finding = measured.Findings.Single(item => item.RuleId == ValidationFindingRuleIds.PerformanceCatalogOperationFailed);
        finding.ObservedOutcome.Should().Be(ValidationOutcome.Failed);
        finding.Metadata["rpcErrorCount"].Should().Be(measured.LoadTesting.TotalRequests.ToString());
        finding.Metadata["rpcErrorCodes"].Should().Be("-32601");
        JsonSerializer.Serialize(measured).Should().NotContain("private-error-canary");
    }

    [Fact]
    public async Task LocalExceptionAfterValidReplies_ShouldPreserveMeasurementsWithoutInventingTargetFailures()
    {
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++calls < 4 ? Task.FromResult(CatalogReply()) : throw new InvalidOperationException("private-fault-canary"));
        var server = new McpServerConfig { Endpoint = "https://owned.invalid/mcp", Transport = "http", Profile = McpServerProfile.Public };
        var measured = await _validator.PerformLoadTestingAsync(server, new() { TestConcurrentRequests = false });
        ValidationCalibration.ApplyPerformanceOutcomeCalibration(server, measured);
        measured.Status.Should().Be(TestStatus.Error);
        measured.MeasurementDisposition.Should().Be(PerformanceMeasurementDisposition.Unavailable);
        measured.LoadTesting.SuccessfulRequests.Should().Be(2);
        measured.LoadTesting.FailedRequests.Should().Be(0);
        measured.LoadTesting.TimingSampleCount.Should().Be(2);
        measured.Throughput.MeetsPerformanceTargets.Should().BeFalse();
        measured.Findings.Single(item => item.RuleId == ValidationFindingRuleIds.PerformanceMeasurementIntegrity)
            .ObservedOutcome.Should().Be(ValidationOutcome.Error);
        measured.CriticalErrors.Should().ContainSingle();
        AssertNativeOutcome(measured, NativeAssessmentStatus.IssuesFound);
        JsonSerializer.Serialize(measured).Should().NotContain("private-fault-canary");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleRpcFailure_ShouldNotBeCalibratedAwayOrConfusedWithAnAuthChallenge(bool authChallenge)
    {
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++calls == 3 ? new JsonRpcResponse
            {
                StatusCode = authChallenge ? 401 : 200, IsSuccess = !authChallenge, ElapsedMs = 50,
                RawJson = """{"jsonrpc":"2.0","id":"owned","error":{"code":-32601,"message":"owned-control"}}"""
            } : CatalogReply());
        var server = new McpServerConfig { Endpoint = "https://owned.invalid/mcp", Transport = "http", Profile = McpServerProfile.Public };
        var measured = await _validator.PerformLoadTestingAsync(server, new() { TestConcurrentRequests = false });
        ValidationCalibration.ApplyPerformanceOutcomeCalibration(server, measured);
        measured.Status.Should().Be(authChallenge ? TestStatus.AuthRequired : TestStatus.Failed);
        measured.LoadTesting.FailedRequests.Should().Be(authChallenge ? 0 : 1);
        measured.Throughput.MeetsPerformanceTargets.Should().BeFalse();
        if (authChallenge)
            measured.Findings.Single(item => item.RuleId == ValidationFindingRuleIds.PerformanceMeasurementIntegrity)
                .Metadata["termination"].Should().Be("authentication-required");
        else
            AssertNativeOutcome(measured, NativeAssessmentStatus.IssuesFound);
    }

    private static void AssertNativeOutcome(PerformanceTestResult performance, NativeAssessmentStatus expected)
    {
        var result = Mcp.Benchmark.Tests.Unit.Services.NativeAssessmentEvaluatorTests.CompleteResult();
        result.PerformanceTesting = performance;
        var index = result.Evidence.Coverage.FindIndex(item => item.LayerId == "performance");
        result.Evidence.Coverage[index] = ValidationCoverageFactory.FromTestStatus("performance", "load-testing", performance.Status);
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native);
        result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, ValidationPolicyModes.Balanced);
        result.Assurance.Assessments.NativeAssessment!.Status.Should().Be(expected);
        AssuranceExitCodeMapper.Map(result).Should().Be(expected == NativeAssessmentStatus.Satisfied ? 0 : 1);
        result.CloneWithoutSecrets().PerformanceTesting!.Status.Should().Be(performance.Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SequentialMeasurementFlags_ShouldDispatchOnlyWhenSelectedWithoutConcurrencyEscalation(bool latency, bool throughput)
    {
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
                It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CatalogReply(10));
        var result = await _validator.PerformLoadTestingAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http" },
            new PerformanceTestingConfig
            {
                TestConcurrentRequests = false, TestResponseTimes = latency, TestThroughput = throughput,
                MaxConcurrentConnections = 32
            });
        if (!latency && !throughput)
        {
            result.Status.Should().Be(TestStatus.Skipped);
            result.MeasurementDisposition.Should().Be(PerformanceMeasurementDisposition.NotEvaluated);
            _httpClient.VerifyNoOtherCalls();
        }
        else
        {
            result.LoadTesting.TotalRequests.Should().BeGreaterThan(0);
            result.LoadTesting.MaxConcurrentConnections.Should().Be(1);
            result.LoadTesting.PeakInFlightRequests.Should().BeLessThanOrEqualTo(1);
        }
    }

    [Fact]
    public async Task UnsupportedCustomPerformanceScenarios_ShouldBeRejectedBeforeDirectValidatorDispatchForEveryServerProfile()
    {
        var config = new PerformanceTestingConfig();
        config.CustomScenarios.Add(new PerformanceTestScenario { Target = "tools/call" });
        foreach (var profile in Enum.GetValues<McpServerProfile>())
        {
            var run = () => _validator.PerformLoadTestingAsync(
                new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http", Profile = profile }, config);
            (await run.Should().ThrowAsync<NotSupportedException>()).Which.Message.Should().Contain("PerformanceTesting.CustomScenarios");
        }
        _httpClient.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("ci")]
    [InlineData("comprehensive")]
    [InlineData("provider")]
    public async Task UnsupportedCustomPerformanceScenarios_ShouldBeRejectedAtConfigurationAdmissionForEveryAssuranceProfile(string profile)
    {
        var configuration = new McpValidatorConfiguration();
        configuration.Assurance.Profile = profile;
        configuration.Validation.Categories.PerformanceTesting.CustomScenarios.Add(new PerformanceTestScenario());
        foreach (var planningOnly in new[] { false, true })
            ComprehensiveAssessmentRequirements.GetPreflightErrors(configuration, true, planningOnly)
                .Should().Contain(error => error.Contains("PerformanceTesting.CustomScenarios", StringComparison.Ordinal));

        var file = new FileInfo(Path.GetFullPath($".performance-config-{Guid.NewGuid():N}.json"));
        try
        {
            await File.WriteAllTextAsync(file.FullName, System.Text.Json.JsonSerializer.Serialize(configuration));
            var read = () => Mcp.Benchmark.CLI.Utilities.BoundedArtifactReader.ReadConfigurationAsync(file);
            (await read.Should().ThrowAsync<Mcp.Benchmark.CLI.Exceptions.CliUsageException>())
                .Which.Message.Should().Contain("PerformanceTesting.CustomScenarios");
        }
        finally { file.Delete(); }
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData(1, 4)]
    [InlineData(PerformanceTestingConfig.MaximumLoadTestDurationSeconds, 4)]
    public async Task LoadDuration_ShouldSelectCountOrMeasuredInterval(int? seconds, int expectedRequests)
    {
        var clock = new LoadClock();
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (Interlocked.Increment(ref calls) > 1)
                    clock.Advance(TimeSpan.FromSeconds((seconds ?? 1) / 4.0));
                return CatalogReply();
            });
        var validator = new PerformanceValidator(new Mock<ILogger<PerformanceValidator>>().Object, _httpClient.Object, clock);

        var result = await validator.PerformLoadTestingAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http" },
            new PerformanceTestingConfig { MaxConcurrentConnections = 1, LoadTestDurationSeconds = seconds });

        result.Status.Should().Be(TestStatus.Passed);
        result.LoadTesting.TotalRequests.Should().Be(expectedRequests);
        calls.Should().Be(expectedRequests + 1, "connectivity is outside the measured interval");
        result.LoadTesting.ObservationDurationMs.Should().Be((seconds ?? 5) * 1000);
        result.LoadTesting.ProbeRoundsExecuted.Should().Be(1);
        result.Findings.Single(f => f.RuleId == "MCP.GUIDELINE.PERFORMANCE.SYNTHETIC_PROBE")
            .Metadata["measurementPolicy"].Should().Be(seconds.HasValue ? "duration-based" : "count-based");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(PerformanceTestingConfig.MaximumLoadTestDurationSeconds + 1)]
    [InlineData(int.MaxValue)]
    public void LoadDuration_ShouldRejectUnsupportedValuesBeforeExecution(int seconds)
    {
        Action configure = () => new PerformanceTestingConfig { LoadTestDurationSeconds = seconds };
        configure.Should().Throw<ArgumentOutOfRangeException>();
        Action deserialize = () => System.Text.Json.JsonSerializer.Deserialize<PerformanceTestingConfig>(
            $$"""{"LoadTestDurationSeconds":{{seconds}}}""");
        deserialize.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadDuration_ShouldRetainPartialEvidenceWhenGlobalBudgetOrCancellationStopsMeasurement(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new LoadClock();
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (++calls == 4)
                {
                    if (cancel)
                    {
                        cancellation.Cancel();
                        throw new OperationCanceledException(cancellation.Token);
                    }
                    throw new Mcp.Benchmark.Core.Exceptions.OperationAdmissionException("Execution request budget exceeded.");
                }
                if (calls > 1) clock.Advance(TimeSpan.FromMilliseconds(100));
                return Task.FromResult(CatalogReply());
            });
        var validator = new PerformanceValidator(new Mock<ILogger<PerformanceValidator>>().Object, _httpClient.Object, clock);

        var result = await validator.PerformLoadTestingAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http", Profile = McpServerProfile.Public },
            new PerformanceTestingConfig { MaxConcurrentConnections = 1, LoadTestDurationSeconds = 10 }, cancellation.Token);

        result.Status.Should().Be(cancel ? TestStatus.Cancelled : TestStatus.Inconclusive);
        result.MeasurementDisposition.Should().Be(cancel ? PerformanceMeasurementDisposition.Cancelled : PerformanceMeasurementDisposition.Blocked);
        result.LoadTesting.SuccessfulRequests.Should().Be(2);
        result.LoadTesting.TotalRequests.Should().Be(cancel ? 3 : 2, "unadmitted work was not sent to the target");
        result.LoadTesting.TimingSampleCount.Should().Be(2);
        result.LoadTesting.FailedRequests.Should().Be(0, "unadmitted and cancelled work is not a target failure");
        result.LoadTesting.ProbeRoundsExecuted.Should().Be(1);
        result.Score.Should().Be(0);
        result.Throughput.MeetsPerformanceTargets.Should().BeFalse();
        calls.Should().Be(4, "an exhausted budget must not trigger calibration retries");
        result.Findings.Single(item => item.RuleId == ValidationFindingRuleIds.PerformanceMeasurementIntegrity)
            .ObservedOutcome.Should().Be(ValidationOutcome.Inconclusive);
    }

    [Fact]
    public async Task LoadDuration_ShouldRemainBlockedWhenBudgetPreventsConnectivity()
    {
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Mcp.Benchmark.Core.Exceptions.OperationAdmissionException("Execution request budget exceeded."));

        var result = await _validator.PerformLoadTestingAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http" },
            new PerformanceTestingConfig { MaxConcurrentConnections = 1, LoadTestDurationSeconds = 1 });

        result.Status.Should().Be(TestStatus.Inconclusive);
        result.MeasurementDisposition.Should().Be(PerformanceMeasurementDisposition.Blocked);
        result.LoadTesting.TotalRequests.Should().Be(0);
        result.Score.Should().Be(0);
        _httpClient.Verify(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LoadDuration_ShouldBoundDispatchEvenWithoutTransportBudgetEnforcement()
    {
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CatalogReply());
        var validator = new PerformanceValidator(new Mock<ILogger<PerformanceValidator>>().Object, _httpClient.Object, new LoadClock());

        var result = await validator.PerformLoadTestingAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http" },
            new PerformanceTestingConfig { MaxConcurrentConnections = 1, LoadTestDurationSeconds = 1 });

        result.Status.Should().Be(TestStatus.Inconclusive);
        result.LoadTesting.TotalRequests.Should().Be(ExecutionPolicyDefaults.MaximumRequests - 1);
        result.Score.Should().Be(0);
        result.Findings.Single(f => f.RuleId == "MCP.GUIDELINE.PERFORMANCE.SYNTHETIC_PROBE")
            .Metadata["termination"].Should().Be("request-cap-reached");
    }

    [Fact]
    public async Task LoadDuration_ShouldHonorConcurrencyWithoutCalibrationOrIntervalReset()
    {
        var clock = new LoadClock();
        var wave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var call = Interlocked.Increment(ref calls);
                if (call > 1)
                {
                    if (call == 11)
                    {
                        clock.Advance(TimeSpan.FromSeconds(1));
                        wave.TrySetResult();
                    }
                    await wave.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                return CatalogReply();
            });
        var validator = new PerformanceValidator(new Mock<ILogger<PerformanceValidator>>().Object, _httpClient.Object, clock);

        var result = await validator.PerformLoadTestingAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http", Profile = McpServerProfile.Public },
            new PerformanceTestingConfig { MaxConcurrentConnections = 10, LoadTestDurationSeconds = 1 });

        result.Status.Should().Be(TestStatus.Passed);
        result.LoadTesting.PeakInFlightRequests.Should().Be(10);
        result.LoadTesting.TotalRequests.Should().Be(10);
        result.LoadTesting.ProbeRoundsExecuted.Should().Be(1);
        calls.Should().Be(11);
    }

    [Fact]
    public async Task LoadDuration_ShouldCancelPendingRequestsAtDeadlineAndRetainCompletedEvidence()
    {
        var clock = new LoadClock();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, object _, AuthenticationConfig _, CancellationToken ct) =>
            {
                if (Interlocked.Increment(ref calls) == 3)
                {
                    pending.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return CatalogReply();
            });
        var validator = new PerformanceValidator(new Mock<ILogger<PerformanceValidator>>().Object, _httpClient.Object, clock);
        var measurement = validator.PerformLoadTestingAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http", TimeoutMs = 0 },
            new PerformanceTestingConfig { MaxConcurrentConnections = 1, LoadTestDurationSeconds = 1 });
        await pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(1));

        var result = await measurement.WaitAsync(TimeSpan.FromSeconds(5));

        result.Status.Should().Be(TestStatus.Inconclusive);
        result.MeasurementDisposition.Should().Be(PerformanceMeasurementDisposition.TimedOut);
        result.LoadTesting.SuccessfulRequests.Should().Be(1);
        result.LoadTesting.FailedRequests.Should().Be(0);
        result.LoadTesting.TimingSampleCount.Should().Be(1);
        result.LoadTesting.ObservationDurationMs.Should().Be(1000);
        result.Score.Should().Be(0);
        calls.Should().Be(3);
    }

    [Theory]
    [InlineData("performance-latency")]
    [InlineData("performance-concurrency")]
    [InlineData("performance-throughput")]
    public async Task PerformanceObligation_ShouldDetectMissingMeasurementDespitePassingCategory(string scenarioId)
    {
        var overlap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var call = Interlocked.Increment(ref calls);
                if (call is 2 or 3)
                {
                    if (call == 3) overlap.TrySetResult();
                    await overlap.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                return CatalogReply();
            });
        var configuration = new McpValidatorConfiguration();
        configuration.Server.Endpoint = "https://example.invalid/mcp";
        configuration.Server.Transport = "http";
        configuration.Validation.Categories.PerformanceTesting.MaxConcurrentConnections = 2;
        var measured = await _validator.PerformLoadTestingAsync(configuration.Server, configuration.Validation.Categories.PerformanceTesting);
        measured.Status.Should().Be(TestStatus.Passed);
        measured.LoadTesting.PeakInFlightRequests.Should().Be(2);
        var result = new ValidationResult { PerformanceTesting = measured };
        var context = new ValidationScenarioContext
        {
            ServerConfig = configuration.Server, ValidationConfiguration = configuration, ValidationResult = result,
            ApplicabilityContext = new ValidationApplicabilityContext
            {
                NegotiatedProtocolVersion = "2025-11-25", SchemaVersion = "2025-11-25", Transport = "http", AccessMode = "public"
            }
        };
        var scenario = new BuiltInObservedSurfaceScenarioPack().GetScenarios().Single(candidate => candidate.Descriptor.Key.Value == scenarioId);
        var complete = await scenario.ExecuteAsync(context, CancellationToken.None);
        complete.Coverage.Should().ContainSingle(coverage => coverage.ObservedOutcome == ValidationOutcome.Succeeded);
        switch (scenarioId)
        {
            case "performance-latency": measured.LoadTesting.TimingSampleCount = null; break;
            case "performance-concurrency": measured.LoadTesting.PeakInFlightRequests = 1; break;
            case "performance-throughput": measured.LoadTesting.ObservationDurationMs = null; break;
        }
        var missing = await scenario.ExecuteAsync(context, CancellationToken.None);
        measured.Status.Should().Be(TestStatus.Passed);
        missing.Coverage.Should().ContainSingle(coverage => coverage.Status == ValidationCoverageStatus.Unavailable);
        result.Evidence.Coverage.AddRange(missing.Coverage);
        AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Comprehensive).Assessments.OperationalReadiness.Status
            .Should().Be(OperationalReadinessStatus.Incomplete);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(-1.0, false)]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    [InlineData(0.0, true)]
    [InlineData(0.6, true)]
    public async Task LoadTimings_ShouldDistinguishObservedZeroFromMissingAndInvalidSamples(double? elapsed, bool captured)
    {
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CatalogReply(elapsed));
        var measured = await _validator.PerformLoadTestingAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http" },
            new PerformanceTestingConfig { MaxConcurrentConnections = 1 });

        measured.LoadTesting.TimingSampleCount.Should().Be(captured ? measured.LoadTesting.TotalRequests : 0);
        measured.LoadTesting.ObservationDurationMs.Should().BeGreaterThan(0);
        measured.LoadTesting.SuccessfulRequests.Should().Be(measured.LoadTesting.TotalRequests);
        measured.LoadTesting.PeakInFlightRequests.Should().Be(1);
        measured.Status.Should().Be(captured ? TestStatus.Passed : TestStatus.Inconclusive);
        if (!captured)
        {
            measured.Score.Should().Be(0);
            measured.Throughput.MeetsPerformanceTargets.Should().BeFalse();
        }
    }

    private readonly PerformanceValidator _validator;
    private readonly Mock<IMcpHttpClient> _httpClient;

    public PerformanceValidatorIntegrationTests()
    {
        _httpClient = new Mock<IMcpHttpClient>();
        _validator = new PerformanceValidator(new Mock<ILogger<PerformanceValidator>>().Object, _httpClient.Object);
    }

    [Fact]
    public async Task LoadMeasurement_ShouldNeverInvokeAnAdvertisedToolWithoutWorkloadAdmission()
    {
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200, IsSuccess = true, ElapsedMs = 50,
                RawJson = """{"jsonrpc":"2.0","id":1,"result":{"tools":[{"name":"delete_all_records","inputSchema":{"type":"object"},"annotations":{"destructiveHint":true}}]}}"""
            });

        var measured = await _validator.PerformLoadTestingAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http" },
            new PerformanceTestingConfig { MaxConcurrentConnections = 1 });

        measured.LoadTesting.SuccessfulRequests.Should().BeGreaterThan(0);
        _httpClient.Verify(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.ToolsCall,
            It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, OperationalReadinessStatus.Ready)]
    [InlineData(true, OperationalReadinessStatus.Incomplete)]
    public async Task MeasuredPerformance_ShouldNotTurnScopeAdviceIntoRequiredEvidenceDebt(bool missingObjective, OperationalReadinessStatus expected)
    {
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CatalogReply());
        var performance = await _validator.PerformLoadTestingAsync(new McpServerConfig { Endpoint = "https://test.com/mcp", Transport = "http" },
            new PerformanceTestingConfig { MaxConcurrentConnections = 1 }, CancellationToken.None);
        var result = new ValidationResult { PerformanceTesting = performance };
        result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome("performance", "configured-load-objective",
            missingObjective ? ValidationOutcome.Unavailable : ValidationOutcome.Succeeded));

        var assessment = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Ci);

        assessment.Assessments.OperationalReadiness.Status.Should().Be(expected);
        assessment.Claims.Should().Contain(claim => claim.Metadata.ContainsKey("ruleId") && claim.Metadata["ruleId"] == "MCP.GUIDELINE.PERFORMANCE.SYNTHETIC_PROBE",
            "scope advice must remain visible");
    }

    [Fact]
    public async Task PerformLoadTesting_WithAuthRequired_ShouldReturnAuthRequired()
    {
        var config = new McpServerConfig { Endpoint = "https://test.com/mcp", Transport = "http" };
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 401, IsSuccess = false, Headers = new Dictionary<string, string> { { "WWW-Authenticate", "Bearer" } } });

        var result = await _validator.PerformLoadTestingAsync(config, new PerformanceTestingConfig(), CancellationToken.None);

        result.Status.Should().Be(TestStatus.AuthRequired);
    }

    [Fact]
    public async Task PerformLoadTesting_WithSuccessfulRequests_ShouldCalculateMetrics()
    {
        var config = new McpServerConfig { Endpoint = "https://test.com/mcp", Transport = "http" };
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CatalogReply());

        var result = await _validator.PerformLoadTestingAsync(config,
            new PerformanceTestingConfig { MaxConcurrentConnections = 2 }, CancellationToken.None);

        result.LoadTesting.Should().NotBeNull();
        result.LoadTesting.SuccessfulRequests.Should().BeGreaterThan(0);
        result.LoadTesting.FailedRequests.Should().Be(0);
        result.LoadTesting.RequestsPerSecond.Should().BeGreaterThan(0);
        ((object?)result.ResourceUsage.WithinAcceptableLimits).Should().BeNull("successful RPCs do not measure server resource limits");
        ((object?)result.ResourceUsage.Cpu.AverageCpuUsagePercent).Should().BeNull();
        ((object?)result.ResourceUsage.Cpu.PeakCpuUsagePercent).Should().BeNull();
        ((object?)result.ResourceUsage.Memory.InitialMemoryBytes).Should().BeNull();
        ((object?)result.ResourceUsage.Memory.PeakMemoryBytes).Should().BeNull();
        ((object?)result.ResourceUsage.Network.TotalBytesSent).Should().BeNull();
    }

    [Fact]
    public async Task PerformLoadTesting_WithSuccessfulPublicRemote_ShouldRampUpAfterCalibrationStage()
    {
        var config = new McpServerConfig
        {
            Endpoint = "https://test.com/mcp",
            Transport = "http",
            Profile = McpServerProfile.Public
        };

        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CatalogReply());

        var result = await _validator.PerformLoadTestingAsync(config,
            new PerformanceTestingConfig { MaxConcurrentConnections = 10 }, CancellationToken.None);

        result.LoadTesting.MaxConcurrentConnections.Should().Be(10);
        result.Findings.Should().Contain(f => f.RuleId == ValidationFindingRuleIds.PerformancePublicRemoteRampUp);
    }

    [Fact]
    public async Task PerformLoadTesting_WithFailedRequests_ShouldReportErrors()
    {
        var config = new McpServerConfig { Endpoint = "https://test.com/mcp", Transport = "http" };
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 500, IsSuccess = false, ElapsedMs = 100 });

        var result = await _validator.PerformLoadTestingAsync(config,
            new PerformanceTestingConfig { MaxConcurrentConnections = 1 }, CancellationToken.None);

        result.LoadTesting.FailedRequests.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task PerformLoadTesting_WithStdioTransport_ShouldValidateConfig()
    {
        var config = new McpServerConfig { Endpoint = "npx test-server", Transport = "stdio" };
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CatalogReply(10));

        var result = await _validator.PerformLoadTestingAsync(config,
            new PerformanceTestingConfig { MaxConcurrentConnections = 1 }, CancellationToken.None);

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task PerformLoadTesting_WithSubMillisecondElapsedMs_ShouldPreserveFractionalLatency()
    {
        var config = new McpServerConfig { Endpoint = "npx test-server", Transport = "stdio" };
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CatalogReply(0.6));

        var result = await _validator.PerformLoadTestingAsync(config,
            new PerformanceTestingConfig { MaxConcurrentConnections = 1 }, CancellationToken.None);

        result.LoadTesting.Should().NotBeNull();
        result.LoadTesting!.AverageResponseTimeMs.Should().BeApproximately(0.6, 0.01);
        result.LoadTesting.P95ResponseTimeMs.Should().BeApproximately(0.6, 0.01);
    }

    [Fact]
    public async Task PerformLoadTesting_WithRateLimitedRemoteProfile_ShouldSkipInsteadOfFailing()
    {
        var config = new McpServerConfig
        {
            Endpoint = "https://test.com/mcp",
            Transport = "http",
            Profile = McpServerProfile.Public
        };

        var callIndex = -1;
        _httpClient
            .Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var currentCall = Interlocked.Increment(ref callIndex);
                if (currentCall == 0)
                {
                    return CatalogReply(20);
                }

                return new JsonRpcResponse { StatusCode = 429, IsSuccess = false, ElapsedMs = 20 };
            });

        var result = await _validator.PerformLoadTestingAsync(config,
            new PerformanceTestingConfig { MaxConcurrentConnections = 2 }, CancellationToken.None);

        result.Status.Should().Be(TestStatus.Skipped);
        result.LoadTesting.RateLimitedRequests.Should().BeGreaterThan(0);
        result.Message.Should().Contain("transient rate limits");
    }

    [Fact]
    public async Task PerformLoadTesting_WithTransientRateLimits_ShouldRecalibrateBeforeScoring()
    {
        var config = new McpServerConfig
        {
            Endpoint = "https://test.com/mcp",
            Transport = "http",
            Profile = McpServerProfile.Public
        };

        var callIndex = -1;
        _httpClient
            .Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var currentCall = Interlocked.Increment(ref callIndex);
                if (currentCall == 0)
                {
                    return CatalogReply(20);
                }

                if (currentCall <= 20)
                {
                    return currentCall % 2 == 0
                        ? new JsonRpcResponse { StatusCode = 429, IsSuccess = false, ElapsedMs = 20 }
                        : CatalogReply(20);
                }

                return CatalogReply(20);
            });

        var result = await _validator.PerformLoadTestingAsync(config,
            new PerformanceTestingConfig { MaxConcurrentConnections = 4 }, CancellationToken.None);

        result.Status.Should().NotBe(TestStatus.Skipped);
        result.LoadTesting.Should().NotBeNull();
        result.LoadTesting!.MaxConcurrentConnections.Should().Be(2);
        result.LoadTesting.ProbeRoundsExecuted.Should().BeGreaterThan(1);
        result.LoadTesting.ObservedRateLimitedRequests.Should().BeGreaterThan(0);
        result.LoadTesting.ObservedTransientFailures.Should().Be(0);
        result.Findings.Should().Contain(f => f.RuleId == "MCP.GUIDELINE.PERFORMANCE.RECALIBRATED_AFTER_TRANSIENT_LIMITS");
        result.Findings.Should().Contain(f => f.RuleId == ValidationFindingRuleIds.PerformancePressureSignalsObserved);
    }

    [Fact]
    public async Task PerformLoadTesting_WithHealthyToolCallLatency_ShouldPassWithoutBottleneck()
    {
        var config = new McpServerConfig { Endpoint = "https://test.com/mcp", Transport = "http" };

        _httpClient
            .Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string method, object? _, AuthenticationConfig? _, CancellationToken _) =>
            {
                if (method == ValidationConstants.Methods.ToolsCall)
                {
                    return new JsonRpcResponse
                    {
                        StatusCode = 200,
                        IsSuccess = true,
                        RawJson = "{\"result\":{\"content\":[]}}",
                        ElapsedMs = 80
                    };
                }

                return new JsonRpcResponse
                {
                    StatusCode = 200,
                    IsSuccess = true,
                    RawJson = "{\"result\":{\"tools\":[{\"name\":\"echo\"}]}}",
                    ElapsedMs = 80
                };
            });

        var result = await _validator.PerformLoadTestingAsync(config,
            new PerformanceTestingConfig { MaxConcurrentConnections = 2 }, CancellationToken.None);

        result.Status.Should().Be(TestStatus.Passed);
        result.Score.Should().Be(100);
        result.PerformanceBottlenecks.Should().NotContain(b => b.Contains("tools/call latency", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestResourceExhaustion_ConfiguredDeadline_ShouldRemainDistinctFromCallerCancellation(bool callerCancellation)
    {
        using var cancellation = new CancellationTokenSource();
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
                It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(async (string endpoint, string method, object? parameters, AuthenticationConfig? authentication, CancellationToken token) =>
            {
                if (callerCancellation) cancellation.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new JsonRpcResponse { StatusCode = 200, IsSuccess = true };
            });

        var result = await _validator.TestResourceExhaustionAsync(new McpServerConfig
            { Endpoint = "https://example.invalid/mcp", Transport = "http", TimeoutMs = 25 }, ["connections"], cancellation.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        result.Status.Should().Be(callerCancellation ? TestStatus.Cancelled : TestStatus.Inconclusive);
        result.MeasurementDisposition.Should().Be(callerCancellation
            ? PerformanceMeasurementDisposition.Cancelled : PerformanceMeasurementDisposition.TimedOut);
        result.ResourceUsage.WithinAcceptableLimits.Should().BeNull();
    }

    [Fact]
    public async Task TestResourceExhaustion_LaterBatchTimeout_ShouldNotDowngradeObservedFailure()
    {
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
                It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++calls <= 50
                ? Task.FromResult(new JsonRpcResponse { StatusCode = 500, IsSuccess = false })
                : Task.FromException<JsonRpcResponse>(new TimeoutException("Synthetic later timeout.")));

        var result = await _validator.TestResourceExhaustionAsync(new McpServerConfig
            { Endpoint = "https://example.invalid/mcp", Transport = "http" }, ["connections", "threads"]);

        result.Status.Should().Be(TestStatus.Failed);
        result.MeasurementDisposition.Should().Be(PerformanceMeasurementDisposition.Unavailable);
        result.PerformanceBottlenecks.Should().ContainSingle(value => value.Contains("50/50 failed", StringComparison.Ordinal));
        calls.Should().Be(100);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestResourceExhaustion_MixedFaults_ShouldRetainCompletedOutcomes(bool blockedResponses)
    {
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
                It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++calls == 50
                ? Task.FromException<JsonRpcResponse>(new TimeoutException("Synthetic timeout."))
                : Task.FromResult(new JsonRpcResponse
                {
                    StatusCode = blockedResponses ? -1 : 500, IsSuccess = false,
                    ProbeContext = blockedResponses ? new ProbeContext { ResponseClassification = ProbeResponseClassification.PolicyBlocked } : null
                }));

        var result = await _validator.TestResourceExhaustionAsync(new McpServerConfig
            { Endpoint = "https://example.invalid/mcp", Transport = "http" }, ["connections"]);

        result.Status.Should().Be(blockedResponses ? TestStatus.Inconclusive : TestStatus.Failed);
        result.MeasurementDisposition.Should().Be(blockedResponses ? PerformanceMeasurementDisposition.Blocked : PerformanceMeasurementDisposition.Unavailable);
        if (blockedResponses) result.PerformanceBottlenecks.Should().BeEmpty();
        else result.PerformanceBottlenecks.Should().ContainSingle(value => value.Contains("49/50 failed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("timeout", TestStatus.Inconclusive, PerformanceMeasurementDisposition.TimedOut)]
    [InlineData("cancelled", TestStatus.Inconclusive, PerformanceMeasurementDisposition.TimedOut)]
    [InlineData("connection", TestStatus.Inconclusive, PerformanceMeasurementDisposition.Unavailable)]
    [InlineData("unsupported", TestStatus.Inconclusive, PerformanceMeasurementDisposition.Unavailable)]
    [InlineData("framework", TestStatus.Error, PerformanceMeasurementDisposition.Unavailable)]
    public async Task TestResourceExhaustion_Exceptions_ShouldPreserveLocalAttribution(
        string failure, TestStatus expectedStatus, PerformanceMeasurementDisposition expectedDisposition)
    {
        Exception exception = failure switch
        {
            "timeout" => new TimeoutException("synthetic-exception-canary"),
            "cancelled" => new TaskCanceledException("synthetic-exception-canary"),
            "connection" => new HttpRequestException("synthetic-exception-canary"),
            "unsupported" => new NotSupportedException("synthetic-exception-canary"),
            _ => new InvalidOperationException("synthetic-exception-canary")
        };
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>())).ThrowsAsync(exception);

        var result = await _validator.TestResourceExhaustionAsync(new McpServerConfig
            { Endpoint = "https://example.invalid/mcp", Transport = "http" }, ["connections"]);

        result.Status.Should().Be(expectedStatus);
        result.MeasurementDisposition.Should().Be(expectedDisposition);
        result.PerformanceBottlenecks.Should().BeEmpty();
        System.Text.Json.JsonSerializer.Serialize(result).Should().NotContain("synthetic-exception-canary");
    }

    [Fact]
    public async Task TestResourceExhaustion_DispatchFailure_ShouldDrainStartedRequests()
    {
        var pending = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (++calls == 1) return pending.Task;
                throw new Mcp.Benchmark.Core.Exceptions.OperationAdmissionException("Synthetic exhausted admission.");
            });
        var operation = _validator.TestResourceExhaustionAsync(new McpServerConfig
            { Endpoint = "https://example.invalid/mcp", Transport = "http" }, ["connections"]);
        try
        {
            operation.IsCompleted.Should().BeFalse("started requests remain owned after a later dispatch refusal");
        }
        finally { pending.TrySetResult(new JsonRpcResponse { StatusCode = 200, IsSuccess = true }); }

        var result = await operation.WaitAsync(TimeSpan.FromSeconds(10));

        result.MeasurementDisposition.Should().Be(PerformanceMeasurementDisposition.Blocked);
        calls.Should().Be(2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TestResourceExhaustion_AdmissionAndAuthentication_ShouldNotBecomeTargetFailure(bool blocked, bool responseDenial)
    {
        var setup = _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()));
        if (responseDenial) setup.ReturnsAsync(new JsonRpcResponse
        {
            StatusCode = -1, IsSuccess = false,
            ProbeContext = new ProbeContext { ResponseClassification = ProbeResponseClassification.PolicyBlocked }
        });
        else if (blocked) setup.Throws(new Mcp.Benchmark.Core.Exceptions.OperationAdmissionException("Synthetic admission denial."));
        else setup.ReturnsAsync(new JsonRpcResponse { StatusCode = 401, IsSuccess = false });

        var result = await _validator.TestResourceExhaustionAsync(new McpServerConfig
            { Endpoint = "https://example.invalid/mcp", Transport = "http" }, ["connections"]);

        result.Status.Should().Be(blocked ? TestStatus.Inconclusive : TestStatus.AuthRequired);
        result.MeasurementDisposition.Should().Be(blocked ? PerformanceMeasurementDisposition.Blocked : PerformanceMeasurementDisposition.AuthRequired);
        result.ResourceUsage.WithinAcceptableLimits.Should().BeNull();
        result.ResourceUsage.ResourceExhaustionEvents.Should().BeEmpty();
        result.PerformanceBottlenecks.Should().BeEmpty();
    }

    [Theory]
    [InlineData(200, TestStatus.Inconclusive)]
    [InlineData(500, TestStatus.Failed)]
    [InlineData(503, TestStatus.Inconclusive)]
    [InlineData(429, TestStatus.Inconclusive)]
    [InlineData(0, TestStatus.Inconclusive)]
    public async Task TestResourceExhaustion_ShouldSeparateTransportFailuresFromResourceClaims(int statusCode, TestStatus expectedStatus)
    {
        var config = new McpServerConfig { Endpoint = "https://test.com/mcp", Transport = "http" };
        _httpClient
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<object>(),
                It.IsAny<AuthenticationConfig>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = statusCode, IsSuccess = statusCode == 200 });

        var result = await _validator.TestResourceExhaustionAsync(config, ["connections"], CancellationToken.None);

        result.Status.Should().Be(expectedStatus);
        result.ResourceUsage.WithinAcceptableLimits.Should().BeNull();
        result.ResourceUsage.ResourceExhaustionEvents.Should().BeEmpty();
        if (expectedStatus == TestStatus.Failed)
            result.PerformanceBottlenecks.Should().ContainSingle(eventText => eventText.Contains("50/50 failed", StringComparison.Ordinal));
        else result.PerformanceBottlenecks.Should().BeEmpty();
        _httpClient.Verify(client => client.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(),
            It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()), Times.Exactly(50));
    }
}
