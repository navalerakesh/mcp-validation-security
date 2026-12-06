using System.Text.Json.Serialization;

namespace Mcp.Benchmark.Core.Models;

/// <summary>
/// Represents the result of protocol compliance testing.
/// Contains detailed analysis of JSON-RPC and MCP protocol adherence.
/// </summary>
public class ComplianceTestResult : TestResultBase
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CapabilityMethodObservation>? OptionalCapabilityObservations { get; set; }

    /// <summary>
    /// Gets or sets the compliance score (0-100).
    /// </summary>
    public double ComplianceScore 
    { 
        get => Score; 
        set => Score = value; 
    }

    /// <summary>
    /// Gets or sets the JSON-RPC compliance test results.
    /// </summary>
    public JsonRpcComplianceResult JsonRpcCompliance { get; set; } = new();

    /// <summary>
    /// Gets or sets the MCP initialization test results.
    /// </summary>
    public InitializationTestResult Initialization { get; set; } = new();

    /// <summary>
    /// Gets or sets the capability negotiation test results.
    /// </summary>
    public CapabilityTestResult CapabilityNegotiation { get; set; } = new();

    /// <summary>
    /// Gets or sets the notification handling test results.
    /// </summary>
    public NotificationTestResult NotificationHandling { get; set; } = new();

    /// <summary>
    /// Gets or sets the message format validation results.
    /// </summary>
    public MessageFormatTestResult MessageFormat { get; set; } = new();

    /// <summary>
    /// Gets or sets Streamable HTTP transport probe results when applicable.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StreamableHttpTransportTestResult? StreamableHttpTransport { get; set; }

    /// <summary>
    /// Gets or sets STDIO transport probe results when applicable.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StdioTransportTestResult? StdioTransport { get; set; }

    /// <summary>
    /// Gets or sets specific compliance violations found.
    /// </summary>
    public List<ComplianceViolation> Violations { get; set; } = new();
}

public sealed record CapabilityMethodObservation(
    string Capability,
    string Method,
    bool Declared,
    bool Attempted,
    bool? Supported,
    ProbeResponseClassification Classification,
    int? StatusCode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreparationMethod = null);

