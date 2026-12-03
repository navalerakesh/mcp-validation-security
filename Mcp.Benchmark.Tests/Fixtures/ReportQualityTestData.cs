using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.ClientProfiles;

namespace Mcp.Benchmark.Tests.Fixtures;

public static class ReportQualityTestData
{
    public static readonly string[] Names =
    [
        "inventory", "mixed", "interrupted", "dense", "sparse", "ci",
        "comprehensive", "comprehensive-failed", "comprehensive-missing", "client-unverified", "client-undiscovered",
        "adapted-conformance", "native", "native-failed", "native-missing",
        "assertion-passed", "assertion-failed", "assertion-incomplete"
    ];

    public static ValidationResult Create(string name)
    {
        if (!Names.Contains(name, StringComparer.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(name));

        var result = name.StartsWith("native", StringComparison.Ordinal)
            ? Unit.Services.NativeAssessmentEvaluatorTests.CompleteResult()
            : name is "mixed" or "dense"
            ? ReportSnapshotTestData.CreateComprehensiveResult()
            : new ValidationResult();
        result.ValidationId = $"synthetic-report-{name}-001";
        result.StartTime = new DateTime(2026, 4, 20, 10, 0, 0, DateTimeKind.Utc);
        result.EndTime = result.StartTime.AddSeconds(12);
        result.ServerConfig.Endpoint = $"https://{name}.example.invalid/mcp";
        result.ServerConfig.Transport = "http";
        result.Run.ExecutionMode = name is "inventory" or "interrupted" or "sparse" or "client-unverified" or "client-undiscovered" ? ExecutionMode.Safe : ExecutionMode.Standard;
        result.Run.TerminationOutcome = ValidationOutcome.Succeeded;
        result.ProtocolVersion = name == "sparse" ? null : "2025-11-25";
        result.Run.SchemaVersion = result.ProtocolVersion;
        var profile = name.StartsWith("native", StringComparison.Ordinal) ? AssuranceProfileCatalog.Native
            : name.StartsWith("comprehensive", StringComparison.Ordinal) ? AssuranceProfileCatalog.Comprehensive
            : name == "ci" ? AssuranceProfileCatalog.Ci
            : name is "mixed" or "dense" ? AssuranceProfileCatalog.Provider : AssuranceProfileCatalog.Inventory;
        result.ValidationConfig.Assurance.Profile = profile.ProfileId;
        if (result.Run.ExecutionMode == ExecutionMode.Safe)
        {
            var categories = result.ValidationConfig.Validation.Categories;
            categories.ToolTesting.TestToolExecution = false;
            categories.ToolTesting.TestParameterValidation = false;
            categories.ResourceTesting.TestResourceReading = false;
            categories.PromptTesting.TestPromptExecution = false;
        }

        if (name == "inventory")
        {
            result.ToolValidation = new ToolTestResult
            {
                Status = TestStatus.Passed,
                ToolsDiscovered = 3,
                ToolResults = Enumerable.Range(1, 3).Select(index => new IndividualToolResult
                {
                    ToolName = $"catalog-tool-{index}",
                    Description = "Synthetic catalog entry; runtime invocation was not attempted.",
                    Status = TestStatus.Skipped
                }).ToList()
            };
            result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome(
                "tool-surface", "tools/list", ValidationOutcome.Succeeded, "Three synthetic catalog entries recorded."));
            result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome(
                "tool-surface", "tools/call", ValidationOutcome.Skipped, "Inventory only; runtime invocation was not admitted."));
        }
        if (name.StartsWith("assertion-", StringComparison.Ordinal))
        {
            var assertion = OperatorResultAssertions.Capture(new()
            {
                Pointer = "/value", Expected = System.Text.Json.JsonSerializer.SerializeToElement(42)
            });
            result.Evidence.Coverage.Add(name == "assertion-incomplete"
                ? OperatorResultAssertions.Incomplete("get_counter", TestStatus.Inconclusive,
                    "required client input was not completed; no completed result was available.")
                : OperatorResultAssertions.EvaluateCompleted("get_counter", assertion,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { value = name == "assertion-passed" ? 42 : 41 })));
            result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome(
                "protocol-core", "json-rpc", ValidationOutcome.Inconclusive,
                "Broader protocol probes were not admitted for this saved check; full protocol conformance is not established."));
        }
        if (name == "interrupted")
        {
            result.Run.TerminationOutcome = ValidationOutcome.Cancelled;
            result.CriticalErrors.Add("Synthetic run cancelled during catalog discovery; runtime behavior remains unobserved.");
            result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome(
                "tool-surface", "tools/list", ValidationOutcome.Inconclusive, result.CriticalErrors[0]));
        }
        if (name == "dense")
        {
            for (var index = 0; index < 36; index++)
                result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome(
                    "synthetic-layout", $"long-scope-{index:D3}-{new string('x', 90)}",
                    ValidationOutcome.Unavailable,
                    "Synthetic layout evidence is unavailable. Literal untrusted text: <script>alert('inert')</script> & \"quoted\"."));
        }

        if (name == "client-unverified")
        {
            result.ToolValidation = new()
            {
                Status = TestStatus.Inconclusive, ToolsDiscovered = 2,
                DiscoveredToolNames = ["author_search", "AUTHOR_SEARCH"],
                ToolResults = [new()
                {
                    ToolName = "author_search", Description = "Recorded synthetic metadata.",
                    DisplayTitle = "Author search", ReadOnlyHint = true, DestructiveHint = false,
                    IdempotentHint = true, OpenWorldHint = false, MetadataValid = true
                }]
            };
            result.ClientCompatibility = new ClientProfileEvaluator().Evaluate(result, new() { Profiles = ["github-copilot-cli"] });
        }
        if (name == "client-undiscovered")
        {
            result.ToolValidation = new() { Status = TestStatus.AuthRequired };
            result.PromptTesting = new() { Status = TestStatus.AuthRequired };
            result.ResourceTesting = new() { Status = TestStatus.AuthRequired };
            result.InitializationHandshake = null;
            result.CapabilitySnapshot = null;
            result.ClientCompatibility = new ClientProfileEvaluator().Evaluate(result, new() { Profiles = ["claude-code"] });
        }

        if (name == "adapted-conformance")
        {
            result.ProtocolVersion = OfficialConformanceContract.RequirementSetRevision;
            result.Run.SchemaVersion = result.ProtocolVersion;
            var coverage = new ValidationCoverageDeclaration
            {
                LayerId = "official-conformance", Scope = "tools-list/adapter-admission",
                Lane = EvaluationLane.ExternalConformance, Origin = EvidenceOrigin.DeterministicAggregation,
                Status = ValidationCoverageStatus.Blocked, ObservedOutcome = ValidationOutcome.Blocked,
                Confidence = EvidenceConfidenceLevel.None,
                Reason = "Synthetic adapted collection stopped before completing its admitted scope."
            };
            result.Evidence.Coverage.Add(coverage);
            result.Assessments.OfficialConformance = new OfficialConformanceAssessment
            {
                VerificationStatus = OfficialConformanceVerificationStatus.Incomplete,
                SourceEvidenceSha256 = new string('a', 64),
                Runner = new()
                {
                    PackageName = OfficialConformanceContract.PackageName, Version = OfficialConformanceContract.PackageVersion,
                    SourceCommit = OfficialConformanceContract.SourceCommit, PackageSha256 = OfficialConformanceContract.PackageSha256,
                    PackageIntegrity = OfficialConformanceContract.PackageIntegrity
                },
                RequirementSet = new() { Revision = OfficialConformanceContract.RequirementSetRevision, Sha256 = OfficialConformanceContract.RequirementSetSha256 },
                Target = new() { IdentitySha256 = ValidationTargetIdentity.ComputeDigest(result.ServerConfig), Transport = "http", ProtocolVersion = result.ProtocolVersion },
                RunState = OfficialConformanceRunState.TimedOut,
                Adapter = new()
                {
                    Id = "mcpval.pinned-http-conformance", Revision = "synthetic-fixture", ValidationId = result.ValidationId,
                    Execution = "adapted", CodeSha256 = new string('b', 64),
                    DependencyLockSha256 = new string('c', 64), ManifestSha256 = new string('d', 64),
                    ScenarioAuth = [new("tools-list", "preserve")],
                    Limits = new(8, 1, 1024, 1024, 8192, 1000, 1000), Observed = new(1, 64, 64)
                },
                Failed = 1,
                Scenarios = [new()
                {
                    ScenarioId = "tools-list", ScoringDisposition = OfficialConformanceScoringDisposition.Required, Failed = 1,
                    Checks = [new()
                    {
                        Id = "synthetic-adapter-observation", Name = "Partial catalog observation",
                        Description = "Synthetic recorded check; incomplete collection cannot establish a verified result.",
                        Status = OfficialConformanceCheckStatus.Failure
                    }]
                }],
                EvidenceSummary = ValidationEvidenceSummarizer.Summarize([coverage])
            };
        }

        if (name is "native-failed" or "native-missing")
            result.Evidence.Coverage[0] = ValidationCoverageFactory.FromOutcome(
                ValidationCategoryCoverageCatalog.ProtocolScope.LayerId, ValidationCategoryCoverageCatalog.ProtocolScope.Scope,
                name == "native-failed" ? ValidationOutcome.Failed : ValidationOutcome.Unavailable,
                "Synthetic native negative or missing-evidence report control; not live target evidence.");

        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, profile,
            new AssuranceEvaluationContext { ExecutionMode = result.Run.ExecutionMode });
        if (name == "ci" || name.StartsWith("comprehensive", StringComparison.Ordinal))
        {
            var baseline = System.Text.Json.JsonSerializer.Deserialize<ValidationResult>(
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Reports", "controlled-identity-seed.json")),
                Mcp.Benchmark.CLI.Utilities.ArtifactJsonOptions.Create())
                ?? throw new InvalidDataException("The signed report fixture must contain a canonical result.");
            result.ValidationId = baseline.ValidationId;
            result.StartTime = baseline.StartTime;
            result.EndTime = baseline.EndTime;
            result.Run.TargetIdentitySha256 = baseline.Run.TargetIdentitySha256;
            result.Assessments.Scenarios.AddRange(baseline.Assessments.Scenarios);
            result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome(
                "protocol", "synthetic-required-evidence", ValidationOutcome.Succeeded, "Synthetic saved assessment control."));
            result.Assurance = Unit.Services.AssuranceExitCodeMapperTests.CreateEvaluation(profile,
                name == "ci" ? AssuranceClaimOutcome.Satisfied : AssuranceClaimOutcome.Violated,
                name == "comprehensive-failed" ? AssuranceRequirementLevel.Must : AssuranceRequirementLevel.May,
                omittedBaseline: name == "comprehensive-missing" ? "selection" : null, retainedBaseline: baseline);
        }
        result.OverallStatus = name == "interrupted"
            ? ValidationStatus.Cancelled : AssuranceAssessmentEngine.DetermineValidationStatus(result.Assurance);
        result.Run.TerminationOutcome = name == "interrupted" ? ValidationOutcome.Cancelled : ValidationOutcome.Succeeded;
        result.PolicyOutcome = name == "sparse" ? null
            : ValidationPolicyEvaluator.Evaluate(result, new ValidationPolicyConfig
            {
                Mode = name.StartsWith("assertion-", StringComparison.Ordinal) ? ValidationPolicyModes.Balanced : ValidationPolicyModes.Strict
            });
        return result;
    }
}
