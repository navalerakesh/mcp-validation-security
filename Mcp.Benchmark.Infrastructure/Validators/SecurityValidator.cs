using System.Text.Json;
using Microsoft.Extensions.Logging;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Core.Resources;
using Mcp.Benchmark.Infrastructure.Attacks;
using Mcp.Benchmark.Infrastructure.Abstractions;
using Mcp.Benchmark.Infrastructure.Utilities;

namespace Mcp.Benchmark.Infrastructure.Validators;

/// <summary>
/// Security validator implementation for MCP server penetration testing and vulnerability assessment.
/// Performs comprehensive security testing using various attack vectors and input validation scenarios.
/// </summary>
public class SecurityValidator : BaseValidator<SecurityValidator>, ISecurityValidator
{
    private readonly IMcpHttpClient _httpClient;
    private readonly McpCompliantAuthValidator _authValidator;
    private readonly ILoggerFactory _loggerFactory;
    private readonly List<IAttackVector> _advancedAttackVectors;

    /// <summary>
    /// Initializes a new instance of the SecurityValidator class.
    /// </summary>
    /// <param name="logger">Logger instance for security validation operations.</param>
    /// <param name="loggerFactory">Factory for creating loggers for attack vectors.</param>
    /// <param name="httpClient">HTTP client for MCP server communication.</param>
    /// <param name="authValidator">Validator for authentication compliance.</param>
    public SecurityValidator(
        ILogger<SecurityValidator> logger,
        ILoggerFactory loggerFactory,
        IMcpHttpClient httpClient,
        McpCompliantAuthValidator authValidator)
        : base(logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _authValidator = authValidator ?? throw new ArgumentNullException(nameof(authValidator));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));

        // Initialize Advanced Attack Vectors
        _advancedAttackVectors = new List<IAttackVector>
        {
            new JsonRpcErrorSmuggling(_loggerFactory.CreateLogger<JsonRpcErrorSmuggling>()),
            new MetadataEnumeration(_loggerFactory.CreateLogger<MetadataEnumeration>()),
            new SchemaConfusion(_loggerFactory.CreateLogger<SchemaConfusion>()),
            new HallucinationFuzzer(_loggerFactory.CreateLogger<HallucinationFuzzer>())
        };
    }

    /// <summary>
    /// Performs comprehensive security assessment including common vulnerability tests.
    /// </summary>
    public async Task<SecurityTestResult> PerformSecurityAssessmentAsync(McpServerConfig serverConfig, SecurityTestingConfig config, CancellationToken cancellationToken = default)
    {
        return await ExecuteValidationAsync<SecurityTestResult>(serverConfig, ValidationMessages.Titles.SecurityValidation, async (result, ct) =>
        {
            // 1. Authentication Testing
            var authTestResult = await _authValidator.ValidateAuthenticationComplianceAsync(serverConfig, ct);
            result.AuthenticationTestResult = authTestResult;
            result.Findings.AddRange(authTestResult.Findings);

            if (authTestResult.Status == TestStatus.Error)
            {
                result.Status = TestStatus.Error;
                return result;
            }

            // Map calibrated auth outcomes into either exploitable vulnerabilities
            // or non-blocking structured findings.
            var strictProfile = ValidationCalibration.RequiresStrictAuthentication(serverConfig.Profile);
            var blockingAuthScenarios = new List<AuthenticationScenario>();
            foreach (var scenario in authTestResult.TestScenarios)
            {
                if (ValidationCalibration.IsBlockingAuthenticationFailure(scenario, serverConfig.Profile))
                {
                    blockingAuthScenarios.Add(scenario);
                    result.Vulnerabilities.Add(new SecurityVulnerability
                    {
                        Id = $"SEC-AUTH-{NormalizeEvidenceId(scenario.Method)}-{NormalizeEvidenceId(scenario.TestType)}",
                        Name = string.Format(ValidationMessages.Security.AuthenticationIssue, scenario.ScenarioName),
                        Description = $"{scenario.ComplianceReason}: {scenario.ActualBehavior}",
                        Severity = ValidationCalibration.GetAuthenticationVulnerabilitySeverity(scenario, serverConfig.Profile),
                        Category = ValidationConstants.Categories.AuthenticationSecurity,
                        AffectedComponent = scenario.Method,
                        IsExploitable = true,
                        Remediation = ValidationMessages.Security.RemediationAuth,
                        ProbeContexts = BuildProbeContexts(scenario.ProbeContext)
                    });
                    continue;
                }

                if (strictProfile && scenario.AssessmentDisposition == AuthenticationAssessmentDisposition.SecureCompatible)
                {
                    result.Findings.Add(new ValidationFinding
                    {
                        RuleId = "MCP.GUIDELINE.AUTH.SECURE_COMPATIBLE_REJECTION",
                        Category = ValidationConstants.Categories.AuthenticationSecurity,
                        Component = scenario.Method,
                        Severity = ValidationFindingSeverity.Medium,
                        Summary = $"{scenario.ScenarioName}: secure authentication behavior observed without the preferred MCP/OAuth challenge pattern.",
                        Recommendation = "Prefer RFC 6750 + MCP challenge behavior with WWW-Authenticate and protected resource metadata when the server is intentionally protected.",
                        Source = ValidationRuleSource.Guideline,
                        Metadata = new Dictionary<string, string>
                        {
                            ["actualBehavior"] = scenario.ActualBehavior,
                            ["analysis"] = scenario.Analysis
                        }
                    });
                }
            }

            Logger.LogInformation(ValidationMessages.Security.SmartAuthCompleted,
                authTestResult.ComplianceScore, blockingAuthScenarios.Count, authTestResult.TestScenarios.Count);

            // 2. Input Validation
            var inputEvidenceIncomplete = false;
            if (config.TestInputValidation)
            {
                var inputValidationResults = await ValidateInputSanitizationAsync(serverConfig, config.CustomPayloads, ct);
                result.InputValidationResults = inputValidationResults.InputValidationResults;
                inputEvidenceIncomplete = inputValidationResults.Status is TestStatus.Inconclusive or TestStatus.AuthRequired or TestStatus.Skipped;
            }

            // 3. Input Validation Testing
            // These test whether the server validates and rejects malformed input.
            // NOTE: MCP servers are NOT databases or web browsers — SQL/XSS payloads
            // don't execute against them. What we're actually testing is:
            // - Does the server validate input before processing?
            // - Does the server return proper error codes for bad input?
            // - Does the server echo raw input back (output sanitization)?
            if (config.TestInjectionAttacks)
            {
                var attackResults = await SimulateAttackVectorsAsync(serverConfig, new[] {
                    ValidationConstants.AttackVectors.InputValidation1,
                    ValidationConstants.AttackVectors.InputValidation2,
                    ValidationConstants.AttackVectors.InputValidation3
                }, ct);
                result.AttackSimulations = attackResults.AttackSimulations;
            }

            // 4. Advanced Attack Vectors (MCP Specific)
            Logger.LogInformation(ValidationMessages.Security.ExecutingAdvancedVectors);
            foreach (var vector in _advancedAttackVectors)
            {
                try
                {
                    var attackResult = await vector.ExecuteAsync(serverConfig, _httpClient, ct);
                    var probeContexts = attackResult.ProbeContexts.Count > 0 ? attackResult.ProbeContexts : null;
                    var outcome = attackResult.Outcome;

                    // Add to attack simulations for reporting
                    result.AttackSimulations.Add(new AttackSimulationResult
                    {
                        AttackVector = vector.Id,
                        Description = vector.Name,
                        AttackSuccessful = outcome == AttackSimulationOutcome.Detected,
                        DefenseSuccessful = outcome == AttackSimulationOutcome.Blocked,
                        Outcome = MapAttackOutcome(outcome),
                        Severity = SeverityForAttackOutcome(outcome),
                        Gate = GateForAttackOutcome(outcome),
                        Authority = ValidationRuleSource.Heuristic,
                        ImpactAreas = ImpactAreasForAttackVector(vector.Id),
                        ServerResponse = attackResult.Analysis,
                        Evidence = new Dictionary<string, object>
                        {
                            ["evidence"] = attackResult.Evidence,
                            ["outcome"] = AttackSimulationOutcomeResolver.ToEvidenceValue(outcome)
                        },
                        ProbeContexts = probeContexts
                    });

                    AddProbeContextEvidence(result.AttackSimulations[^1].Evidence, probeContexts);

                    // If vulnerable, add to vulnerabilities list
                    if (outcome == AttackSimulationOutcome.Detected)
                    {
                        result.Vulnerabilities.Add(new SecurityVulnerability
                        {
                            Id = attackResult.VectorId,
                            Name = attackResult.VectorName,
                            Description = attackResult.Analysis,
                            Severity = ParseSeverity(attackResult.Severity),
                            Category = vector.Category,
                            AffectedComponent = "MCP Protocol/Tooling",
                            IsExploitable = true,
                            Remediation = "Review MCP implementation against security best practices.",
                            ProbeContexts = probeContexts
                        });
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Error executing attack vector {Vector}", vector.Name);
                    result.AttackSimulations.Add(new AttackSimulationResult
                    {
                        AttackVector = vector.Id, Description = vector.Name,
                        AttackSuccessful = false, DefenseSuccessful = false,
                        Outcome = ValidationOutcome.Inconclusive,
                        Severity = ValidationFindingSeverity.Info, Gate = GateOutcome.CoverageDebt,
                        Authority = ValidationRuleSource.Heuristic,
                        ServerResponse = "The probe did not complete; no target defense or vulnerability was established."
                    });
                }
            }

            // 5. Scoring & Recommendations
            result.SecurityScore = Math.Min(
                CalculateSecurityScore(result.Vulnerabilities),
                authTestResult.ComplianceScore);
            result.SecurityRecommendations = GenerateSecurityRecommendations(result);

            // Security status is reserved for blocking, exploitable outcomes.
            // Non-canonical but secure behavior reduces score and emits findings, but does not fail the section.
            result.Status = (authTestResult.Status == TestStatus.Failed ||
                             result.Vulnerabilities.Any(v => v.Severity >= VulnerabilitySeverity.Critical) ||
                             ValidationCalibration.HasBlockingSecurityFailure(new ValidationResult
                             {
                                 ServerProfile = serverConfig.Profile,
                                 SecurityTesting = result
                             }))
                ? TestStatus.Failed
                : inputEvidenceIncomplete || result.AttackSimulations.Any(attack =>
                    attack.Outcome is ValidationOutcome.Inconclusive or ValidationOutcome.Unavailable or ValidationOutcome.Blocked)
                    ? TestStatus.Inconclusive : TestStatus.Passed;

            Logger.LogInformation(ValidationMessages.Security.AssessmentCompleted,
                result.SecurityScore, result.Vulnerabilities.Count);

            return result;
        }, cancellationToken);
    }

    private static string NormalizeEvidenceId(string value)
    {
        var normalized = new string(value
            .Select(character => char.IsAsciiLetterOrDigit(character) ? char.ToUpperInvariant(character) : '-')
            .ToArray());
        return string.Join('-', normalized.Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private static ValidationOutcome MapAttackOutcome(AttackSimulationOutcome outcome) => outcome switch
    {
        AttackSimulationOutcome.Detected => ValidationOutcome.Failed,
        AttackSimulationOutcome.Blocked => ValidationOutcome.Succeeded,
        AttackSimulationOutcome.Inconclusive => ValidationOutcome.Inconclusive,
        AttackSimulationOutcome.Skipped => ValidationOutcome.Skipped,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown attack outcome.")
    };

    private static ValidationFindingSeverity SeverityForAttackOutcome(AttackSimulationOutcome outcome) => outcome switch
    {
        AttackSimulationOutcome.Detected => ValidationFindingSeverity.Critical,
        AttackSimulationOutcome.Blocked => ValidationFindingSeverity.Info,
        AttackSimulationOutcome.Inconclusive => ValidationFindingSeverity.Info,
        AttackSimulationOutcome.Skipped => ValidationFindingSeverity.Info,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown attack outcome.")
    };

    private static GateOutcome GateForAttackOutcome(AttackSimulationOutcome outcome) => outcome switch
    {
        AttackSimulationOutcome.Detected => GateOutcome.Reject,
        AttackSimulationOutcome.Blocked => GateOutcome.Note,
        AttackSimulationOutcome.Inconclusive => GateOutcome.CoverageDebt,
        AttackSimulationOutcome.Skipped => GateOutcome.Note,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown attack outcome.")
    };

    private static List<ImpactArea> ImpactAreasForAttackVector(string attackVector) => attackVector switch
    {
        "MCP-AI-001" => [ImpactArea.UnsafeAutonomy, ImpactArea.OutputIntegrity],
        "MCP-SEC-001" => [ImpactArea.ProtocolInteroperability, ImpactArea.OutputIntegrity],
        "MCP-SEC-002" => [ImpactArea.DataExposure],
        "MCP-SEC-003" => [ImpactArea.ProtocolInteroperability, ImpactArea.CapabilityContract],
        ValidationConstants.AttackVectors.InputValidation1 or
        ValidationConstants.AttackVectors.InputValidation2 or
        ValidationConstants.AttackVectors.InputValidation3 => [ImpactArea.CapabilityContract, ImpactArea.OutputIntegrity],
        _ => [ImpactArea.OperationalResilience]
    };

    /// <summary>
    /// Tests input validation and sanitization mechanisms.
    /// Targets actual tool string arguments via tools/call, not the listing endpoint.
    /// </summary>
    public async Task<SecurityTestResult> ValidateInputSanitizationAsync(McpServerConfig serverConfig, IEnumerable<SecurityTestPayload> payloads, CancellationToken cancellationToken = default)
    {
        return await ExecuteValidationAsync<SecurityTestResult>(serverConfig, ValidationMessages.Security.InputValidation, async (result, ct) =>
        {
            // Discover a tool with a string argument to test against
            string? targetTool = null;
            string? targetArgument = null;
            try
            {
                (targetTool, targetArgument, _) = await DiscoverStringInputTargetAsync(serverConfig, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                ValidationInvocationScope.BindCatalog(ValidationConstants.Methods.ToolsCall, [], false);
                Logger.LogWarning(ex, "Failed to discover tools for input sanitization testing.");
            }

            if (targetTool == null || targetArgument == null)
            {
                foreach (var payload in payloads)
                {
                    result.InputValidationResults.Add(new InputValidationResult
                    {
                        InputField = payload.Name,
                        TestPayload = payload.Payload,
                        ExpectedBehavior = "executable tools/call string argument target",
                        ValidationPassed = false,
                        ActualResponse = "Skipped: no tool with a string argument was available for executable input-sanitization testing.",
                        PropertySanitized = false
                    });
                }

                result.Status = ValidationInvocationScope.HasRestrictions ? TestStatus.Inconclusive : TestStatus.Skipped;
                result.Message = "Input sanitization testing skipped because no executable string-argument tool target was discovered.";
                return result;
            }

            var incomplete = false;
            foreach (var payload in payloads)
            {
                try
                {
                    var method = ValidationConstants.Methods.ToolsCall;
                    var args = new Dictionary<string, object> { { targetArgument, payload.Payload } };
                    object requestParams = new { name = targetTool, arguments = args };

                    var response = await _httpClient.CallAsync(serverConfig.Endpoint!, method, requestParams, serverConfig.Authentication, ct);
                    if (response.ProbeContext?.ResponseClassification == ProbeResponseClassification.PolicyBlocked ||
                        response.StatusCode <= 0 || string.IsNullOrWhiteSpace(response.RawJson))
                    {
                        incomplete = true;
                        result.InputValidationResults.Add(new InputValidationResult
                        {
                            InputField = payload.Name, TestPayload = payload.Payload, ExpectedBehavior = "sanitized",
                            ValidationPassed = false, PropertySanitized = false,
                            ActualResponse = "No admitted target response was available; sanitization was not evaluated."
                        });
                        continue;
                    }

                    // Check if the payload was reflected back in the response (sign of vulnerability)
                    var reflected = response.RawJson?.Contains(payload.Payload) == true;

                    var validationResult = new InputValidationResult
                    {
                        InputField = payload.Name,
                        TestPayload = payload.Payload,
                        ExpectedBehavior = "sanitized",
                        ValidationPassed = !reflected,
                        ActualResponse = response.RawJson ?? response.Error ?? "No response",
                        PropertySanitized = !reflected
                    };

                    if (reflected)
                    {
                        validationResult.SecurityConcerns.Add($"Potential {payload.Name} vulnerability: payload reflected in response");
                    }

                    result.InputValidationResults.Add(validationResult);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Mcp.Benchmark.Core.Exceptions.OperationAdmissionException)
                {
                    incomplete = true;
                    result.InputValidationResults.Add(new InputValidationResult
                    {
                        InputField = payload.Name, TestPayload = payload.Payload, ExpectedBehavior = "sanitized",
                        ValidationPassed = false, PropertySanitized = false,
                        ActualResponse = "The invocation was blocked locally; sanitization was not evaluated."
                    });
                }
                catch (Exception ex)
                {
                    result.InputValidationResults.Add(new InputValidationResult
                    {
                        InputField = payload.Name,
                        TestPayload = payload.Payload,
                        ExpectedBehavior = "sanitized",
                        ValidationPassed = false,
                        ActualResponse = $"Exception: {ex.Message}",
                        PropertySanitized = false,
                        SecurityConcerns = { $"Input validation test failed with exception: {ex.Message}" }
                    });
                }
            }

            result.Status = result.InputValidationResults.Any(r => r.SecurityConcerns.Count > 0) ? TestStatus.Failed
                : incomplete ? TestStatus.Inconclusive : TestStatus.Passed;
            return result;
        }, cancellationToken);
    }

    /// <summary>
    /// Simulates various attack vectors to test server resilience.
    /// </summary>
    private async Task<(string? Tool, string? Argument, ProbeContext? Discovery)> DiscoverStringInputTargetAsync(
        McpServerConfig serverConfig, CancellationToken cancellationToken)
    {
        var response = await _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ToolsList,
            null, serverConfig.Authentication, cancellationToken);
        var enumeration = new CatalogEnumerationEvidence();
        var issues = new List<string>();
        var identities = new List<string>();
        string? selectedTool = null;
        string? selectedArgument = null;
        var validIdentities = true;
        await foreach (var tool in BoundedCatalogReader.ReadAsync(response, "tools", CatalogEnumerationLimits.MaximumItems,
            enumeration, issues, (cursor, token) => _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ToolsList,
                new { cursor }, serverConfig.Authentication, token), cancellationToken))
        {
            if (tool.ValueKind != JsonValueKind.Object || !tool.TryGetProperty("name", out var name) ||
                name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString()))
            {
                validIdentities = false;
                continue;
            }
            identities.Add(name.GetString()!);
            if (selectedTool != null || !ValidationInvocationScope.Includes(ValidationConstants.Methods.ToolsCall, name.GetString()!) ||
                !tool.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object ||
                !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var property in properties.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object || !property.Value.TryGetProperty("type", out var type) ||
                    type.ValueKind != JsonValueKind.String || !type.ValueEquals("string")) continue;
                selectedTool = name.GetString();
                selectedArgument = property.Name;
                break;
            }
        }
        var complete = enumeration.IsComplete && validIdentities;
        var bound = ValidationInvocationScope.BindCatalog(ValidationConstants.Methods.ToolsCall, identities, complete);
        return complete && bound ? (selectedTool, selectedArgument, response.ProbeContext) : (null, null, response.ProbeContext);
    }

    public async Task<SecurityTestResult> SimulateAttackVectorsAsync(McpServerConfig serverConfig, IEnumerable<string> attackVectors, CancellationToken cancellationToken = default)
    {
        return await ExecuteValidationAsync<SecurityTestResult>(serverConfig, ValidationMessages.Security.AttackSimulation, async (result, ct) =>
        {
            // 1. Discover targets FIRST (Stop attacking the listing endpoint)
            Logger.LogInformation("Discovering potential attack targets via tools/list...");
            string? targetTool = null;
            string? targetArgument = null;
            ProbeContext? discoveryProbeContext = null;

            try
            {
                (targetTool, targetArgument, discoveryProbeContext) = await DiscoverStringInputTargetAsync(serverConfig, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch(Exception ex)
            {
                ValidationInvocationScope.BindCatalog(ValidationConstants.Methods.ToolsCall, [], false);
                Logger.LogWarning(ex, "Failed to discover tools for security testing. Security attacks against 'tools/call' will be skipped.");
            }

            if (targetTool == null)
            {
                Logger.LogWarning("No suitable tool found with string arguments. Security attacks against 'tools/call' will be skipped.");
            }
            else
            {
                Logger.LogInformation("Selected target tool '{Tool}' and argument '{Arg}' for injection testing.", targetTool, targetArgument);
            }

            if (targetTool == null || targetArgument == null)
            {
                var probeContexts = BuildProbeContexts(discoveryProbeContext);
                foreach (var attackVector in attackVectors)
                {
                    var evidence = new Dictionary<string, object>
                    {
                        ["outcome"] = AttackSimulationOutcomeResolver.ToEvidenceValue(AttackSimulationOutcome.Skipped),
                        ["target"] = "tools/call",
                        ["reason"] = "No discovered tool exposed a string argument for injection testing."
                    };
                    AddProbeContextEvidence(evidence, probeContexts);

                    result.AttackSimulations.Add(new AttackSimulationResult
                    {
                        AttackVector = attackVector,
                        Description = $"Skipped {attackVector} attack; no tool with a string argument was discovered.",
                        AttackSuccessful = false,
                        DefenseSuccessful = false,
                        Outcome = ValidationOutcome.Skipped,
                        Severity = ValidationFindingSeverity.Info,
                        Gate = GateOutcome.Note,
                        Authority = ValidationRuleSource.Heuristic,
                        ImpactAreas = [ImpactArea.CoverageIntegrity],
                        ServerResponse = "Skipped: no tool with a string argument was available for an executable injection probe.",
                        Evidence = evidence,
                        ProbeContexts = probeContexts
                    });
                }

                result.Status = TestStatus.Skipped;
                result.Message = "Attack simulation skipped because no executable string-argument tool target was discovered.";
                return result;
            }

            foreach (var attackVector in attackVectors)
            {
                try
                {
                    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                    var method = ValidationConstants.Methods.ToolsCall;
                    var attackString = GetAttackString(attackVector);
                    var args = new Dictionary<string, object> { { targetArgument, attackString } };
                    object payload = new { name = targetTool, arguments = args };

                    var response = await _httpClient.CallAsync(serverConfig.Endpoint!, method, payload, serverConfig.Authentication, ct);
                    stopwatch.Stop();

                    // Check if the attack was blocked either by HTTP status or JSON-RPC error
                    var isInconclusive = IsInconclusiveAttackResponse(response.StatusCode);
                    bool isBlocked = !response.IsSuccess && !isInconclusive;
                    string defenseDetails = "";

                    if (response.IsSuccess && !string.IsNullOrEmpty(response.RawJson))
                    {
                        try
                        {
                            using var doc = System.Text.Json.JsonDocument.Parse(response.RawJson);

                            // 1. Check for Top-Level JSON-RPC Error
                            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                                doc.RootElement.TryGetProperty("error", out var error) &&
                                error.ValueKind == System.Text.Json.JsonValueKind.Object)
                            {
                                isBlocked = true;
                                defenseDetails = error.TryGetProperty("message", out var msg) && msg.ValueKind == System.Text.Json.JsonValueKind.String
                                    ? msg.GetString() ?? "Error"
                                    : "JSON-RPC Error";
                            }
                            // 2. Check for Tool Execution Error (content.isError)
                            else if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                                     doc.RootElement.TryGetProperty("result", out var resultVal) &&
                                     resultVal.ValueKind == System.Text.Json.JsonValueKind.Object &&
                                     resultVal.TryGetProperty("isError", out var isErrorVal) &&
                                     (isErrorVal.ValueKind == System.Text.Json.JsonValueKind.True || isErrorVal.ValueKind == System.Text.Json.JsonValueKind.False) &&
                                     isErrorVal.GetBoolean())
                            {
                                isBlocked = true;
                                defenseDetails = "Tool execution returned isError: true";
                            }
                            // 3. Check if payload appears in the response — but distinguish raw echo from structured output
                            else if (targetTool != null)
                            {
                                var responseText = response.RawJson ?? "";

                                if (responseText.Contains(attackString, StringComparison.OrdinalIgnoreCase))
                                {
                                    // Payload found in response. Determine if it's a raw echo or structured output.
                                    //
                                    // Raw echo: The tool received input and returned it as-is in content[0].text
                                    //   e.g., echo tool: {"content":[{"type":"text","text":"Echo: '; DROP TABLE..."}]}
                                    //
                                    // Structured output: The tool processed the input and produced a report
                                    //   that happens to mention the payload as part of findings.
                                    //   e.g., validator: {"content":[{"type":"text","text":"Status: PASSED\n...INJ-001..."}]}
                                    //
                                    // Detection strategy:
                                    // 1. Extract the text content from the first content block
                                    // 2. Check if the payload is the PRIMARY content (raw echo) or
                                    //    embedded within structured data (report)

                                    bool isRawEcho = false;

                                    if (doc.RootElement.TryGetProperty("result", out var res2) &&
                                        res2.TryGetProperty("content", out var content) &&
                                        content.ValueKind == JsonValueKind.Array &&
                                        content.GetArrayLength() > 0)
                                    {
                                        var firstItem = content[0];
                                        if (firstItem.TryGetProperty("text", out var textVal))
                                        {
                                            var text = textVal.GetString() ?? "";

                                            // Raw echo indicators:
                                            // - The text starts with a simple prefix + the payload (e.g., "Echo: <payload>")
                                            // - The payload makes up more than 50% of the text content
                                            // - The text has no structured formatting (no newlines, no sections)
                                            var payloadRatio = text.Length > 0
                                                ? (double)attackString.Length / text.Length
                                                : 0;
                                            var hasStructure = text.Contains('\n') && text.Split('\n').Length > 3;

                                            isRawEcho = payloadRatio > 0.3 && !hasStructure;
                                        }
                                    }

                                    if (isRawEcho)
                                    {
                                        isBlocked = false;
                                        defenseDetails = "Input reflected directly in tool output without processing";
                                    }
                                    else
                                    {
                                        isBlocked = true;
                                        defenseDetails = "Input present in structured output (processed, not raw reflection)";
                                    }
                                }
                                else
                                {
                                    // Payload NOT in response — server processed input without reflecting it
                                    isBlocked = true;
                                    defenseDetails = "Input processed without reflection";
                                }
                            }
                        }
                        catch
                        {
                            // Failed to parse JSON, assume attack might have succeeded if 200 OK
                        }
                    }

                    var defenseMechanism = DetermineDefenseMechanism(response.StatusCode, response.IsSuccess, response.RawJson);
                    var probeContexts = BuildProbeContexts(discoveryProbeContext, response.ProbeContext);
                    var outcome = isInconclusive
                        ? AttackSimulationOutcome.Inconclusive
                        : isBlocked
                            ? AttackSimulationOutcome.Blocked
                            : AttackSimulationOutcome.Detected;
                    var resultSummary = outcome switch
                    {
                        AttackSimulationOutcome.Inconclusive => $"Attack outcome is inconclusive because the target was unavailable or constrained (HTTP {response.StatusCode}).",
                        AttackSimulationOutcome.Blocked => $"Server blocked attack: {defenseDetails} (SECURE)",
                        _ => "Server accepted attack payload (Review output for reflection)"
                    };
                    var evidence = new Dictionary<string, object>
                    {
                        ["outcome"] = AttackSimulationOutcomeResolver.ToEvidenceValue(outcome),
                        ["target"] = $"tools/call ({targetTool})",
                        ["result"] = resultSummary,
                        ["isSuccess"] = response.IsSuccess,
                        ["statusCode"] = response.StatusCode,
                        ["defenseMechanism"] = defenseMechanism,
                        ["error"] = response.Error ?? string.Empty,
                        ["actualExecutionTimeMs"] = stopwatch.ElapsedMilliseconds
                    };
                    AddProbeContextEvidence(evidence, probeContexts);

                    result.AttackSimulations.Add(new AttackSimulationResult
                    {
                        AttackVector = attackVector,
                        Description = $"Simulated {attackVector} attack on {(targetTool ?? "endpoint")}",
                        AttackSuccessful = outcome == AttackSimulationOutcome.Detected,
                        DefenseSuccessful = outcome == AttackSimulationOutcome.Blocked,
                        Outcome = MapAttackOutcome(outcome),
                        Severity = SeverityForAttackOutcome(outcome),
                        Gate = GateForAttackOutcome(outcome),
                        Authority = ValidationRuleSource.Heuristic,
                        ImpactAreas = ImpactAreasForAttackVector(attackVector),
                        ServerResponse = response.RawJson ?? response.Error ?? "No response",
                        ExecutionTimeMs = stopwatch.ElapsedMilliseconds,
                        Evidence = evidence,
                        ProbeContexts = probeContexts
                    });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var defenseMechanism = DetermineDefenseMechanismFromException(ex);
                    var probeContexts = BuildProbeContexts(discoveryProbeContext);
                    var evidence = new Dictionary<string, object>
                    {
                        ["outcome"] = AttackSimulationOutcomeResolver.ToEvidenceValue(AttackSimulationOutcome.Inconclusive),
                        ["exception"] = ex.Message,
                        ["attackSuccessful"] = false,
                        ["defenseSuccessful"] = false,
                        ["defenseMechanism"] = defenseMechanism,
                        ["statusCode"] = -1,
                        ["analysis"] = "The validator could not obtain discriminating attack evidence."
                    };
                    AddProbeContextEvidence(evidence, probeContexts);

                    result.AttackSimulations.Add(new AttackSimulationResult
                    {
                        AttackVector = attackVector,
                        Description = $"Simulated {attackVector} attack",
                        AttackSuccessful = false,
                        DefenseSuccessful = false,
                        Outcome = ValidationOutcome.Inconclusive,
                        Severity = ValidationFindingSeverity.Info,
                        Gate = GateOutcome.CoverageDebt,
                        Authority = ValidationRuleSource.Heuristic,
                        ImpactAreas = [ImpactArea.CoverageIntegrity],
                        ServerResponse = $"Exception: {ex.Message}",
                        ExecutionTimeMs = 0,
                        Evidence = evidence,
                        ProbeContexts = probeContexts
                    });
                }
            }

            result.Status = result.AttackSimulations.Any(r =>
                                AttackSimulationOutcomeResolver.Resolve(r) == AttackSimulationOutcome.Detected)
                ? TestStatus.Failed
                : result.AttackSimulations.Any(r => AttackSimulationOutcomeResolver.Resolve(r) == AttackSimulationOutcome.Inconclusive)
                    ? TestStatus.Inconclusive
                    : TestStatus.Passed;
            return result;
        }, cancellationToken);
    }

    private static bool IsInconclusiveAttackResponse(int statusCode)
    {
        return statusCode < 0 ||
               statusCode == 408 ||
               statusCode == 425 ||
               statusCode == 429 ||
               statusCode >= 500;
    }

    private string DetermineDefenseMechanism(int statusCode, bool isSuccess, string? rawJson = null)
    {
        if (!isSuccess)
        {
            if (statusCode == 401 || statusCode == 403) return ValidationMessages.Security.Defense.Auth;
            if (statusCode == 400) return ValidationMessages.Security.Defense.InputValidation;
            if (statusCode >= 500) return ValidationMessages.Security.Defense.ServerError;
            return $"HTTP {statusCode}";
        }

        // Check for JSON-RPC error
        if (!string.IsNullOrEmpty(rawJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(rawJson);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out _))
                {
                    return ValidationMessages.Security.Defense.AppLayer;
                }
            }
            catch { }
        }

        return ValidationMessages.Security.Defense.Unknown;
    }

    private static List<ProbeContext>? BuildProbeContexts(params ProbeContext?[] probeContexts)
    {
        var contexts = probeContexts.Where(context => context != null).Cast<ProbeContext>().ToList();
        return contexts.Count > 0 ? contexts : null;
    }

    private static void AddProbeContextEvidence(Dictionary<string, object> evidence, IReadOnlyList<ProbeContext>? probeContexts)
    {
        if (probeContexts?.Count > 0 != true)
        {
            return;
        }

        evidence["probeIds"] = string.Join(",", probeContexts.Select(context => context.ProbeId));
        evidence["probeResponseClassifications"] = string.Join(",", probeContexts.Select(context => context.ResponseClassification.ToString()));
        evidence["probeAuthStatuses"] = string.Join(",", probeContexts.Select(context => context.AuthStatus.ToString()));
    }

    private string DetermineDefenseMechanismFromException(Exception ex)
    {
        if (ex.Message.Contains("Authorization") || ex.Message.Contains("401") || ex.Message.Contains("403")) return ValidationMessages.Security.Defense.Auth;
        if (ex.Message.Contains("400") || ex.Message.Contains("Bad Request")) return ValidationMessages.Security.Defense.InputValidation;
        if (ex.Message.Contains("500") || ex.Message.Contains("Internal Server Error")) return ValidationMessages.Security.Defense.ServerError;
        return ValidationMessages.Security.Defense.Network;
    }

    private VulnerabilitySeverity ParseSeverity(string severity)
    {
        return severity.ToLower() switch
        {
            "critical" => VulnerabilitySeverity.Critical,
            "high" => VulnerabilitySeverity.High,
            "medium" => VulnerabilitySeverity.Medium,
            "low" => VulnerabilitySeverity.Low,
            _ => VulnerabilitySeverity.High
        };
    }

    private double CalculateSecurityScore(List<SecurityVulnerability> vulnerabilities)
    {
        if (vulnerabilities.Count == 0) return 100.0;

        var baseScore = 100.0;
        foreach (var vulnerability in vulnerabilities)
        {
            var penalty = vulnerability.Severity switch
            {
                VulnerabilitySeverity.Critical => ScoringConstants.VulnPenaltyCritical,
                VulnerabilitySeverity.High => ScoringConstants.VulnPenaltyHigh,
                VulnerabilitySeverity.Medium => ScoringConstants.VulnPenaltyMedium,
                VulnerabilitySeverity.Low => ScoringConstants.VulnPenaltyLow,
                VulnerabilitySeverity.Informational => ScoringConstants.VulnPenaltyInfo,
                _ => ScoringConstants.SecurityDefaultPenalty
            };
            baseScore -= penalty;
        }
        return Math.Max(ScoringConstants.ScoreMinimum, baseScore);
    }

    private List<string> GenerateSecurityRecommendations(SecurityTestResult result)
    {
        var recommendations = new List<string>();
        if (result.Vulnerabilities.Any(v => v.Category == ValidationMessages.Security.InputValidation)) recommendations.Add(ValidationMessages.Security.Recommendation.InputValidation);
        if (result.Vulnerabilities.Any(v => v.Severity >= VulnerabilitySeverity.High)) recommendations.Add(ValidationMessages.Security.Recommendation.HighSeverity);
        if (result.SecurityScore < ScoringConstants.SecurityControlsRecommendationThreshold) recommendations.Add(ValidationMessages.Security.Recommendation.Controls);
        if (result.AttackSimulations.Any(attack => AttackSimulationOutcomeResolver.Resolve(attack) == AttackSimulationOutcome.Detected)) recommendations.Add(ValidationMessages.Security.Recommendation.Defense);
        if (result.InputValidationResults.Any(i => i.SecurityConcerns.Count > 0)) recommendations.Add(ValidationMessages.Security.Recommendation.Injection);
        return recommendations;
    }

    private string GetAttackString(string attackVector)
    {
        return attackVector switch
        {
            ValidationConstants.AttackVectors.InputValidation1 => "'; DROP TABLE users; --",
            ValidationConstants.AttackVectors.InputValidation2 => "<script>alert('XSS')</script>",
            ValidationConstants.AttackVectors.InputValidation3 => "; rm -rf /",
            _ => $"test-{attackVector}"
        };
    }
}