/// <summary>
/// Represents the result of tool validation testing.
/// </summary>
public class ToolTestResult : TestResultBase
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AssessmentCaseEvidence>? AssessmentCases { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogEnumerationEvidence? CatalogEnumeration { get; set; }

    /// <summary>
    /// Gets or sets the number of tools discovered.
    /// </summary>
    public int ToolsDiscovered { get; set; } = 0;

    /// <summary>
    /// Gets or sets the names of all discovered tools.
    /// </summary>
    public List<string> DiscoveredToolNames { get; set; } = new();

    /// <summary>
    /// Gets or sets the number of tools successfully tested.
    /// </summary>
    public int ToolsTestPassed { get; set; } = 0;

    /// <summary>
    /// Gets or sets the number of tools that failed testing.
    /// </summary>
    public int ToolsTestFailed { get; set; } = 0;

    /// <summary>
    /// Gets or sets detailed results for each tool tested.
    /// </summary>
    public List<IndividualToolResult> ToolResults { get; set; } = new();

    /// <summary>
    /// Gets or sets parameter validation test results.
    /// </summary>
    public List<ParameterValidationResult> ParameterValidation { get; set; } = new();

    /// <summary>
    /// Gets or sets any issues found during tool testing.
    /// </summary>
    public List<string> Issues { get; set; } = new();

    /// <summary>
    /// Gets or sets the authentication security validation result.
    /// </summary>
    public AuthenticationSecurityResult? AuthenticationSecurity { get; set; }

    /// <summary>
    /// Gets or sets whether the server properly enforces authentication.
    /// </summary>
    public bool AuthenticationProperlyEnforced { get; set; } = false;

    /// <summary>
    /// Gets or sets security test results (injection attacks, bypasses, etc).
    /// </summary>
    public List<SecurityValidationResult> SecurityTests { get; set; } = new();

    /// <summary>
    /// Gets or sets aggregated static content safety findings for all
    /// tools discovered during validation.
    /// </summary>
    public List<ContentSafetyFinding> ContentSafetyFindings { get; set; } = new();

    /// <summary>
    /// AI readiness score (0-100). Measures how well tool schemas are structured
    /// for consumption by AI agents (description quality, type specificity, token efficiency).
    /// </summary>
    public double AiReadinessScore { get; set; } = -1;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AiReadinessAnalyzedSchemaCount { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SchemaInspectionIssue>? AiReadinessInspectionIssues { get; set; }

    /// <summary>
    /// Issues found during AI readiness analysis.
    /// </summary>
    public List<string> AiReadinessIssues { get; set; } = new();

    /// <summary>
    /// Structured findings produced during AI readiness analysis.
    /// </summary>
    public List<ValidationFinding> AiReadinessFindings { get; set; } = new();

    /// <summary>
    /// Structured consent, human-control, audit, and data-boundary evidence derived from tool metadata.
    /// </summary>
    public List<AiSafetyControlEvidence> AiSafetyControlEvidence { get; set; } = new();

    /// <summary>
    /// Estimated token count for the full tools/list response payload.
    /// </summary>
    public long EstimatedTokenCount { get; set; } = 0;
}

public sealed class CatalogEnumerationEvidence
{
    public CatalogEnumerationTermination Termination { get; set; } = CatalogEnumerationTermination.Incomplete;

    public long PayloadCharactersObserved { get; set; }

    public bool ContinuationObserved { get; set; }

    public long RawItemsObserved { get; set; }

    public long RecoveredItems { get; set; }

    public long RejectedItems { get; set; }

    public int PageAttempts { get; set; }

    public int ParsedPages { get; set; }

    public int RejectedPages { get; set; }

    public bool IsComplete { get; set; }
}

public enum CatalogEnumerationTermination
{
    Incomplete,
    Complete,
    MalformedPage,
    TransportFailure,
    AuthenticationRequired,
    Cancelled,
    CursorLoop,
    BudgetExceeded
}

/// <summary>
/// Represents authentication security validation results for tool access.
/// </summary>
public class AuthenticationSecurityResult
{
    /// <summary>
    /// Server correctly rejects unauthenticated requests.
    /// </summary>
    public bool RejectsUnauthenticated { get; set; }

    /// <summary>
    /// Server correctly rejects invalid/malformed tokens.
    /// </summary>
    public bool RejectsInvalidTokens { get; set; }

    /// <summary>
    /// Server returns proper WWW-Authenticate headers.
    /// </summary>
    public bool HasProperAuthHeaders { get; set; }

    /// <summary>
    /// Error responses follow JSON-RPC format.
    /// </summary>
    public bool ErrorResponsesCompliant { get; set; }

    /// <summary>
    /// HTTP status codes are correct (401/403).
    /// </summary>
    public bool CorrectStatusCodes { get; set; }

    /// <summary>
    /// Indicates whether the server requires authentication for tool access.
    /// </summary>
    public bool AuthenticationRequired { get; set; }

    /// <summary>
    /// Captures the last WWW-Authenticate header observed during validation.
    /// </summary>
    public string? WwwAuthenticateHeader { get; set; }

    /// <summary>
    /// Captures the parsed OAuth metadata document, when available.
    /// </summary>
    public AuthMetadata? AuthMetadata { get; set; }

    /// <summary>
    /// Records how long the challenge/response round trip took in milliseconds.
    /// </summary>
    public double ChallengeDurationMs { get; set; }

    /// <summary>
    /// Gets or sets the HTTP status code returned by the authorization challenge.
    /// </summary>
    public int? ChallengeStatusCode { get; set; }

    /// <summary>
    /// Indicates if an interactive login was attempted during validation.
    /// </summary>
    public bool InteractiveLoginAttempted { get; set; }

    /// <summary>
    /// Indicates if the interactive login attempt succeeded.
    /// </summary>
    public bool InteractiveLoginSucceeded { get; set; }

    /// <summary>
    /// Security score (0-100).
    /// </summary>
    public double SecurityScore { get; set; }

    /// <summary>
    /// Detailed security findings.
    /// </summary>
    public List<string> Findings { get; set; } = new();

    /// <summary>
    /// Structured security findings.
    /// </summary>
    public List<ValidationFinding> StructuredFindings { get; set; } = new();
}

/// <summary>
/// Represents a security validation test result.
/// </summary>
public class SecurityValidationResult
{
    public string TestName { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? Details { get; set; }
}



/// <summary>/// Represents the result of resource testing.
/// </summary>
public class ResourceTestResult : TestResultBase
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogEnumerationEvidence? CatalogEnumeration { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogEnumerationEvidence? TemplateCatalogEnumeration { get; set; }

    /// <summary>
    /// Gets or sets the number of resources discovered.
    /// </summary>
    public int ResourcesDiscovered { get; set; } = 0;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? DiscoveredResourceUris { get; set; }

    /// <summary>
    /// Gets or sets the number of resources successfully accessed.
    /// </summary>
    public int ResourcesAccessible { get; set; } = 0;

    public int ResourceTemplatesDiscovered { get; set; } = 0;

    /// <summary>
    /// Gets or sets the number of resources that failed testing.
    /// </summary>
    public int ResourcesTestFailed { get; set; } = 0;

    /// <summary>
    /// Gets or sets detailed results for each resource tested.
    /// </summary>
    public List<IndividualResourceResult> ResourceResults { get; set; } = new();

    /// <summary>
    /// Gets or sets subscription test results.
    /// </summary>
    public List<SubscriptionTestResult> SubscriptionResults { get; set; } = new();

    /// <summary>
    /// Gets or sets any issues found during resource testing.
    /// </summary>
    public List<string> Issues { get; set; } = new();

    /// <summary>
    /// Gets or sets aggregated static content safety findings for all
    /// resources discovered during validation.
    /// </summary>
    public List<ContentSafetyFinding> ContentSafetyFindings { get; set; } = new();
}

/// <summary>
/// Represents the result of prompt testing.
/// </summary>
public class PromptTestResult : TestResultBase
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogEnumerationEvidence? CatalogEnumeration { get; set; }

    /// <summary>
    /// Gets or sets the number of prompts discovered.
    /// </summary>
    public int PromptsDiscovered { get; set; } = 0;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? DiscoveredPromptNames { get; set; }

    /// <summary>
    /// Gets or sets the number of prompts successfully tested.
    /// </summary>
    public int PromptsTestPassed { get; set; } = 0;

    /// <summary>
    /// Gets or sets the number of prompts that failed testing.
    /// </summary>
    public int PromptsTestFailed { get; set; } = 0;

    /// <summary>
    /// Gets or sets detailed results for each prompt tested.
    /// </summary>
    public List<IndividualPromptResult> PromptResults { get; set; } = new();

    /// <summary>
    /// Gets or sets any issues found during prompt testing.
    /// </summary>
    public List<string> Issues { get; set; } = new();

    /// <summary>
    /// Gets or sets aggregated static content safety findings for all
    /// prompts discovered during validation.
    /// </summary>
    public List<ContentSafetyFinding> ContentSafetyFindings { get; set; } = new();
}

/// <summary>
/// Represents the result of security testing.
/// </summary>
public class SecurityTestResult : TestResultBase
{
    /// <summary>
    /// Gets or sets the security score (0-100, higher is better).
    /// </summary>
    public double SecurityScore 
    { 
        get => Score; 
        set => Score = value; 
    }

    /// <summary>
    /// Gets or sets vulnerabilities discovered during testing.
    /// </summary>
    public List<SecurityVulnerability> Vulnerabilities { get; set; } = new();

    /// <summary>
    /// Gets or sets input validation test results.
    /// </summary>
    public List<InputValidationResult> InputValidationResults { get; set; } = new();

    /// <summary>
    /// Gets or sets attack simulation results.
    /// </summary>
    public List<AttackSimulationResult> AttackSimulations { get; set; } = new();

    /// <summary>
    /// Gets or sets security recommendations.
    /// </summary>
    public List<string> SecurityRecommendations { get; set; } = new();

    /// <summary>
    /// Gets or sets the authentication test results.
    /// </summary>
    public AuthenticationTestResult? AuthenticationTestResult { get; set; }
}

/// <summary>
/// Represents the result of performance testing.
/// </summary>
public class PerformanceTestResult : TestResultBase
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReadWorkloadEvidence? ReadWorkload { get; set; }

    public PerformanceMeasurementDisposition MeasurementDisposition { get; set; } = PerformanceMeasurementDisposition.NotEvaluated;
    /// <summary>
    /// Gets or sets load testing results.
    /// </summary>
    public LoadTestResult LoadTesting { get; set; } = new();

    /// <summary>
    /// Gets or sets response time benchmark results.
    /// </summary>
    public ResponseTimeBenchmark ResponseTimes { get; set; } = new();

    /// <summary>
    /// Gets or sets resource usage metrics.
    /// </summary>
    public ResourceUsageMetrics ResourceUsage { get; set; } = new();

    /// <summary>
    /// Gets or sets throughput measurements.
    /// </summary>
    public ThroughputMetrics Throughput { get; set; } = new();

    /// <summary>
    /// Gets or sets performance bottlenecks identified.
    /// </summary>
    public List<string> PerformanceBottlenecks { get; set; } = new();

    /// <summary>
    /// Gets or sets structured records for performance status or score calibration overrides.
    /// </summary>
    public List<PerformanceCalibrationOverride> CalibrationOverrides { get; set; } = new();
}

