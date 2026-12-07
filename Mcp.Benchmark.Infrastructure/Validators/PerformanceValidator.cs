using System;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Infrastructure.Http;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Services;

using Mcp.Benchmark.Infrastructure.Strategies.Scoring;
using Mcp.Benchmark.Infrastructure.Utilities;
using Mcp.Compliance.Spec;

namespace Mcp.Benchmark.Infrastructure.Validators;

/// <summary>
/// Performance validator implementation for MCP server load testing and performance benchmarking.
/// Measures server performance under various load conditions and identifies bottlenecks.
/// </summary>
public partial class PerformanceValidator : BaseValidator<PerformanceValidator>, IPerformanceValidator
{
    private readonly IMcpHttpClient _httpClient;
    private readonly IScoringStrategy<PerformanceTestResult> _scoringStrategy;
    private readonly TimeProvider _timeProvider;
    private readonly ISchemaRegistry _schemaRegistry;
    private readonly ISchemaValidator _schemaValidator;

    /// <summary>
    /// Initializes a new instance of the PerformanceValidator class.
    /// </summary>
    public PerformanceValidator(ILogger<PerformanceValidator> logger, IMcpHttpClient httpClient, TimeProvider? timeProvider = null,
        ISchemaRegistry? schemaRegistry = null, ISchemaValidator? schemaValidator = null)
        : base(logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _scoringStrategy = new PerformanceScoringStrategy();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _schemaRegistry = schemaRegistry ?? new EmbeddedSchemaRegistry();
        _schemaValidator = schemaValidator ?? new JsonSchemaValidator();
    }

