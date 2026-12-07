using System.Text.Json;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Registries;
using Mcp.Benchmark.Infrastructure.Http;
using Mcp.Benchmark.Infrastructure.Utilities;
using Mcp.Compliance.Spec;

namespace Mcp.Benchmark.Infrastructure.Validators;

public partial class PerformanceValidator
{
    public Task<PerformanceTestResult> PerformReadWorkloadAsync(McpServerConfig serverConfig, PerformanceTestingConfig config,
        ToolTestingConfig toolInputs, CancellationToken cancellationToken = default)
    {
        var workload = ReadOperationWorkloads.Capture(config, toolInputs)
            ?? throw new ArgumentException("An explicit read workload is required.");
        var selectedInputs = new ToolTestingConfig
        {
            CustomScenarios = [new()
            {
                ToolName = workload.ToolName,
                Parameters = workload.Input.Arguments.EnumerateObject()
                    .ToDictionary(property => property.Name, property => (object)property.Value.Clone(), StringComparer.Ordinal)
            }]
        };
        return ExecuteValidationAsync<PerformanceTestResult>(serverConfig, "Read Operation Workload", async (result, ct) =>
        {
            var assertionFailures = 0;
            var warmupAssertionFailures = 0;
            result.ReadWorkload = new()
            {
                Name = workload.Name,
                ToolName = workload.ToolName,
                RequestedMeasurements = workload.Requests,
                RequestedWarmups = workload.WarmupRequests,
                DeadlineSeconds = workload.DeadlineSeconds,
                ResponseTimeThresholdMs = workload.ResponseTimeThresholdMs,
                Concurrency = workload.Concurrency,
                UnstartedMeasurements = workload.Requests
            };
            if (serverConfig.ProtocolVersion is not { } protocolVersion || !SchemaRegistryProtocolVersions.IsAvailableVersion(protocolVersion))
                return Finish(TestStatus.Inconclusive, PerformanceMeasurementDisposition.Unavailable, "protocol-revision-unavailable");
            using var selection = ValidationInvocationScope.BeginRun(new() { ToolTesting = selectedInputs });
            var started = _timeProvider.GetTimestamp();
            bool DeadlineExpired() => _timeProvider.GetElapsedTime(started) >= TimeSpan.FromSeconds(workload.DeadlineSeconds);
            using var duration = new CancellationTokenSource(TimeSpan.FromSeconds(workload.DeadlineSeconds), _timeProvider);
            using var requests = CancellationTokenSource.CreateLinkedTokenSource(ct, duration.Token);
            using var callerBoundary = ValidationDispatchBoundary.Begin(cancellationToken,
                _timeProvider.GetUtcNow().AddSeconds(workload.DeadlineSeconds), _timeProvider);
            using var boundary = ValidationDispatchBoundary.Begin(requests.Token);
            var token = requests.Token;
            try
            {
                var response = await _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ToolsList,
                    null, serverConfig.Authentication, token);
                if (response.ProbeContext?.ResponseClassification == ProbeResponseClassification.PolicyBlocked)
                    return Finish(TestStatus.Inconclusive, PerformanceMeasurementDisposition.Blocked, "catalog-policy-blocked");
                if (AuthenticationChallengeInterpreter.Inspect(response).RequiresAuthentication)
                    return Finish(TestStatus.AuthRequired, PerformanceMeasurementDisposition.AuthRequired, "catalog-authentication-required");
                var enumeration = new CatalogEnumerationEvidence();
                var issues = new List<string>();
                var tools = new List<ToolValidator.ToolInfo>();
                await foreach (var item in BoundedCatalogReader.ReadAsync(response, "tools", CatalogEnumerationLimits.MaximumItems,
                    enumeration, issues, (cursor, itemToken) => _httpClient.CallAsync(serverConfig.Endpoint!,
                        ValidationConstants.Methods.ToolsList, new { cursor }, serverConfig.Authentication, itemToken), token))
                {
                    var tool = ToolValidator.ParseToolItem(item, issues, _ => { });
                    if (tool == null) enumeration.RejectedItems++;
                    else { tools.Add(tool); enumeration.RecoveredItems++; }
                }
                if (!ValidationInvocationScope.BindCatalog(ValidationConstants.Methods.ToolsCall, tools.Select(tool => tool.Name),
                        enumeration.IsComplete && enumeration.RejectedItems == 0) ||
                    tools.Count(tool => tool.Name == workload.ToolName) != 1)
                    return Finish(TestStatus.Inconclusive, PerformanceMeasurementDisposition.Unavailable, "catalog-unavailable-or-ambiguous");
                var selected = tools.Single(tool => tool.Name == workload.ToolName);
                if (selected.ReadOnlyHint != true || selected.DestructiveHint == true)
                    return Finish(TestStatus.Inconclusive, PerformanceMeasurementDisposition.Blocked, "read-only-admission-unavailable");
                var inputs = new Dictionary<string, CapturedToolScenario>(StringComparer.Ordinal) { [workload.ToolName] = workload.Input };
                if (!ToolValidator.TryCreateToolCallParams(selected, serverConfig, inputs, _schemaRegistry, _schemaValidator, out var parameters))
                    return Finish(TestStatus.Inconclusive, PerformanceMeasurementDisposition.Blocked, "input-schema-admission-unavailable");
                var shape = BuiltInProtocolFeaturePack.GetToolStructuredOutputShape(protocolVersion);
                Task<JsonRpcResponse> Send(CancellationToken operationToken) => _httpClient.CallAsync(serverConfig.Endpoint!,
                    ValidationConstants.Methods.ToolsCall, parameters, serverConfig.Authentication, operationToken);
                TestStatus Assess(JsonRpcResponse observed, bool warmup)
                {
                    var evaluated = new IndividualToolResult { ToolName = workload.ToolName };
                    ToolValidator.AssessPositiveToolResponse(observed, selected, evaluated, shape, serverConfig.ProtocolVersion,
                        _schemaRegistry, _schemaValidator);
                    if (evaluated.Status != TestStatus.Passed) return evaluated.Status;
                    if (workload.Input.ResultAssertion == null) return TestStatus.Inconclusive;
                    using var document = JsonDocument.Parse(observed.RawJson!);
                    if (OperatorResultAssertions.EvaluateCompleted(workload.ToolName, workload.Input.ResultAssertion,
                        document.RootElement.GetProperty("result"), observed.ProbeContext).ObservedOutcome == ValidationOutcome.Succeeded)
                        return TestStatus.Passed;
                    if (warmup) Interlocked.Increment(ref warmupAssertionFailures);
                    else Interlocked.Increment(ref assertionFailures);
                    return TestStatus.Failed;
                }

                if (workload.WarmupRequests > 0)
                {
                    var warmup = await ExecuteLoadProbeRoundAsync(serverConfig, 1, workload.WarmupRequests, token,
                        send: Send, assess: observed => Assess(observed, true), deadlineExpired: DeadlineExpired);
                    result.ReadWorkload.Warmup = ProjectReadMetrics(warmup, 1);
                    if (warmup.Interruption != null || warmup.SuccessfulRequests != workload.WarmupRequests)
                        return FinishRound(warmup, "warmup");
                }
                var measured = await ExecuteLoadProbeRoundAsync(serverConfig, workload.Concurrency, workload.Requests, token,
                    send: Send, assess: observed => Assess(observed, false), deadlineExpired: DeadlineExpired);
                result.LoadTesting = ProjectReadMetrics(measured, workload.Concurrency);
                result.Throughput = new()
                {
                    RequestsPerSecond = result.LoadTesting.RequestsPerSecond,
                    TransactionsPerMinute = result.LoadTesting.RequestsPerSecond * 60,
                    PeakThroughput = result.LoadTesting.RequestsPerSecond
                };
                if (measured.Interruption != null || measured.SuccessfulRequests != workload.Requests)
                    return FinishRound(measured, "measurement");
                if (measured.ResponseTimes.Count != workload.Requests)
                    return Finish(TestStatus.Inconclusive, PerformanceMeasurementDisposition.Unavailable, "latency-samples-incomplete");
                var met = result.LoadTesting.AverageResponseTimeMs <= workload.ResponseTimeThresholdMs;
                result.Throughput.MeetsPerformanceTargets = met;
                result.Score = _scoringStrategy.CalculateScore(result);
                return Finish(met ? TestStatus.Passed : TestStatus.Failed, PerformanceMeasurementDisposition.Captured,
                    met ? "count-completed" : "average-latency-threshold-exceeded");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return Finish(cancellationToken.IsCancellationRequested ? TestStatus.Cancelled : TestStatus.Inconclusive,
                    cancellationToken.IsCancellationRequested ? PerformanceMeasurementDisposition.Cancelled :
                    PerformanceMeasurementDisposition.TimedOut, "preparation-interrupted");
            }
            catch (Exception exception) when (ValidationReliability.IsPolicyBlockedException(exception))
            {
                return Finish(TestStatus.Inconclusive, PerformanceMeasurementDisposition.Blocked, "preparation-policy-blocked");
            }

            PerformanceTestResult FinishRound(LoadProbeRound round, string phase)
            {
                if (round.FrameworkFailure)
                    return Finish(TestStatus.Error, PerformanceMeasurementDisposition.Unavailable, phase + "-framework-error");
                if (token.IsCancellationRequested || DeadlineExpired())
                    return Finish(cancellationToken.IsCancellationRequested ? TestStatus.Cancelled : TestStatus.Inconclusive,
                        cancellationToken.IsCancellationRequested ? PerformanceMeasurementDisposition.Cancelled :
                        PerformanceMeasurementDisposition.TimedOut, phase + "-interrupted");
                if (round.Interruption != null)
                    return Finish(round.Interruption == "authentication-required" ? TestStatus.AuthRequired : TestStatus.Inconclusive,
                        round.Interruption == "authentication-required" ? PerformanceMeasurementDisposition.AuthRequired :
                        round.Interruption == "execution-policy-blocked" ? PerformanceMeasurementDisposition.Blocked :
                        PerformanceMeasurementDisposition.Unavailable, phase + "-" + round.Interruption);
                var assertionFailed = phase == "warmup" ? warmupAssertionFailures > 0 : assertionFailures > 0;
                return Finish(TestStatus.Failed, phase == "warmup" ? PerformanceMeasurementDisposition.Unavailable :
                    PerformanceMeasurementDisposition.Captured, phase + (assertionFailed ? "-assertion-failed" : "-operation-failed"));
            }

            PerformanceTestResult Finish(TestStatus status, PerformanceMeasurementDisposition disposition, string termination)
            {
                result.Status = status;
                result.MeasurementDisposition = disposition;
                result.ReadWorkload.Termination = termination;
                result.ReadWorkload.AssertionFailures = assertionFailures;
                result.ReadWorkload.WarmupAssertionFailures = warmupAssertionFailures;
                result.ReadWorkload.UnstartedMeasurements = Math.Max(0, workload.Requests - result.LoadTesting.TotalRequests);
                result.ReadWorkload.UnconfirmedMeasurements = Math.Max(0, result.LoadTesting.TotalRequests -
                    result.LoadTesting.SuccessfulRequests - result.LoadTesting.FailedRequests);
                if (status is TestStatus.Passed or TestStatus.Failed &&
                    ReadOperationWorkloads.EffectiveOutcome(result) == ValidationOutcome.Inconclusive)
                {
                    result.Status = TestStatus.Inconclusive;
                    result.MeasurementDisposition = PerformanceMeasurementDisposition.Unavailable;
                    result.ReadWorkload.Termination = termination = "measurement-evidence-incomplete";
                    result.Throughput.MeetsPerformanceTargets = false;
                    result.Score = 0;
                }
                result.Message = termination == "average-latency-threshold-exceeded"
                    ? FormattableString.Invariant($"Read-operation workload average latency {result.LoadTesting.AverageResponseTimeMs:G}ms exceeds the {workload.ResponseTimeThresholdMs}ms operator limit; warm-up is excluded.")
                    : $"Read-operation workload {termination}; warm-up is excluded from measured latency and throughput.";
                return result;
            }
        }, cancellationToken);
    }

    private static LoadTestResult ProjectReadMetrics(LoadProbeRound round, int concurrency) => new()
    {
        TotalRequests = round.TotalRequests,
        SuccessfulRequests = round.SuccessfulRequests,
        FailedRequests = round.FailedRequests,
        RateLimitedRequests = round.RateLimitedRequests,
        ObservedRateLimitedRequests = round.RateLimitedRequests,
        ObservedTransientFailures = round.TransientFailures,
        ProbeRoundsExecuted = 1,
        MaxConcurrentConnections = concurrency,
        PeakInFlightRequests = round.PeakInFlightRequests,
        TimingSampleCount = round.ResponseTimes.Count,
        ObservationDurationMs = round.Duration.TotalMilliseconds,
        AverageResponseTimeMs = round.ResponseTimes.Count > 0 ? round.ResponseTimes.Average() : 0,
        MedianResponseTimeMs = PerformanceMetricsCalculator.GetPercentile(round.ResponseTimes, 0.5),
        P95ResponseTimeMs = PerformanceMetricsCalculator.GetPercentile(round.ResponseTimes, 0.95),
        P99ResponseTimeMs = PerformanceMetricsCalculator.GetPercentile(round.ResponseTimes, 0.99),
        MinResponseTimeMs = round.ResponseTimes.Count > 0 ? round.ResponseTimes[0] : 0,
        MaxResponseTimeMs = round.ResponseTimes.Count > 0 ? round.ResponseTimes[^1] : 0,
        RequestsPerSecond = PerformanceMetricsCalculator.CalculateThroughput(round.SuccessfulRequests, round.Duration),
        ServerStabilityMaintained = round.Interruption == null && round.SuccessfulRequests == round.TotalRequests
    };
}