public enum PerformanceMeasurementDisposition
{
    NotEvaluated = 0,
    Captured = 1,
    AuthRequired = 2,
    TimedOut = 3,
    Cancelled = 4,
    Unavailable = 5,
    Blocked = 6
}

/// <summary>
/// Represents the result of error handling testing.
/// </summary>
public class ErrorHandlingTestResult : TestResultBase
{
    /// <summary>
    /// Gets or sets the number of error scenarios tested.
    /// </summary>
    public int ErrorScenariosTestCount { get; set; } = 0;

    /// <summary>
    /// Gets or sets the number of error scenarios handled correctly.
    /// </summary>
    public int ErrorScenariosHandledCorrectly { get; set; } = 0;

    /// <summary>
    /// Gets or sets detailed results for each error scenario.
    /// </summary>
    public List<ErrorScenarioResult> ErrorScenarioResults { get; set; } = new();

    /// <summary>
    /// Gets or sets recovery testing results.
    /// </summary>
    public List<RecoveryTestResult> RecoveryResults { get; set; } = new();
}

/// <summary>
/// Enumeration of test execution statuses.
/// </summary>
public enum TestStatus
{
    /// <summary>
    /// Test has not been executed yet.
    /// </summary>
    NotRun,

    /// <summary>
    /// Test is currently in progress.
    /// </summary>
    InProgress,