    /// <summary>
    /// Performs load testing with concurrent connections and requests.
    /// </summary>
    public async Task<PerformanceTestResult> PerformLoadTestingAsync(McpServerConfig serverConfig, PerformanceTestingConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.ValidateSupportedWorkload();
        if (config.HasReadWorkload)
            throw new ArgumentException("Use PerformReadWorkloadAsync with the referenced exact tool inputs.");
        return await ExecuteValidationAsync<PerformanceTestResult>(serverConfig, "Load Testing", async (result, ct) =>
        {
            if (!config.HasCatalogWork)
            {
                result.Status = TestStatus.Skipped;
                result.MeasurementDisposition = PerformanceMeasurementDisposition.NotEvaluated;
                result.Message = "Catalog measurements are disabled by configuration; no requests were sent.";
                return result;
            }
            var targetConcurrency = config.TestConcurrentRequests ? Math.Clamp(config.MaxConcurrentConnections, 1, 512) : 1;
            var requestedDuration = config.LoadTestDurationSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
            var concurrentConnections = requestedDuration.HasValue
                ? targetConcurrency
                : ValidationCalibration.GetInitialPerformanceProbeConcurrency(serverConfig, targetConcurrency);
            var probeRoundCount = 0;

            // Check connectivity and auth status - use provided auth if available
            JsonRpcResponse authCheckResponse;
            try
            {
                authCheckResponse = await _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ToolsList, null, serverConfig.Authentication, ct);
            }
            catch (Exception ex) when (ValidationReliability.IsPolicyBlockedException(ex))
            {
                result.Status = TestStatus.Inconclusive;
                result.MeasurementDisposition = PerformanceMeasurementDisposition.Blocked;
                result.Message = "Load measurement could not start because execution policy blocked the connectivity probe.";
                return result;
            }
            if (authCheckResponse.ProbeContext?.ResponseClassification == ProbeResponseClassification.PolicyBlocked)
            {
                result.Status = TestStatus.Inconclusive;
                result.MeasurementDisposition = PerformanceMeasurementDisposition.Blocked;
                result.Message = "Load measurement could not start because execution policy blocked the connectivity probe.";
                return result;
            }
            
            // If we get 401/403, it means performance evidence cannot be collected until authentication succeeds.
            var authChallenge = AuthenticationChallengeInterpreter.Inspect(authCheckResponse);
            if (authChallenge.RequiresAuthentication)
            {
                result.Status = TestStatus.AuthRequired;
                result.MeasurementDisposition = PerformanceMeasurementDisposition.AuthRequired;
                result.Score = 0;
                
                // Determine if this is a failure (bad token) or just enforcement (no token)
                bool isAuthFailure = serverConfig.Authentication != null && 
                                     McpAuthenticationHelper.HasCredential(serverConfig.Authentication);

                string message = isAuthFailure
                    ? "Authentication failed during performance test initialization."
                    : (authChallenge.HasWwwAuthenticateHeader 
                        ? "Performance testing requires authentication; rerun with credentials for load evidence."
                        : "Performance testing requires authentication but the challenge omitted WWW-Authenticate metadata.");

                result.Message = message;
                result.PerformanceBottlenecks.Add(message);
                result.Findings.Add(new ValidationFinding
                {
                    RuleId = ValidationFindingRuleIds.PerformanceAuthRequiredAdvisory,
                    Category = "Performance",
                    Component = "load-testing",
                    Severity = ValidationFindingSeverity.Info,
                    Summary = "Performance evidence could not be collected because the endpoint requires authentication before a synthetic load probe can run safely.",
                    Recommendation = "Run a workload-specific performance benchmark with appropriate credentials if operational capacity must be measured.",
                    Source = ValidationRuleSource.Guideline
                });
                Logger.LogInformation("Performance testing requires authentication: {Message}", message);
                return result;
            }
            
            LoadProbeRound? round = null;
            var calibrationAttempt = 1;
            var observedRateLimitedRequests = 0;
            var observedTransientFailures = 0;
            while (true)
            {
                round = await ExecuteLoadProbeRoundAsync(
                    serverConfig,
                    concurrentConnections,
                    requestedDuration.HasValue ? ExecutionPolicyDefaults.MaximumRequests - 1
                        : ValidationCalibration.GetPerformanceProbeRequestCount(serverConfig, concurrentConnections, targetConcurrency),
                    ct, requestedDuration);
                probeRoundCount++;
                observedRateLimitedRequests += round.RateLimitedRequests;
                observedTransientFailures += round.TransientFailures;
                if (requestedDuration.HasValue || round.Interruption != null || round.CatalogFailures > 0)
                    break;

                if (!ValidationReliability.ShouldRetryPerformanceCalibration(
                        calibrationAttempt,
                        ValidationReliability.DefaultPerformanceCalibrationAttempts,
                        round.TotalRequests,
                        round.SuccessfulRequests,
                        round.RateLimitedRequests,
                        round.TransientFailures))
                {
                    if (ValidationCalibration.ShouldEscalatePerformanceProbe(
                            serverConfig,
                            concurrentConnections,
                            targetConcurrency,
                            round.FailedRequests,
                            round.RateLimitedRequests,
                            round.TransientFailures))
                    {
                        result.Findings.Add(new ValidationFinding
                        {
                            RuleId = ValidationFindingRuleIds.PerformancePublicRemoteRampUp,
                            Category = "Performance",
                            Component = "load-testing",
                            Severity = ValidationFindingSeverity.Info,
                            Summary = $"Public remote synthetic load probe stabilized at concurrency {concurrentConnections} before ramping to the configured target concurrency {targetConcurrency}.",
                            Recommendation = "Interpret the final round as the scored measurement; the initial round was used to avoid front-loading public endpoints with an immediate peak probe.",
                            Source = ValidationRuleSource.Guideline,
                            Metadata = new Dictionary<string, string>
                            {
                                ["initialConcurrency"] = concurrentConnections.ToString(),
                                ["targetConcurrency"] = targetConcurrency.ToString()
                            }
                        });

                        concurrentConnections = targetConcurrency;
                        continue;
                    }

                    break;
                }

                var nextConcurrency = ValidationReliability.GetReducedConcurrency(concurrentConnections);
                result.Findings.Add(new ValidationFinding
                {
                    RuleId = ValidationFindingRuleIds.PerformanceRecalibratedAfterTransientLimits,
                    Category = "Performance",
                    Component = "load-testing",
                    Severity = ValidationFindingSeverity.Info,
                    Summary = $"Synthetic load probe observed transient limits at concurrency {concurrentConnections}; retrying calibration at reduced concurrency {nextConcurrency}.",
                    Recommendation = "Interpret the final performance result using the stabilized calibration round rather than the initial throttled probe.",
                    Source = ValidationRuleSource.Guideline,
                    Metadata = new Dictionary<string, string>
                    {
                        ["attempt"] = calibrationAttempt.ToString(),
                        ["previousConcurrency"] = concurrentConnections.ToString(),
                        ["nextConcurrency"] = nextConcurrency.ToString(),
                        ["rateLimitedRequests"] = round.RateLimitedRequests.ToString(),
                        ["transientFailures"] = round.TransientFailures.ToString()
                    }
                });

                concurrentConnections = nextConcurrency;
                calibrationAttempt++;
            }

            // Calculate metrics using the shared calculator
            var finalRound = round ?? throw new InvalidOperationException("Load probe did not execute.");
            var avgResponseTime = finalRound.ResponseTimes.Count > 0 ? finalRound.ResponseTimes.Average() : 0;
            var requestsPerSecond = PerformanceMetricsCalculator.CalculateThroughput(finalRound.SuccessfulRequests, finalRound.Duration);
            var p95 = PerformanceMetricsCalculator.GetPercentile(finalRound.ResponseTimes, 0.95);
            var p99 = PerformanceMetricsCalculator.GetPercentile(finalRound.ResponseTimes, 0.99);

            result.LoadTesting = new LoadTestResult
            {
                TimingSampleCount = finalRound.ResponseTimes.Count,
                PeakInFlightRequests = finalRound.PeakInFlightRequests,
                ObservationDurationMs = finalRound.Duration.TotalMilliseconds,
                MaxConcurrentConnections = concurrentConnections,
                TotalRequests = finalRound.TotalRequests,
                SuccessfulRequests = finalRound.SuccessfulRequests,
                FailedRequests = finalRound.FailedRequests,
                RateLimitedRequests = finalRound.RateLimitedRequests,
                ProbeRoundsExecuted = probeRoundCount,
                ObservedRateLimitedRequests = observedRateLimitedRequests,
                ObservedTransientFailures = observedTransientFailures,
                AverageResponseTimeMs = avgResponseTime,
                MedianResponseTimeMs = finalRound.ResponseTimes.Count > 0 ? finalRound.ResponseTimes.OrderBy(x => x).ElementAt(finalRound.ResponseTimes.Count / 2) : 0,
                P95ResponseTimeMs = p95,
                P99ResponseTimeMs = p99,
                MaxResponseTimeMs = finalRound.ResponseTimes.Count > 0 ? finalRound.ResponseTimes.Max() : 0,
                MinResponseTimeMs = finalRound.ResponseTimes.Count > 0 ? finalRound.ResponseTimes.Min() : 0,
                RequestsPerSecond = requestsPerSecond,
                ServerStabilityMaintained = finalRound.FailedRequests < finalRound.TotalRequests * 0.05
            };

            result.Findings.Add(new ValidationFinding
            {
                RuleId = "MCP.GUIDELINE.PERFORMANCE.SYNTHETIC_PROBE",
                Category = "Performance",
                Component = ValidationConstants.Methods.ToolsList,
                Severity = ValidationFindingSeverity.Info,
                Summary = $"Synthetic load probe executed against {ValidationConstants.Methods.ToolsList} using {finalRound.TotalRequests} requests at concurrency {concurrentConnections}.",
                Recommendation = "Interpret this as a generic pressure probe, not a workload-specific SLA benchmark.",
                Source = ValidationRuleSource.Guideline,
                Metadata = new Dictionary<string, string>
                {
                    ["requirementLevel"] = nameof(AssuranceRequirementLevel.May),
                    ["requests"] = finalRound.TotalRequests.ToString(),
                    ["concurrency"] = concurrentConnections.ToString(),
                    ["operation"] = ValidationConstants.Methods.ToolsList,
                    ["measurementPolicy"] = requestedDuration.HasValue ? "duration-based" : "count-based",
                    ["requestedDurationSeconds"] = config.LoadTestDurationSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "not-configured",
                    ["observationDurationMs"] = finalRound.Duration.TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["dispatchRequestLimit"] = (requestedDuration.HasValue ? ExecutionPolicyDefaults.MaximumRequests - 1
                        : ValidationCalibration.GetPerformanceProbeRequestCount(serverConfig, concurrentConnections, targetConcurrency)).ToString(),
                    ["termination"] = finalRound.Interruption ?? (requestedDuration.HasValue ? "duration-completed" : "count-completed")
                }
            });

            if (result.LoadTesting.PressureSignalsObserved)
            {
                result.Findings.Add(new ValidationFinding
                {
                    RuleId = ValidationFindingRuleIds.PerformancePressureSignalsObserved,
                    Category = "Performance",
                    Component = "load-testing",
                    Severity = ValidationFindingSeverity.Info,
                    Summary = $"Synthetic load probe executed {probeRoundCount} round(s) and observed {observedRateLimitedRequests} rate-limited request(s) plus {observedTransientFailures} retryable transient failure(s) across calibration.",
                    Recommendation = "Review rate-limit and retry telemetry alongside final latency before treating the probe as representative of steady-state performance.",
                    Source = ValidationRuleSource.Guideline,
                    Metadata = new Dictionary<string, string>
                    {
                        ["probeRoundsExecuted"] = probeRoundCount.ToString(),
                        ["observedRateLimitedRequests"] = observedRateLimitedRequests.ToString(),
                        ["observedTransientFailures"] = observedTransientFailures.ToString()
                    }
                });
            }

            result.ResourceUsage = new ResourceUsageMetrics();
            var completeLatency = config.TestResponseTimes && finalRound.Interruption == null &&
                finalRound.TotalRequests > 0 && finalRound.ResponseTimes.Count == finalRound.TotalRequests;
            var metricAssessment = PerformanceMetricsCalculator.AssessLoadMetrics(
                avgResponseTime, result.LoadTesting.ErrorRate, p99, completeLatency ? config.ResponseTimeThresholdMs : null);
            result.Throughput = new ThroughputMetrics
            {
                RequestsPerSecond = requestsPerSecond,
                BytesPerSecond = 0, // Not measured at transport layer
                TransactionsPerMinute = requestsPerSecond * 60,
                PeakThroughput = requestsPerSecond,
                MeetsPerformanceTargets = metricAssessment.ResponseTimeTargetMet == true &&
                    finalRound.SuccessfulRequests > 0 && finalRound.CatalogFailures == 0
            };

            if (finalRound.CatalogFailures > 0)
            {
                result.Findings.Add(new ValidationFinding
                {
                    RuleId = ValidationFindingRuleIds.PerformanceCatalogOperationFailed,
                    Category = "Performance", Component = ValidationConstants.Methods.ToolsList,
                    Source = ValidationRuleSource.Guideline, Severity = ValidationFindingSeverity.High,
                    ObservedOutcome = ValidationOutcome.Failed,
                    Summary = "Observed catalog replies did not complete successfully during load measurement.",
                    Recommendation = "Inspect the catalog RPC failures separately from HTTP transport success; no business-workload claim is made.",
                    Metadata = new()
                    {
                        ["requirementLevel"] = nameof(AssuranceRequirementLevel.OperationalObjective),
                        ["failedCatalogReplies"] = finalRound.CatalogFailures.ToString(CultureInfo.InvariantCulture),
                        ["rpcErrorCount"] = finalRound.RpcErrors.ToString(CultureInfo.InvariantCulture),
                        ["rpcErrorCodes"] = string.Join(",", finalRound.RpcErrorCodes.Select(code => code.ToString(CultureInfo.InvariantCulture))),
                        ["rpcErrorCodeLimit"] = "16"
                    }
                });
            }

            if (finalRound.Interruption != null)
            {
                result.Status = finalRound.FrameworkFailure ? TestStatus.Error :
                    cancellationToken.IsCancellationRequested ? TestStatus.Cancelled :
                    finalRound.Interruption == "authentication-required" ? TestStatus.AuthRequired : TestStatus.Inconclusive;
                result.MeasurementDisposition = finalRound.FrameworkFailure ? PerformanceMeasurementDisposition.Unavailable
                    : ct.IsCancellationRequested
                    ? (cancellationToken.IsCancellationRequested ? PerformanceMeasurementDisposition.Cancelled : PerformanceMeasurementDisposition.TimedOut)
                    : finalRound.Interruption is "transport-unavailable" or "catalog-incomplete"
                        ? PerformanceMeasurementDisposition.Unavailable
                    : finalRound.Interruption == "authentication-required" ? PerformanceMeasurementDisposition.AuthRequired
                    : finalRound.Interruption == "duration-ended-with-inflight-requests"
                        ? PerformanceMeasurementDisposition.TimedOut
                        : finalRound.Interruption == "no-requests-observed"
                            ? PerformanceMeasurementDisposition.Unavailable : PerformanceMeasurementDisposition.Blocked;
                result.Score = 0;
                result.Throughput.MeetsPerformanceTargets = false;
                result.Message = $"Load measurement incomplete ({finalRound.Interruption}); completed request evidence was retained.";
                result.Findings.Add(new ValidationFinding
                {
                    RuleId = ValidationFindingRuleIds.PerformanceMeasurementIntegrity,
                    Category = "Performance", Component = ValidationConstants.Methods.ToolsList,
                    Source = ValidationRuleSource.Guideline, Severity = ValidationFindingSeverity.High,
                    ObservedOutcome = finalRound.FrameworkFailure ? ValidationOutcome.Error : ValidationOutcome.Inconclusive,
                    Summary = result.Message,
                    Recommendation = "Resolve the recorded measurement interruption before assessing the target's performance.",
                    Metadata = new() { ["termination"] = finalRound.Interruption }
                });
                if (finalRound.FrameworkFailure)
                    result.CriticalErrors.Add("Local validator failure interrupted catalog measurement; target failures were not inferred from the exception.");
                return result;
            }

            if (metricAssessment.ResponseTimeTargetMet == false)
            {
                result.Findings.Add(new ValidationFinding
                {
                    RuleId = ValidationFindingRuleIds.PerformanceResponseTimeThreshold,
                    Category = "Performance", Component = ValidationConstants.Methods.ToolsList,
                    Source = ValidationRuleSource.Guideline, Severity = ValidationFindingSeverity.High,
                    ObservedOutcome = ValidationOutcome.Failed,
                    Summary = metricAssessment.ResponseTimeBreach!,
                    Recommendation = "Review the measured catalog workload or the operator's latency budget; this is not an MCP protocol requirement.",
                    Metadata = new()
                    {
                        ["requirementLevel"] = nameof(AssuranceRequirementLevel.OperationalObjective),
                        ["metric"] = nameof(LoadTestResult.AverageResponseTimeMs),
                        ["observedMs"] = avgResponseTime.ToString("R", CultureInfo.InvariantCulture),
                        ["thresholdMs"] = config.ResponseTimeThresholdMs.ToString(CultureInfo.InvariantCulture),
                        ["comparison"] = "less-than-or-equal",
                        ["population"] = "recorded-catalog-response-latencies"
                    }
                });
            }

            if (metricAssessment.ResponseTimeTargetMet != false && finalRound.CatalogFailures == 0 &&
                ShouldTreatAsRateLimitedProfile(serverConfig, finalRound.SuccessfulRequests, finalRound.FailedRequests, finalRound.RateLimitedRequests))
            {
                result.Status = TestStatus.Skipped;
                result.Score = ValidationCalibration.AdvisoryPerformanceScore;
                result.Message = $"Load testing remained constrained by transient rate limits or transport capacity after {probeRoundCount} probe round(s); performance assessment skipped to avoid classifying remote controls as instability.";
                result.PerformanceBottlenecks.Add(result.Message);
                Logger.LogInformation("Performance testing skipped after rate limiting was observed for {Profile} profile", serverConfig.Profile);
                return result;
            }

            // Identify bottlenecks
            result.PerformanceBottlenecks.AddRange(metricAssessment.Bottlenecks);

            // Calculate Score using Strategy
            result.Score = _scoringStrategy.CalculateScore(result);
            result.MeasurementDisposition = PerformanceMeasurementEvaluator.HasObservedMetrics(result)
                ? PerformanceMeasurementDisposition.Captured
                : PerformanceMeasurementDisposition.Unavailable;

            ValidationCalibration.ApplyPerformanceOutcomeCalibration(serverConfig, result);
            if (result.Status == TestStatus.Skipped)
            {
                return result;
            }

            result.Status = result.PerformanceBottlenecks.Count == 0 && finalRound.CatalogFailures == 0
                ? TestStatus.Passed : TestStatus.Failed;
            if (config.TestResponseTimes && finalRound.ResponseTimes.Count != finalRound.TotalRequests)
            {
                if (result.Status == TestStatus.Passed) result.Status = TestStatus.Inconclusive;
                result.Score = 0;
                result.Throughput.MeetsPerformanceTargets = false;
                result.Message = "Required latency samples are incomplete; recorded request and throughput measurements remain available.";
            }

            Logger.LogInformation("Load testing completed: {Requests} requests, {RPS:F1} RPS, {AvgTime:F1}ms avg response time",
                result.LoadTesting.TotalRequests, result.LoadTesting.RequestsPerSecond, result.LoadTesting.AverageResponseTimeMs);
            
            return result;
        }, cancellationToken);
    }

    private static bool ShouldTreatAsRateLimitedProfile(
        McpServerConfig serverConfig,
        int successfulRequests,
        int failedRequests,
        int rateLimitedRequests)
    {
        if (rateLimitedRequests == 0)
        {
            return false;
        }

        if (serverConfig.Profile is not (McpServerProfile.Public or McpServerProfile.Authenticated or McpServerProfile.Enterprise))
        {
            return false;
        }

        var totalRequests = successfulRequests + failedRequests;
        if (totalRequests == 0)
        {
            return false;
        }

        if (rateLimitedRequests == totalRequests)
        {
            return true;
        }

        return (double)rateLimitedRequests / totalRequests >= 0.2;
    }

    private async Task<LoadProbeRound> ExecuteLoadProbeRoundAsync(McpServerConfig serverConfig, int concurrentConnections, int requestLimit,
        CancellationToken ct, TimeSpan? requestedDuration = null, Func<CancellationToken, Task<JsonRpcResponse>>? send = null,
        Func<JsonRpcResponse, TestStatus>? assess = null, Func<bool>? deadlineExpired = null)
    {
        var successfulRequests = 0;
        var failedRequests = 0;
        var rateLimitedRequests = 0;
        var transientFailures = 0;
        var catalogFailures = 0;
        var rpcErrors = 0;
        var rpcErrorCodes = new SortedSet<int>();
        var frameworkFailure = false;
        var responseTimes = new List<double>();
        var inFlightRequests = 0;
        var peakInFlightRequests = 0;
        var totalRequests = 0;
        string? interruption = null;

        Logger.LogInformation("Starting load test with at most {Requests} requests, {Connections} concurrent connections", requestLimit, concurrentConnections);

        var started = _timeProvider.GetTimestamp();
        using var durationSource = requestedDuration is { } interval
            ? new CancellationTokenSource(interval, _timeProvider) : null;
        using var requestSource = durationSource != null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, durationSource.Token) : null;
        var requestToken = requestSource?.Token ?? ct;
        var tasks = new List<Task>();

        for (int i = 0; i < concurrentConnections; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                while (true)
                {
                    lock (responseTimes)
                    {
                        if (ct.IsCancellationRequested)
                            interruption = "cancelled-or-timed-out";
                        if (interruption != null) return;
                        if (deadlineExpired?.Invoke() == true)
                        {
                            interruption = "workload-deadline-reached";
                            return;
                        }
                        if (durationSource?.IsCancellationRequested == true ||
                            requestedDuration is { } duration && _timeProvider.GetElapsedTime(started) >= duration)
                            return;
                        if (totalRequests >= requestLimit)
                        {
                            if (requestedDuration.HasValue) interruption = "request-cap-reached";
                            return;
                        }
                        totalRequests++;
                        inFlightRequests++;
                        peakInFlightRequests = Math.Max(peakInFlightRequests, inFlightRequests);
                    }
                    try
                    {
                        var response = send != null ? await send(requestToken) :
                            await _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ToolsList, null, serverConfig.Authentication, requestToken);

                        // Preserve sub-millisecond timing while excluding validator queueing.
                        var elapsed = response.ElapsedMs;
                        var rpcError = response.RawJson?.Length <= ExecutionPolicyDefaults.DefaultMaxResponseBytes &&
                            JsonRpcResponseInspector.TryGetErrorCode(response, out _);
                        var outcome = response.StatusCode > 0 && !response.IsSuccess &&
                            !AuthenticationChallengeInterpreter.Inspect(response).RequiresAuthentication
                            ? TestStatus.Failed
                            : assess != null ? assess(response) : ContentExecutionEvidence.Assess(response, serverConfig.ProtocolVersion, "tools");
                        if (rpcError && outcome != TestStatus.AuthRequired) outcome = TestStatus.Failed;

                        lock (responseTimes)
                        {
                            if (response.ProbeContext?.ResponseClassification == ProbeResponseClassification.PolicyBlocked)
                            {
                                totalRequests--;
                                interruption = "execution-policy-blocked";
                                continue;
                            }
                            if (elapsed is { } timing && double.IsFinite(timing) && timing >= 0)
                                responseTimes.Add(timing);
                            if (outcome == TestStatus.Passed)
                            {
                                successfulRequests++;
                            }
                            else if (outcome == TestStatus.Failed)
                            {
                                failedRequests++;
                                if (rpcError || response.IsSuccess)
                                    catalogFailures++;
                                if (rpcError && JsonRpcResponseInspector.TryGetErrorCode(response, out var errorCode))
                                {
                                    rpcErrors++;
                                    rpcErrorCodes.Add(errorCode);
                                    if (rpcErrorCodes.Count > 16) rpcErrorCodes.Remove(rpcErrorCodes.Max);
                                }
                                if (response.StatusCode == 429)
                                    rateLimitedRequests++;
                                if (response.StatusCode != 429 && ValidationReliability.ShouldRetryRpcResponse(response))
                                    transientFailures++;
                            }
                            else
                                interruption ??= outcome == TestStatus.AuthRequired ? "authentication-required" :
                                    assess != null ? "read-operation-incomplete" : "catalog-incomplete";
                        }
                    }
                    catch (Exception ex) when (ValidationReliability.IsPolicyBlockedException(ex))
                    {
                        lock (responseTimes)
                        {
                            totalRequests--;
                            interruption = "execution-policy-blocked";
                        }
                    }
                    catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
                    {
                        lock (responseTimes)
                        {
                            interruption = ct.IsCancellationRequested
                                ? "cancelled-or-timed-out" : "duration-ended-with-inflight-requests";
                        }
                    }
                    catch (Exception ex) when (ValidationReliability.ShouldRetryException(ex, requestToken))
                    {
                        lock (responseTimes)
                        {
                            transientFailures++;
                            interruption ??= "transport-unavailable";
                        }
                    }
                    catch (Exception exception)
                    {
                        Logger.LogError("Local load measurement failure ({ExceptionType}); response details are not retained.", exception.GetType().Name);
                        lock (responseTimes)
                        {
                            frameworkFailure = true;
                            interruption = "framework-error";
                        }
                    }
                    finally
                    {
                        lock (responseTimes) { inFlightRequests--; }
                    }
                }
            }));
        }

        await Task.WhenAll(tasks);
        responseTimes.Sort();
        return new LoadProbeRound(
            totalRequests,
            successfulRequests,
            failedRequests,
            rateLimitedRequests,
            transientFailures,
            responseTimes,
            peakInFlightRequests,
            _timeProvider.GetElapsedTime(started),
            frameworkFailure ? "framework-error" : interruption ?? (totalRequests == 0 ? "no-requests-observed" : null),
            catalogFailures, rpcErrors, rpcErrorCodes.ToArray(), frameworkFailure);
    }

    private sealed record LoadProbeRound(
        int TotalRequests,
        int SuccessfulRequests,
        int FailedRequests,
        int RateLimitedRequests,
        int TransientFailures,
        List<double> ResponseTimes,
        int PeakInFlightRequests,
        TimeSpan Duration,
        string? Interruption,
        int CatalogFailures,
        int RpcErrors,
        IReadOnlyList<int> RpcErrorCodes,
        bool FrameworkFailure);

    /// <summary>
    /// Measures response time performance for various operations.
    /// </summary>
    public async Task<PerformanceTestResult> BenchmarkResponseTimesAsync(McpServerConfig serverConfig, IEnumerable<string> operations, CancellationToken cancellationToken = default)
    {
        return await ExecuteValidationAsync<PerformanceTestResult>(serverConfig, "Response Time Benchmarking", async (result, ct) =>
        {
            var operationBenchmarks = new Dictionary<string, OperationBenchmark>();
            var failedOperations = 0;

            foreach (var operation in operations)
            {
                var responseTimes = new List<double>();
                var failureCount = 0;

                for (int i = 0; i < 10; i++)
                {
                    try
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var response = await _httpClient.CallAsync(serverConfig.Endpoint!, operation, null, serverConfig.Authentication, ct);
                        sw.Stop();

                        responseTimes.Add(sw.Elapsed.TotalMilliseconds);
                        if (!response.IsSuccess) failureCount++;
                    }
                    catch
                    {
                        failureCount++;
                    }
                }

                operationBenchmarks[operation] = new OperationBenchmark
                {
                    OperationName = operation,
                    AverageResponseTimeMs = responseTimes.Count > 0 ? responseTimes.Average() : 0,
                    MinResponseTimeMs = responseTimes.Count > 0 ? responseTimes.Min() : 0,
                    MaxResponseTimeMs = responseTimes.Count > 0 ? responseTimes.Max() : 0
                };

                failedOperations += failureCount;
            }

            result.ResponseTimes = new ResponseTimeBenchmark { OperationBenchmarks = operationBenchmarks.Values.ToList() };
            result.Status = failedOperations == 0 ? TestStatus.Passed : TestStatus.Failed;

            return result;
        }, cancellationToken);
    }

    /// <summary>
    /// Tests server behavior under resource exhaustion conditions.
    /// </summary>
    public async Task<PerformanceTestResult> TestResourceExhaustionAsync(McpServerConfig serverConfig, IEnumerable<string> resourceTypes, CancellationToken cancellationToken = default)
    {
        return await ExecuteValidationAsync<PerformanceTestResult>(serverConfig, "Resource Exhaustion", async (result, ct) =>
        {
            var transportEvents = result.PerformanceBottlenecks;
            var observedFailedResponses = 0;

            foreach (var resourceType in resourceTypes)
            {
                var tasks = new List<Task<JsonRpcResponse>>();
                var errors = new List<Exception>();
                try
                {
                    for (var requestIndex = 0; requestIndex < 50; requestIndex++)
                    {
                        ct.ThrowIfCancellationRequested();
                        tasks.Add(_httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ToolsList, null, serverConfig.Authentication, ct)
                            ?? throw new InvalidOperationException("Resource-probe dispatch returned no operation."));
                    }
                }
                catch (Exception exception) { errors.Add(exception); }
                try { await Task.WhenAll(tasks); }
                catch { }

                var responses = tasks.Where(task => task.IsCompletedSuccessfully).Select(task => task.Result).ToArray();
                errors.AddRange(tasks.Where(task => task.IsFaulted).SelectMany(task => task.Exception!.Flatten().InnerExceptions));
                if (tasks.Any(task => task.IsCanceled)) errors.Add(new OperationCanceledException());
                var failedResponses = responses.Count(response => response != null && !response.IsSuccess && response.StatusCode > 0 &&
                    !ValidationReliability.IsRetryableHttpStatusCode(response.StatusCode) &&
                    !AuthenticationChallengeInterpreter.Inspect(response).RequiresAuthentication &&
                    response.ProbeContext?.ResponseClassification != ProbeResponseClassification.PolicyBlocked &&
                    !JsonRpcResponseInspector.IsMethodNotFound(response));
                observedFailedResponses += failedResponses;
                if (failedResponses > 0)
                    transportEvents.Add($"Transport probe for {resourceType} returned {failedResponses}/{tasks.Count} failed responses; resource exhaustion was not established.");
                if (cancellationToken.IsCancellationRequested)
                {
                    result.MeasurementDisposition = PerformanceMeasurementDisposition.Cancelled;
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (errors.Any(ValidationReliability.IsPolicyBlockedException) ||
                    responses.Any(response => response?.ProbeContext?.ResponseClassification == ProbeResponseClassification.PolicyBlocked))
                {
                    result.Status = TestStatus.Inconclusive;
                    result.MeasurementDisposition = PerformanceMeasurementDisposition.Blocked;
                    result.Message = "Resource probe was blocked by local execution policy.";
                    return result;
                }
                if (responses.Any(response => AuthenticationChallengeInterpreter.Inspect(response).RequiresAuthentication))
                {
                    result.Status = TestStatus.AuthRequired;
                    result.MeasurementDisposition = PerformanceMeasurementDisposition.AuthRequired;
                    result.Message = "Resource probe requires authentication; resource telemetry remains unavailable.";
                    return result;
                }
                if (errors.Any(exception => exception is not (TimeoutException or OperationCanceledException or HttpRequestException or IOException or NotSupportedException)))
                {
                    result.Status = TestStatus.Error;
                    result.MeasurementDisposition = PerformanceMeasurementDisposition.Unavailable;
                    result.Message = "Resource probe encountered a local framework error; completed transport evidence was retained.";
                    return result;
                }
                if (errors.Count > 0 || responses.Any(response => response == null || response.StatusCode <= 0 ||
                    ValidationReliability.IsRetryableHttpStatusCode(response.StatusCode) || JsonRpcResponseInspector.IsMethodNotFound(response)))
                {
                    result.Status = observedFailedResponses > 0 ? TestStatus.Failed : TestStatus.Inconclusive;
                    result.MeasurementDisposition = observedFailedResponses == 0 && errors.Any(exception => exception is TimeoutException or OperationCanceledException)
                        ? PerformanceMeasurementDisposition.TimedOut : PerformanceMeasurementDisposition.Unavailable;
                    result.Message = "Resource probe had incomplete transport evidence; completed outcomes were retained without resource-exhaustion claims.";
                    return result;
                }
            }

            result.ResourceUsage = new ResourceUsageMetrics();
            result.MeasurementDisposition = PerformanceMeasurementDisposition.Unavailable;
            result.Message = "Transport outcomes were observed; target CPU, memory and resource-limit telemetry was not measured.";
            result.Status = transportEvents.Count == 0 ? TestStatus.Inconclusive : TestStatus.Failed;
            return result;
        }, cancellationToken);
    }
}