    /// <summary>
    /// Test completed successfully.
    /// </summary>
    Passed,

    /// <summary>
    /// Test failed due to assertion failures or non-compliance.
    /// </summary>
    Failed,

    /// <summary>
    /// Test was skipped due to configuration or prerequisites.
    /// </summary>
    Skipped,

    /// <summary>
    /// Test could not execute because the target surface requires authentication.
    /// </summary>
    AuthRequired,

    /// <summary>
    /// Test executed enough to observe the target surface, but evidence was insufficient for a pass/fail judgment.
    /// </summary>
    Inconclusive,

    /// <summary>
    /// Test encountered an error during execution.
    /// </summary>
    Error,

    /// <summary>
    /// Test was cancelled before completion.
    /// </summary>
    Cancelled
}

/// <summary>
/// Represents the result of comprehensive authentication testing.
/// </summary>
public class AuthenticationTestResult
{
    /// <summary>
    /// Gets or sets the overall test status.
    /// </summary>
    public TestStatus Status { get; set; } = TestStatus.NotRun;

    /// <summary>
    /// Gets or sets the compliance score (0-100).
    /// </summary>
    public double ComplianceScore { get; set; } = 0.0;

    /// <summary>
    /// Gets or sets the test duration.
    /// </summary>
    public TimeSpan Duration { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Gets or sets the list of authentication test scenarios.
    /// </summary>
    public List<AuthenticationScenario> TestScenarios { get; set; } = new();

    /// <summary>
    /// Gets or sets the protected resource metadata URL discovered from WWW-Authenticate.
    /// </summary>
    public string? ProtectedResourceMetadataUrl { get; set; }

    /// <summary>
    /// Gets or sets the protected resource metadata document discovered during authentication validation.
    /// </summary>
    public AuthMetadata? ProtectedResourceMetadata { get; set; }

    public List<AuthorizationServerMetadataEvidence> AuthorizationServerMetadata { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OAuthClientRegistrationEvidence? ClientRegistration { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScopeStepUpEvidence? ScopeStepUp { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ControlledAudienceEvidence? ControlledAudience { get; set; }

    /// <summary>
    /// Gets or sets structured authentication findings produced during validation.
    /// </summary>
    public List<ValidationFinding> Findings { get; set; } = new();
}

/// <summary>
/// Represents a single authentication test scenario.
/// </summary>
public class AuthenticationScenario
{
    /// <summary>
    /// Gets or sets the scenario name.
    /// </summary>
    public string ScenarioName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the test type.
    /// </summary>
    public string TestType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the method being tested.
    /// </summary>
    public string Method { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the expected behavior.
    /// </summary>
    public string ExpectedBehavior { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the actual behavior observed.
    /// </summary>
    public string ActualBehavior { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the HTTP status code.
    /// </summary>
    public string StatusCode { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the detailed analysis of the response.
    /// </summary>
    public string Analysis { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets whether this scenario is compliant.
    /// </summary>
    public bool IsCompliant { get; set; } = false;

    /// <summary>
    /// Gets or sets whether the observed outcome was secure for the tested context,
    /// even if it did not follow the preferred MCP/OAuth interaction pattern.
    /// </summary>
    public bool IsSecure { get; set; } = false;

    /// <summary>
    /// Gets or sets whether the observed outcome aligned with the preferred
    /// MCP/OAuth HTTP challenge pattern.
    /// </summary>
    public bool IsStandardsAligned { get; set; } = false;

    /// <summary>
    /// Gets or sets the calibrated score contribution for this scenario.
    /// Negative values indicate informational or inconclusive scenarios excluded from scoring.
    /// </summary>
    public double AssessmentScore { get; set; } = -1.0;

    /// <summary>
    /// Gets or sets the calibrated disposition used by higher-level scoring and trust logic.
    /// </summary>
    public AuthenticationAssessmentDisposition AssessmentDisposition { get; set; } = AuthenticationAssessmentDisposition.Unknown;

    /// <summary>
    /// Gets or sets the reason for compliance/non-compliance.
    /// </summary>
    public string ComplianceReason { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the WWW-Authenticate header value if present.
    /// </summary>
    public string? WwwAuthenticateHeader { get; set; }

    [JsonIgnore]
    public string? RawWwwAuthenticateHeader { get; set; }

    /// <summary>
    /// Gets or sets the low-level probe context observed while executing this scenario.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProbeContext? ProbeContext { get; set; }
}

/// <summary>
/// High-level calibrated interpretation of an authentication scenario.
/// </summary>
public enum AuthenticationAssessmentDisposition
{
    Unknown = 0,
    Inconclusive = 1,
    Informational = 2,
    StandardsAligned = 3,
    SecureCompatible = 4,
    Insecure = 5
}
