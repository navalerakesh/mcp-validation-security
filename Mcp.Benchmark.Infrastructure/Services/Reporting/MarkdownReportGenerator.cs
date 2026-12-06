using System.Globalization;
using System.Text;
using System.Text.Json;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Infrastructure.Services.Reporting;

/// <summary>
/// Generates professional Markdown reports for validation results.
/// </summary>
public class MarkdownReportGenerator : IReportGenerator
{
    public string GenerateReport(ValidationResult result)
    {
        using var culture = InvariantCultureScope.Enter();
        var sb = new StringBuilder();
        var sectionNumber = 1;
        var bootstrapHealth = ResolveBootstrapHealth(result);
        var includeDetailedSections = ShouldIncludeDetailedSections(result);
        var actionHints = ReportActionHintBuilder.Build(result);
        var remediationOrder = RemediationOrderBuilder.Build(result);
        var evidenceSummary = result.Assurance.EvidenceSummary;

        // Header
        sb.AppendLine("# Model Context Protocol (MCP) Assurance Report");
        sb.AppendLine($"**Generated:** {ResolveArtifactTime(result):yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine();

        AppendReaderKey(sb);

        // Executive Summary
        sb.AppendLine($"## {sectionNumber++}. Executive Summary");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value |");
        sb.AppendLine("| :--- | :--- |");
        sb.AppendLine($"| **Server Endpoint** | `{EscapeInlineCode(ReportContextFormatter.FormatTargetEndpoint(result.ServerConfig))}` |");
        sb.AppendLine($"| **Validation Identifier** | `{result.ValidationId}` |");
        sb.AppendLine($"| **Assurance Profile** | `{EscapeInlineCode(result.Assurance.Profile.ProfileId)}` |");
        if (ReportContextFormatter.DescribeSafeInventoryAssurance(result) is { } inventoryScope)
            sb.AppendLine($"| **Assessment Scope** | {inventoryScope} |");
        if (result.Assurance.Assessments.NativeAssessment is { } native)
            sb.AppendLine($"| **Native Assessment** | **{native.Status}** · `{EscapeInlineCode(native.Revision)}` |");
        sb.AppendLine(result.Assurance.Profile.CertificateEligible
            ? $"| **Certificate Eligibility** | **{result.Assurance.CertificateEligibility.Status}** |"
            : "| **Certificate Outcome** | This profile does not issue certificates. |");
        sb.AppendLine($"| **Core Conformance** | **{result.Assurance.Assessments.CoreConformance.Status}** |");
        sb.AppendLine($"| **Security Assurance** | **{result.Assurance.Assessments.SecurityAssurance.Status}** |");
        sb.AppendLine($"| **Operational Readiness** | **{result.Assurance.Assessments.OperationalReadiness.Status}** |");
        sb.AppendLine($"| **Run Termination** | {ReportContextFormatter.FormatRunTermination(result.Run.TerminationOutcome)} |");
        sb.AppendLine($"| **Recommended Exit** | {AssuranceExitCodeMapper.Map(result)} |");
        if (evidenceSummary.TotalDeclarations > 0)
        {
            sb.AppendLine($"| **Evidence Coverage** | **{FormatPercent(evidenceSummary.EvidenceCoverageRatio, "F1")}** |");
            sb.AppendLine($"| **Evidence Confidence** | **{evidenceSummary.ConfidenceLevel} ({FormatPercent(evidenceSummary.EvidenceConfidenceRatio, "F1")})** |");
        }
        if (result.PolicyOutcome is { } policy)
        {
            sb.AppendLine($"| **Applied Waivers** | **{policy.AppliedWaivers.Count}** |");
        }
        sb.AppendLine($"| **Specification Profile** | `{FormatProfileLabel(result)}` |");
        sb.AppendLine($"| **Duration** | {result.Duration?.TotalSeconds:F2}s |");
        if (result.Run.OperationalMetrics is { } operations)
        {
            sb.AppendLine($"| **Validator Overhead** | {operations.ValidatorOverheadMs:F1} ms |");
            sb.AppendLine($"| **Target Latency (50th / 95th / 99th Percentile)** | {ReportContextFormatter.FormatOperationalMetric(operations.TargetLatencyP50Ms, operations.TargetLatencySampleCount > 0, "F1", "ms")} / {ReportContextFormatter.FormatOperationalMetric(operations.TargetLatencyP95Ms, operations.TargetLatencySampleCount > 0, "F1", "ms")} / {ReportContextFormatter.FormatOperationalMetric(operations.TargetLatencyP99Ms, operations.TargetLatencySampleCount > 0, "F1", "ms")} |");
            sb.AppendLine($"| **Retries / Queue 95th Percentile** | {operations.RetryCount} / {ReportContextFormatter.FormatOperationalMetric(operations.QueueTimeP95Ms, operations.QueueTimeSampleCount > 0, "F1", "ms")} |");
            sb.AppendLine($"| **Retry Delay / Throughput** | {operations.RetryDelayMs:F1} ms / {ReportContextFormatter.FormatOperationalMetric(operations.ThroughputRequestsPerSecond, operations.TotalRunDurationMs > 0, "F2", "requests/second")} |");
            sb.AppendLine($"| **Transport Attempts / Failure Rate** | {operations.RequestsCompleted}/{operations.RequestsStarted} completed · {operations.RequestsFailed} failed / {ReportContextFormatter.FormatOperationalMetric(operations.ErrorRate, operations.RequestsCompleted > 0, "P1")} aggregate failure rate |");
            sb.AppendLine($"| **Budget / Rejected Responses** | {operations.RequestBudgetLimit} / {operations.TruncatedResponseCount} |");
            if (operations.CatalogPayloadCharacterLimit != null || operations.CatalogPayloadCharactersReserved != null)
                sb.AppendLine($"| **Catalog Payload Budget** | {ReportContextFormatter.FormatCatalogBudget(operations)} |");
            sb.AppendLine($"| **Operational Evidence Coverage** | {operations.EvidenceCoverageRatio:P1} |");
        }
        sb.AppendLine($"| **Transport** | {result.ServerConfig.Transport?.ToUpper() ?? "HTTP"} |");
        if (bootstrapHealth != null)
        {
            sb.AppendLine($"| **Session Bootstrap** | {FormatHealthDispositionLabel(bootstrapHealth)} |");
            sb.AppendLine($"| **Deferred Validation** | {FormatDeferredValidationLabel(bootstrapHealth)} |");
        }
        if (!string.IsNullOrWhiteSpace(result.ProtocolVersion))
        {
            sb.AppendLine($"| **MCP Protocol Version (Effective)** | `{result.ProtocolVersion}` |");
        }
        sb.AppendLine();

        AppendAssuranceSection(sb, result.Assurance, ref sectionNumber);
        if (ReportContextFormatter.DescribeReadWorkloadScope(result.PerformanceTesting) is { } selectedWorkloadScope)
        {
            sb.AppendLine(EscapeMarkdownText(selectedWorkloadScope));
            sb.AppendLine();
        }

        AppendOperationalMetricsSection(sb, result.Run.OperationalMetrics, ref sectionNumber);

        AppendBootstrapSection(sb, result, bootstrapHealth, ref sectionNumber);
        AppendOfficialConformanceSection(sb, result, ref sectionNumber);
        AppendExtensionReadinessSection(sb, result, ref sectionNumber);
        AppendPriorityFindingsSection(sb, result, ref sectionNumber);
        AppendActionHintsSection(sb, actionHints, ref sectionNumber);
        AppendRemediationOrderSection(sb, remediationOrder, RemediationOrderBuilder.IsFollowUpOnly(result), ref sectionNumber);

        AppendClientCompatibilitySection(sb, result, ref sectionNumber);

        AppendValidationEnvelopeSection(sb, result, ref sectionNumber);

        AppendCapabilitySnapshotSection(sb, result, ref sectionNumber);

        // Raw measurement matrix
        sb.AppendLine($"## {sectionNumber++}. Measurement Matrix");
        sb.AppendLine();
        sb.AppendLine("These category measurements are supporting evidence. They do not replace the independent assurance assessments above.");
        if (result.SecurityTesting != null)
            sb.AppendLine(EscapeMarkdownText(ReportContextFormatter.DescribeSecurityMeasurement(result)));
        sb.AppendLine();
        sb.AppendLine("| Category | Status | Score | Issues |");
        sb.AppendLine("| :--- | :---: | :---: | :---: |");

        AddMatrixRow(sb, "Protocol Compliance", result.ProtocolCompliance?.Status, result.ProtocolCompliance?.ComplianceScore, GetProtocolIssueCount(result.ProtocolCompliance));
        AddMatrixRow(sb, "Security Assessment", result.SecurityTesting?.Status, result.SecurityTesting?.SecurityScore, result.SecurityTesting?.Vulnerabilities?.Count);
        AddMatrixRow(sb, "Tool Validation", result.ToolValidation?.Status, result.ToolValidation?.Score, result.ToolValidation?.ToolsTestFailed);
        AddMatrixRow(sb, "Resource Capabilities", result.ResourceTesting?.Status, result.ResourceTesting?.Score, result.ResourceTesting?.ResourcesTestFailed);
        AddMatrixRow(sb, "Prompt Capabilities", result.PromptTesting?.Status, result.PromptTesting?.Score, result.PromptTesting?.PromptsTestFailed);
        AddMatrixRow(sb, "Performance", result.PerformanceTesting?.Status, result.PerformanceTesting?.Score, 0, FormatPerformanceMatrixScore(result.PerformanceTesting)); // Perf usually doesn't have "issues" count in same way
        sb.AppendLine();

        if (includeDetailedSections && result.PerformanceTesting != null)
        {
            sb.AppendLine($"## {sectionNumber++}. {(result.PerformanceTesting.ReadWorkload == null ? "Performance Calibration" : "Read-operation Workload")}");
            sb.AppendLine();
            sb.AppendLine(ReportContextFormatter.DescribeReadWorkload(result.PerformanceTesting) is { } workloadDescription
                ? EscapeMarkdownText(workloadDescription)
                : "Performance is assessed using a synthetic load probe rather than a workload-specific SLA benchmark.");
            sb.AppendLine("For public or remote SaaS endpoints, partial failures under synthetic pressure are reported as advisory when they look like capacity limits or edge protections rather than protocol instability.");
            sb.AppendLine();
            if (result.PerformanceTesting.Findings.Any())
            {
                foreach (var finding in result.PerformanceTesting.Findings)
                {
                    sb.AppendLine($"- {EscapeMarkdownText(finding.Summary)}");
                }
                sb.AppendLine();
            }
            AppendPerformanceCalibrationOverrides(sb, result.PerformanceTesting.CalibrationOverrides);
        }

        // Detailed Findings - Security
        if (includeDetailedSections && result.SecurityTesting != null)
        {
            sb.AppendLine($"## {sectionNumber++}. Security Assessment");
            sb.AppendLine();
            sb.AppendLine($"**Security diagnostic score:** {result.SecurityTesting.SecurityScore:F1}/100");
            sb.AppendLine(EscapeMarkdownText(ReportContextFormatter.DescribeSecurityMeasurement(result)));
            sb.AppendLine();

            if (result.SecurityTesting.AuthenticationTestResult?.TestScenarios?.Any() == true)
            {
                sb.AppendLine("### Authentication Analysis");
                sb.AppendLine("| Scenario | Method | Expected | Actual | HTTP | Analysis | Status |");
                sb.AppendLine("| :--- | :--- | :--- | :--- | :---: | :--- | :---: |");
                foreach (var test in result.SecurityTesting.AuthenticationTestResult.TestScenarios)
                {
                    sb.AppendLine($"| {EscapeTableCell(test.ScenarioName)} | `{EscapeTableCell(test.Method)}` | {EscapeTableCell(test.ExpectedBehavior)} | {EscapeTableCell(test.ActualBehavior)} | {EscapeTableCell(test.StatusCode)} | {EscapeTableCell(test.Analysis)} | {GetStatusIcon(test.IsCompliant ? TestStatus.Passed : TestStatus.Failed)} |");
                }
                sb.AppendLine();
            }

            if (result.SecurityTesting.AttackSimulations?.Any() == true)
            {
                sb.AppendLine("### Adversarial Input Handling");
                sb.AppendLine();
                sb.AppendLine("> **Legend:**");
                sb.AppendLine("> * **REFLECTED / UNSAFE ECHO**: The server reflected the payload back without sanitization. No execution confirmed.");
                sb.AppendLine("> * **BLOCKED**: The server correctly rejected or sanitized the input.");
                sb.AppendLine("> * **SKIPPED**: Test could not be executed (e.g., no tools discovered for injection target).");
                sb.AppendLine();
                sb.AppendLine("| Attack Vector | Description | Result | Probe | Analysis |");
                sb.AppendLine("| :--- | :--- | :---: | :--- | :--- |");
                foreach (var attack in result.SecurityTesting.AttackSimulations)
                {
                    var status = AttackSimulationOutcomeResolver.Resolve(attack) switch
                    {
                        AttackSimulationOutcome.Skipped => "⏭️ SKIPPED",
                        AttackSimulationOutcome.Blocked => "🛡️ BLOCKED",
                        _ => "⚠️ REFLECTED / UNSAFE ECHO"
                    };

                    var response = string.IsNullOrEmpty(attack.ServerResponse)
                        ? "-"
                        : $"`{attack.ServerResponse.Replace("|", "\\|").Replace("\n", " ")}`";

                    sb.AppendLine($"| {EscapeTableCell(attack.AttackVector)} | {EscapeTableCell(attack.Description)} | {status} | {EscapeTableCell(FormatProbeContexts(attack.ProbeContexts))} | {EscapeTableCell(response)} |");
                }
                sb.AppendLine();
            }
        }

        // Detailed Findings - Protocol
        if (includeDetailedSections && result.ProtocolCompliance != null)
        {
            sb.AppendLine($"## {sectionNumber++}. Protocol Compliance");
            sb.AppendLine();

            if (result.ProtocolCompliance.CriticalErrors?.Any() == true)
            {
                sb.AppendLine("### Critical Errors");
                foreach (var error in result.ProtocolCompliance.CriticalErrors)
                {
                    sb.AppendLine($"- {error}");
                }
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(result.ProtocolCompliance.Message))
            {
                sb.AppendLine($"**Status Detail:** {result.ProtocolCompliance.Message}");
                sb.AppendLine();
            }

            if (result.ProtocolCompliance.Violations?.Any() == true)
            {
                sb.AppendLine("### Compliance Violations");
                sb.AppendLine("| ID | Source | Description | Severity | Recommendation |");
                sb.AppendLine("| :--- | :--- | :--- | :---: | :--- |");
                foreach (var issue in result.ProtocolCompliance.Violations)
                {
                    var recommendation = !string.IsNullOrWhiteSpace(issue.Recommendation) ? issue.Recommendation : "-";
                    sb.AppendLine($"| {EscapeTableCell(issue.CheckId)} | `{EscapeTableCell(ValidationRuleSourceClassifier.GetLabel(issue))}` | {EscapeTableCell(issue.Description)} | {issue.Severity} | {EscapeTableCell(recommendation)} |");
                }
                sb.AppendLine();

                var violationsWithContext = result.ProtocolCompliance.Violations
                    .Where(ReportContextFormatter.ShouldRenderHumanContext)
                    .ToList();
                if (violationsWithContext.Count > 0)
                {
                    sb.AppendLine("#### Violation Context");
                    sb.AppendLine();
                    sb.AppendLine("| ID | Context |");
                    sb.AppendLine("| :--- | :--- |");
                    foreach (var issue in violationsWithContext)
                    {
                        var checkId = !string.IsNullOrWhiteSpace(issue.CheckId) ? issue.CheckId : issue.Rule;
                        var context = ReportContextFormatter.FormatMarkdownInline(issue.Context);
                        sb.AppendLine($"| `{EscapeTableCell(checkId ?? "-")}` | {EscapeTableCell(context)} |");
                    }
                    sb.AppendLine();
                }
            }
            else
            {
                sb.AppendLine("✅ No protocol violations detected.");
                sb.AppendLine();
            }
        }

        // Detailed Findings - Tools
        if (includeDetailedSections && result.ToolValidation != null)
        {
            sb.AppendLine($"## {sectionNumber++}. Tool Validation");
            sb.AppendLine();
            sb.AppendLine($"**Tools Discovered:** {result.ToolValidation.ToolsDiscovered}");

            if (result.ToolValidation.AuthenticationSecurity is { } authSummary)
            {
                var enforcementLabel = result.ToolValidation.AuthenticationProperlyEnforced ? "✅ Protected" : "⚠️ Not Enforced";
                sb.AppendLine($"**Authentication Enforcement:** {enforcementLabel}");
                if (!string.IsNullOrWhiteSpace(authSummary.WwwAuthenticateHeader))
                {
                    var sanitizedHeader = authSummary.WwwAuthenticateHeader.Replace("|", "\\|");
                    sb.AppendLine($"**WWW-Authenticate:** `{sanitizedHeader}`");
                }
                if (!string.IsNullOrWhiteSpace(authSummary.AuthMetadata?.Resource))
                {
                    var protectedResource = authSummary.AuthMetadata.Resource!.Replace("|", "\\|");
                    sb.AppendLine($"**Protected Resource:** `{protectedResource}`");
                }
            }

            sb.AppendLine();

            if (result.ToolValidation.ToolResults?.Any() == true)
            {
                AppendToolMetadataCompletenessMatrix(sb, result.ToolValidation.ToolResults);
                AppendAiSafetyControlEvidence(sb, result.ToolValidation);

                foreach (var tool in result.ToolValidation.ToolResults)
                {
                    sb.AppendLine($"### Tool: `{tool.ToolName}`");
                    sb.AppendLine();
                    sb.AppendLine($"**Status:** {GetStatusIcon(tool.Status)} {ReportContextFormatter.FormatToolStatus(tool)}");
                    sb.AppendLine($"**Execution Time:** {(tool.RecordedCalls != null || tool.MetadataInspected.HasValue
                        ? ReportContextFormatter.FormatToolTime(tool) : $"{tool.ExecutionTimeMs:F2}ms")}");

                    if (!string.IsNullOrWhiteSpace(tool.DisplayTitle) ||
                        tool.ReadOnlyHint.HasValue ||
                        tool.DestructiveHint.HasValue ||
                        tool.OpenWorldHint.HasValue ||
                        tool.IdempotentHint.HasValue)
                    {
                        sb.AppendLine();
                        sb.AppendLine("#### Tool Metadata");
                        sb.AppendLine("| Property | Value |");
                        sb.AppendLine("| :--- | :--- |");
                        if (!string.IsNullOrWhiteSpace(tool.DisplayTitle)) sb.AppendLine($"| Display Title | {EscapeTableCell(tool.DisplayTitle)} |");
                        if (tool.ReadOnlyHint.HasValue) sb.AppendLine($"| readOnlyHint | {tool.ReadOnlyHint.Value} |");
                        if (tool.DestructiveHint.HasValue) sb.AppendLine($"| destructiveHint | {tool.DestructiveHint.Value} |");
                        if (tool.OpenWorldHint.HasValue) sb.AppendLine($"| openWorldHint | {tool.OpenWorldHint.Value} |");
                        if (tool.IdempotentHint.HasValue) sb.AppendLine($"| idempotentHint | {tool.IdempotentHint.Value} |");
                        sb.AppendLine();
                    }

                    if (tool.AuthMetadata != null)
                    {
                        sb.AppendLine();
                        sb.AppendLine("#### Authentication Metadata");
                        sb.AppendLine("| Property | Value |");
                        sb.AppendLine("| :--- | :--- |");
                        if (tool.AuthMetadata.Resource != null) sb.AppendLine($"| Resource | `{tool.AuthMetadata.Resource}` |");
                        if (tool.AuthMetadata.AuthorizationServers?.Any() == true) sb.AppendLine($"| Auth Servers | {string.Join(", ", tool.AuthMetadata.AuthorizationServers)} |");
                        if (tool.AuthMetadata.ScopesSupported?.Any() == true) sb.AppendLine($"| Scopes | {string.Join(", ", tool.AuthMetadata.ScopesSupported)} |");
                        if (tool.AuthMetadata.BearerMethodsSupported?.Any() == true) sb.AppendLine($"| Bearer Methods | {string.Join(", ", tool.AuthMetadata.BearerMethodsSupported)} |");
                        sb.AppendLine();
                    }

                    if (tool.WwwAuthenticateHeader != null)
                    {
                        sb.AppendLine($"**WWW-Authenticate Header:** `{tool.WwwAuthenticateHeader}`");
                        sb.AppendLine();
                    }

                    if (tool.ParameterTests?.Any() == true)
                    {
                        sb.AppendLine("#### Parameter Validation");
                        sb.AppendLine("| Parameter | Scenario | Expected | Actual | Result |");
                        sb.AppendLine("| :--- | :--- | :--- | :--- | :---: |");
                        foreach (var param in tool.ParameterTests)
                        {
                            sb.AppendLine($"| `{EscapeTableCell(param.ParameterName)}` | {EscapeTableCell(param.TestScenario)} | {EscapeTableCell(param.ExpectedBehavior)} | {EscapeTableCell(param.ActualBehavior)} | {(param.ValidationPassed ? "✅" : "❌")} |");
                        }
                        sb.AppendLine();
                    }

                    sb.AppendLine("---");
                    sb.AppendLine();
                }
            }
            else
            {
                sb.AppendLine($"**Catalog Applicability:** {BuildToolCatalogApplicabilityNote(result.ToolValidation)}");
                AppendSurfaceIssues(sb, result.ToolValidation.Issues);
                sb.AppendLine();
            }

                var authoritySummaries = ToolCatalogAuthoritySummaryBuilder.Build(result.ToolValidation);
                if (authoritySummaries.Count > 0)
                {
                    sb.AppendLine("### Tool Catalog Advisory Breakdown");
                    sb.AppendLine();
                    sb.AppendLine("Remaining tool-catalog debt is grouped by authority so MCP specification failures are not conflated with guidance or deterministic AI-oriented heuristics.");
                    sb.AppendLine();
                    sb.AppendLine("| Authority | Active Rules | Coverage | Highest Severity | Representative Gaps |");
                    sb.AppendLine("| :--- | :---: | :--- | :---: | :--- |");
                    foreach (var summary in authoritySummaries)
                    {
                        var highlights = string.Join("<br />", summary.Highlights.Select(EscapeTableCell));
                        sb.AppendLine($"| {FormatAuthorityLabel(summary.SourceLabel)} | {summary.ActiveRuleCount} | {FormatAuthorityCoverage(summary.AffectedComponents, summary.TotalComponents)} | {FormatFindingSeverity(summary.HighestSeverity)} | {highlights} |");
                    }
                    sb.AppendLine();
                }

                var guidelineFindings = ValidationFindingAggregator.SummarizeFindingsByRule(
                    (result.ToolValidation.ToolResults ?? new List<IndividualToolResult>())
                        .SelectMany(tool => tool.Findings.Where(f => f.Category == "McpGuideline")),
                    ValidationFindingAggregator.GetToolCatalogSize(result.ToolValidation));

                if (guidelineFindings.Count > 0)
                {
                    sb.AppendLine("### MCP Guideline Findings");
                    sb.AppendLine();
                    sb.AppendLine("These findings capture MCP guidance signals that improve agent safety and UX but are not strict protocol MUST failures.");
                    sb.AppendLine("Coverage shows how prevalent each issue is across the discovered tool catalog so larger servers are judged by rate, not raw count alone.");
                    sb.AppendLine();
                    sb.AppendLine("| Rule ID | Source | Coverage | Severity | Example Components | Finding |");
                    sb.AppendLine("| :--- | :--- | :--- | :---: | :--- | :--- |");
                    foreach (var finding in guidelineFindings)
                    {
                        var severityIcon = finding.Severity switch
                        {
                            ValidationFindingSeverity.Critical => "🔴 Critical",
                            ValidationFindingSeverity.High => "🟠 High",
                            ValidationFindingSeverity.Medium => "🟡 Medium",
                            ValidationFindingSeverity.Low => "🔵 Low",
                            _ => "⚪ Info"
                        };
                        var examples = finding.ExampleComponents.Count > 0 ? string.Join(", ", finding.ExampleComponents.Select(component => $"`{component}`")) : "-";
                        sb.AppendLine($"| `{EscapeTableCell(finding.RuleId)}` | `{EscapeTableCell(finding.SourceLabel)}` | {FormatCoverage(finding.AffectedComponents, finding.TotalComponents)} | {severityIcon} | {EscapeTableCell(examples)} | {EscapeTableCell(finding.Summary)} |");
                    }
                    sb.AppendLine();
                }
            }

        // Detailed Findings - Resources
        if (includeDetailedSections && result.ResourceTesting != null)
        {
            sb.AppendLine($"## {sectionNumber++}. Resource Capabilities");
            sb.AppendLine();
            sb.AppendLine($"**Resources Discovered:** {result.ResourceTesting.ResourcesDiscovered}");
            if (!result.ValidationConfig.Validation.Categories.ResourceTesting.TestResourceReading)
            {
                sb.AppendLine("**Execution Scope:** Catalog metadata and schema validation only; resource reads were not attempted under the active execution policy.");
            }
            sb.AppendLine();

            if (result.ResourceTesting.ResourceResults?.Any() == true)
            {
                var resourceStatusHeading = result.ValidationConfig.Validation.Categories.ResourceTesting.TestResourceReading ? "Status" : "Catalog Status";
                sb.AppendLine($"| Resource Name | URI | MIME Type | Size | {resourceStatusHeading} |");
                sb.AppendLine("| :--- | :--- | :--- | :--- | :---: |");
                foreach (var res in result.ResourceTesting.ResourceResults)
                {
                    sb.AppendLine($"| {EscapeTableCell(res.ResourceName)} | `{EscapeTableCell(res.ResourceUri)}` | {EscapeTableCell(res.MimeType ?? "-")} | {res.ContentSize?.ToString() ?? "-"} | {GetStatusIcon(res.Status)} |");
                }
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine($"**Catalog Applicability:** {BuildResourceCatalogApplicabilityNote(result.ResourceTesting)}");
                AppendSurfaceIssues(sb, result.ResourceTesting.Issues);
                sb.AppendLine();
            }
        }

        if (includeDetailedSections && result.PromptTesting != null)
        {
            sb.AppendLine($"## {sectionNumber++}. Prompt Capabilities");
            sb.AppendLine();
            sb.AppendLine($"**Prompts Discovered:** {result.PromptTesting.PromptsDiscovered}");
            if (!result.ValidationConfig.Validation.Categories.PromptTesting.TestPromptExecution)
            {
                sb.AppendLine("**Execution Scope:** Catalog metadata and schema validation only; prompt execution was not attempted under the active execution policy.");
            }
            sb.AppendLine();

            if (result.PromptTesting.PromptResults?.Any() == true)
            {
                var promptStatusHeading = result.ValidationConfig.Validation.Categories.PromptTesting.TestPromptExecution ? "Status" : "Catalog Status";
                sb.AppendLine($"| Prompt Name | {promptStatusHeading} | Issues |");
                sb.AppendLine("| :--- | :---: | :--- |");
                foreach (var prompt in result.PromptTesting.PromptResults)
                {
                    var issues = prompt.Issues.Count > 0 ? string.Join("; ", prompt.Issues.Select(EscapeTableCell)) : "-";
                    sb.AppendLine($"| {EscapeTableCell(prompt.PromptName)} | {GetStatusIcon(prompt.Status)} {prompt.Status} | {issues} |");
                }
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine($"**Catalog Applicability:** {BuildPromptCatalogApplicabilityNote(result.PromptTesting)}");
                AppendSurfaceIssues(sb, result.PromptTesting.Issues);
                sb.AppendLine();
            }
        }

        // AI Readiness Assessment
        if (includeDetailedSections && result.ToolValidation != null && result.ToolValidation.AiReadinessScore >= 0)
        {
            sb.AppendLine($"## {sectionNumber++}. AI Readiness Assessment");
            sb.AppendLine();
            var aiScore = result.ToolValidation.AiReadinessScore;
            var grade = aiScore >= 80 ? "Good" : aiScore >= 50 ? "Fair" : "Poor";
            var gradeIcon = aiScore >= 80 ? "✅" : aiScore >= 50 ? "⚠️" : "❌";
            sb.AppendLine($"**AI Readiness Score:** {gradeIcon} **{aiScore:F0}/100** ({grade})");
            sb.AppendLine();
            sb.AppendLine("**Evidence basis:** Deterministic schema and payload heuristics. Measured model-evaluation results, when enabled, are written as a separate companion artifact and are not blended into this score.");
            sb.AppendLine();
            sb.AppendLine("| Criterion | What It Measures |");
            sb.AppendLine("| :--- | :--- |");
            sb.AppendLine("| **Description Completeness** | Do all tool parameters have descriptions? Missing descriptions increase hallucination risk. |");
            sb.AppendLine("| **Type Specificity** | Are `string` parameters constrained with `enum`, `pattern`, or `format`? Vague types cause incorrect arguments. |");
            sb.AppendLine($"| **Token Efficiency** | Is the `tools/list` payload within context window limits? Estimated: ~{result.ToolValidation.EstimatedTokenCount:N0} tokens. |");
            sb.AppendLine();

            if (result.ToolValidation.AiReadinessIssues?.Any() == true)
            {
                sb.AppendLine("### Findings");
                sb.AppendLine();
                if (result.ToolValidation.AiReadinessFindings?.Any() == true)
                {
                    var aiReadinessFindings = ValidationFindingAggregator.SummarizeFindingsByRule(
                        result.ToolValidation.AiReadinessFindings,
                        ValidationFindingAggregator.GetToolCatalogSize(result.ToolValidation));

                    sb.AppendLine("| Rule ID | Evidence Basis | Source | Coverage | Severity | Finding |");
                    sb.AppendLine("| :--- | :--- | :--- | :--- | :---: | :--- |");
                    foreach (var finding in aiReadinessFindings)
                    {
                        var severity = finding.Severity switch
                        {
                            ValidationFindingSeverity.Critical => "🔴 Critical",
                            ValidationFindingSeverity.High => "🟠 High",
                            ValidationFindingSeverity.Medium => "🟡 Medium",
                            ValidationFindingSeverity.Low => "🔵 Low",
                            _ => "⚪ Info"
                        };

                        var evidenceBasis = AiReadinessEvidenceKinds.ToDisplayLabel(finding.EvidenceKind, finding.RuleId);
                        sb.AppendLine($"| `{EscapeTableCell(finding.RuleId)}` | {EscapeTableCell(evidenceBasis)} | `{EscapeTableCell(finding.SourceLabel)}` | {FormatCoverage(finding.AffectedComponents, finding.TotalComponents)} | {severity} | {EscapeTableCell(finding.Summary)} |");
                    }
                }
                else foreach (var issue in result.ToolValidation.AiReadinessIssues)
                {
                    sb.AppendLine($"- {issue}");
                }
                sb.AppendLine();
            }
        }

        // Protocol Capability Probes
        if (includeDetailedSections && result.ProtocolCompliance?.Message != null && result.ProtocolCompliance.Message.Contains("|"))
        {
            sb.AppendLine($"## {sectionNumber++}. Optional MCP Capabilities");
            sb.AppendLine();
            sb.AppendLine("These probes check whether the server supports optional MCP features beyond the core primitives.");
            sb.AppendLine();
            sb.AppendLine("| Capability | Status |");
            sb.AppendLine("| :--- | :--- |");
            var probes = result.ProtocolCompliance.Message.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var probe in probes)
            {
                var parts = probe.Split(':', 2);
                if (parts.Length == 2)
                {
                    var name = parts[0].Trim();
                    var status = parts[1].Trim();
                    var icon = status.Contains("supported", StringComparison.OrdinalIgnoreCase) && !status.Contains("not") ? "✅" : "➖";
                    sb.AppendLine($"| `{name}` | {icon} {status} |");
                }
            }
            sb.AppendLine();
        }

        // Performance
        if (includeDetailedSections && result.PerformanceTesting != null)
        {
            var hasObservedPerformanceMetrics = PerformanceMeasurementEvaluator.HasObservedMetrics(result.PerformanceTesting);
            sb.AppendLine($"## {sectionNumber++}. Performance Metrics");
            sb.AppendLine();

            if (!hasObservedPerformanceMetrics)
            {
                var unavailableReason = PerformanceMeasurementEvaluator.GetUnavailableReason(
                    result.PerformanceTesting,
                    "Performance measurements were not captured before the run ended.");

                sb.AppendLine($"**Status:** {GetStatusIcon(result.PerformanceTesting.Status)} {result.PerformanceTesting.Status}");
                sb.AppendLine("**Measurements:** unavailable");
                sb.AppendLine($"**Reason:** {unavailableReason}");

                if (result.PerformanceTesting.CriticalErrors.Any())
                {
                    sb.AppendLine();
                    sb.AppendLine("**Critical Errors:**");
                    foreach (var error in result.PerformanceTesting.CriticalErrors)
                    {
                        sb.AppendLine($"- {error}");
                    }
                }

                sb.AppendLine();
            }
            else
            {
                if (result.PerformanceTesting.Status != TestStatus.Passed)
                {
                    sb.AppendLine($"**Status:** {GetStatusIcon(result.PerformanceTesting.Status)} {result.PerformanceTesting.Status}");

                    if (!string.IsNullOrWhiteSpace(result.PerformanceTesting.Message))
                    {
                        sb.AppendLine($"**Note:** {result.PerformanceTesting.Message}");
                    }

                    sb.AppendLine();
                }

                sb.AppendLine("| Metric | Result | Verdict |");
                sb.AppendLine("| :--- | :--- | :--- |");
                var hasLatencySamples = result.PerformanceTesting.ReadWorkload == null || result.PerformanceTesting.LoadTesting.TimingSampleCount > 0;
                var latencyVerdict = result.PerformanceTesting.ReadWorkload == null
                    ? GetPerformanceVerdict(result.PerformanceTesting.LoadTesting.AverageResponseTimeMs) : result.PerformanceTesting.Status.ToString();
                sb.AppendLine($"| **Average Latency** | {(hasLatencySamples ? $"{result.PerformanceTesting.LoadTesting.AverageResponseTimeMs:F2} ms" : "Not recorded")} | {latencyVerdict} |");
                sb.AppendLine($"| **95th-Percentile Latency** | {(hasLatencySamples ? $"{result.PerformanceTesting.LoadTesting.P95ResponseTimeMs:F2} ms" : "Not recorded")} | - |");
                sb.AppendLine($"| **Throughput** | {result.PerformanceTesting.LoadTesting.RequestsPerSecond:F2} requests/second | - |");
                sb.AppendLine($"| **Error Rate** | {result.PerformanceTesting.LoadTesting.ErrorRate:F2}% | {(result.PerformanceTesting.ReadWorkload != null ? result.PerformanceTesting.Status.ToString() : result.PerformanceTesting.LoadTesting.ErrorRate > 0 ? "⚠️ Check Logs" : "✅ Clean")} |");
                sb.AppendLine($"| **Requests** | {result.PerformanceTesting.LoadTesting.SuccessfulRequests}/{result.PerformanceTesting.LoadTesting.TotalRequests} successful | - |");
                if (result.PerformanceTesting.LoadTesting.ProbeRoundsExecuted > 1)
                {
                    sb.AppendLine($"| **Probe Rounds** | {result.PerformanceTesting.LoadTesting.ProbeRoundsExecuted} | ℹ️ Calibrated |");
                }
                if (result.PerformanceTesting.LoadTesting.ObservedRateLimitedRequests > 0)
                {
                    sb.AppendLine($"| **Observed Rate Limits** | {result.PerformanceTesting.LoadTesting.ObservedRateLimitedRequests} request(s) | ⚠️ Throttling observed |");
                }
                if (result.PerformanceTesting.LoadTesting.ObservedTransientFailures > 0)
                {
                    sb.AppendLine($"| **Observed Transient Failures** | {result.PerformanceTesting.LoadTesting.ObservedTransientFailures} request(s) | ⚠️ Retry pressure observed |");
                }
                sb.AppendLine();

                // Score breakdown — show why the performance score is what it is
                if (result.PerformanceTesting.Score < 100)
                {
                    sb.AppendLine("#### Score Breakdown");
                    sb.AppendLine();
                    sb.AppendLine("| Factor | Threshold | Observed | Penalty |");
                    sb.AppendLine("| :--- | :--- | :--- | :--- |");

                    var nonRateLimitedFailures = result.PerformanceTesting.LoadTesting.NonRateLimitedFailedRequests;
                    if (nonRateLimitedFailures > 0)
                    {
                        var errorPenalty = nonRateLimitedFailures * 5;
                        sb.AppendLine($"| Server failures | 0 non-rate-limited failures | {nonRateLimitedFailures} non-rate-limited failures | −{errorPenalty} points |");
                    }

                    var rateLimitedRequests = result.PerformanceTesting.LoadTesting.RateLimitedRequests;
                    if (rateLimitedRequests > 0)
                    {
                        sb.AppendLine($"| Rate limiting | surfaced separately | {rateLimitedRequests} rate-limited requests | −0 points |");
                    }

                    var avgLatency = result.PerformanceTesting.LoadTesting.AverageResponseTimeMs;
                    if (avgLatency > 200)
                    {
                        var latencyPenalty = (avgLatency - 200) / 20.0;
                        sb.AppendLine($"| Avg latency | ≤ 200ms | {avgLatency:F1}ms | −{latencyPenalty:F1} points |");
                    }

                    sb.AppendLine($"| **Final score** | 100 | | **{result.PerformanceTesting.Score:F1}** |");
                    sb.AppendLine();
                }

                if (result.PerformanceTesting.PerformanceBottlenecks?.Count > 0)
                {
                    sb.AppendLine("#### Identified Bottlenecks");
                    sb.AppendLine();
                    foreach (var bottleneck in result.PerformanceTesting.PerformanceBottlenecks)
                    {
                        sb.AppendLine($"- {bottleneck}");
                    }
                    sb.AppendLine();
                }
            }
        }

        // Recommendations
        if (result.Recommendations?.Any() == true)
        {
            sb.AppendLine($"## {sectionNumber++}. Recommendations");
            sb.AppendLine();
            foreach (var rec in result.Recommendations)
            {
                sb.AppendLine($"- 💡 {rec}");
            }
            sb.AppendLine();
        }

        // Footer
        var producer = ResolveProducer(result);
        sb.AppendLine("---");
        sb.AppendLine($"*Produced with [{producer.Name}]({producer.RepositoryUrl}) · [{producer.PackageId} on NuGet]({producer.PackageUrl})*");

        return SanitizeRenderedMarkdown(sb.ToString());
    }

    private static void AppendOfficialConformanceSection(
        StringBuilder sb,
        ValidationResult result,
        ref int sectionNumber)
    {
        var assessment = result.Assessments.OfficialConformance;
        if (assessment == null)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Official Conformance");
        sb.AppendLine();
        sb.AppendLine("Official conformance evidence is imported from a pinned external runner and remains separate from the MCP Validator core score and trust level.");
        sb.AppendLine();
        sb.AppendLine("| Provenance / Result | Value |");
        sb.AppendLine("| :--- | :--- |");
        sb.AppendLine($"| Verification | **{assessment.VerificationStatus}** |");
        sb.AppendLine($"| Runner | `{EscapeInlineCode(assessment.Runner.PackageName)}@{EscapeInlineCode(assessment.Runner.Version)}` |");
        if (assessment.Adapter is { } adapter)
        {
            sb.AppendLine($"| Adapted execution (not untouched upstream) | `{EscapeInlineCode(adapter.Id)}@{EscapeInlineCode(adapter.Revision)}` |");
            sb.AppendLine($"| Adapter code SHA-256 | `{EscapeInlineCode(adapter.CodeSha256)}` |");
            sb.AppendLine($"| Adapter collection run | `{EscapeInlineCode(adapter.ValidationId)}` |");
            sb.AppendLine($"| External adapter requests (not native measurements) | {adapter.Observed.Requests} |");
        }
        sb.AppendLine($"| Requirement Set | `{EscapeInlineCode(assessment.RequirementSet.Revision)}` |");
        sb.AppendLine($"| Runner Statuses (Success / Failure / Warning / Skipped / Informational) | {assessment.Passed} / {assessment.Failed} / {assessment.Warnings} / {assessment.Skipped} / {assessment.Informational} |");
        sb.AppendLine($"| Credited Passes | {assessment.CreditedPassed} |");
        sb.AppendLine($"| Evidence Conflicts | {assessment.Conflicts.Count} |");
        sb.AppendLine($"| Evidence Coverage | {FormatPercent(assessment.EvidenceSummary.EvidenceCoverageRatio, "F1")} |");
        sb.AppendLine();

        foreach (var scenario in assessment.Scenarios)
        {
            var scoring = scenario.ScoringDisposition == OfficialConformanceScoringDisposition.NotScored
                ? $"; not scored: {scenario.NotScoredReason}"
                : string.Empty;
            sb.AppendLine($"- `{EscapeInlineCode(scenario.ScenarioId)}`: {scenario.Passed} passed, {scenario.Failed} failed, {scenario.Warnings} warning(s), {scenario.Skipped} skipped{EscapeMarkdownText(scoring)}");
        }
        foreach (var conflict in assessment.Conflicts)
        {
            sb.AppendLine($"- **Review required:** `{EscapeInlineCode(conflict.Component)}`: {EscapeMarkdownText(conflict.Summary)}");
        }
        sb.AppendLine();
    }

    private static void AppendExtensionReadinessSection(
        StringBuilder sb,
        ValidationResult result,
        ref int sectionNumber)
    {
        if (result.Assessments.Extensions.Count == 0)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Extension Readiness");
        sb.AppendLine();
        sb.AppendLine("| Extension | Stage | Specification Revision | Verdict | Evidence Coverage |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :---: |");
        foreach (var extension in result.Assessments.Extensions.OrderBy(item => item.ExtensionId, StringComparer.Ordinal))
        {
            sb.AppendLine($"| `{EscapeTableCell(extension.ExtensionId)}` | {extension.Stage} | `{EscapeTableCell(extension.SpecificationRevision)}` | **{FormatVerdictLabel(extension.Verdict)}** | {FormatPercent(extension.EvidenceSummary.EvidenceCoverageRatio, "F1")} |");
        }
        sb.AppendLine();
    }

    private static void AppendReaderKey(StringBuilder sb)
    {
        sb.AppendLine("## Reader Key: Terms And Abbreviations");
        sb.AppendLine();
        sb.AppendLine("| Term | Meaning |");
        sb.AppendLine("| :--- | :--- |");
        foreach (var entry in ReportTerminology.Entries)
        {
            sb.AppendLine($"| **{EscapeTableCell(entry.Term)}** | {EscapeTableCell(entry.Meaning)} |");
        }
        sb.AppendLine();
    }

    private static DateTime ResolveArtifactTime(ValidationResult result) =>
        (result.EndTime ?? (result.StartTime == default ? DateTime.UnixEpoch : result.StartTime)).ToUniversalTime();

    private static string EscapeInlineCode(string? value) =>
        EscapeMarkdownText(value).Replace("`", "\\`", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal);

    private static string SanitizeRenderedMarkdown(string value) =>
        value.Replace("<", "&lt;", StringComparison.Ordinal);

    private static void AppendAssuranceSection(
        StringBuilder sb,
        AssuranceEvaluation assurance,
        ref int sectionNumber)
    {
        sb.AppendLine($"## {sectionNumber++}. Assurance Decision");
        sb.AppendLine();
        if (assurance.Assessments.NativeAssessment is { } native)
        {
            sb.AppendLine(EscapeMarkdownText(NativeAssessmentPresentation.Summary(native)));
            sb.AppendLine();
            sb.AppendLine(NativeAssessment.ScopeLimitation);
            sb.AppendLine();
            sb.AppendLine("| Native disposition | Scope | Outcome | Reason / configured checks / evidence |");
            sb.AppendLine("| :--- | :--- | :--- | :--- |");
            foreach (var (disposition, scope) in NativeAssessmentPresentation.Scopes(native))
                sb.AppendLine($"| {disposition} | `{EscapeInlineCode(scope.LayerId)} / {EscapeInlineCode(scope.Scope)}` | {scope.Outcome} | {EscapeMarkdownText(scope.Reason)} / {EscapeMarkdownText(string.Join(", ", scope.ConfiguredChecks))} / {EscapeMarkdownText(string.Join(", ", scope.EvidenceIds))} |");
            sb.AppendLine();
        }
        foreach (var reason in assurance.CertificateEligibility.Reasons)
        {
            sb.AppendLine($"- {EscapeMarkdownText(reason)}");
        }
        if (assurance.CertificateEligibility.Reasons.Count == 0)
        {
            sb.AppendLine($"- {ReportContextFormatter.FormatMissingEligibilityExplanation(assurance.CertificateEligibility.Status)}");
        }
        sb.AppendLine();

        var claims = assurance.Claims
            .OrderBy(claim => claim.Dimension)
            .ThenBy(claim => claim.ClaimId, StringComparer.Ordinal)
            .ToList();
        if (claims.Count == 0)
        {
            sb.AppendLine("No claims recorded.");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("### Recorded Claims");
        sb.AppendLine();
        foreach (var claim in claims)
        {
            sb.AppendLine($"#### {EscapeMarkdownText(claim.Subject)}");
            sb.AppendLine();
            sb.AppendLine($"{EscapeMarkdownText(claim.Summary)}");
            sb.AppendLine();
            sb.AppendLine($"- Claim ID: `{EscapeInlineCode(claim.ClaimId)}`");
            sb.AppendLine($"- Outcome: **{claim.Outcome}**; dimension: {claim.Dimension}; requirement: {claim.RequirementLevel}");
            sb.AppendLine($"- Authority: {claim.Authority}; recorded confidence: {claim.Confidence}");
            sb.AppendLine($"- Applicability: {claim.Applicability}; {EscapeMarkdownText(claim.ApplicabilityReason ?? "No reason recorded.")}");
            sb.AppendLine($"- Source revision: `{EscapeInlineCode(claim.Source.Revision)}`; source: `{EscapeInlineCode(claim.Source.Uri ?? "Not recorded")}`");
            sb.AppendLine($"- Recorded correction: {EscapeMarkdownText(claim.Remediation ?? "Not recorded.")}");
            if (claim.EvidenceIds.Count == 0) sb.AppendLine("- Evidence references: none recorded.");
            foreach (var evidenceId in claim.EvidenceIds)
                sb.AppendLine($"- Evidence reference: `{EscapeInlineCode(evidenceId)}`");
            sb.AppendLine();
        }
        sb.AppendLine();
    }

    private static void AppendOperationalMetricsSection(
        StringBuilder sb,
        ValidationOperationalMetrics? metrics,
        ref int sectionNumber)
    {
        if (metrics == null)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Validator Operations");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value |");
        sb.AppendLine("| :--- | :--- | ");
        sb.AppendLine($"| Total run wall time | {metrics.TotalRunDurationMs:F1} ms |");
        sb.AppendLine($"| Deterministic validator overhead | {metrics.ValidatorOverheadMs:F1} ms |");
        sb.AppendLine($"| Requests started / completed / failed | {metrics.RequestsStarted} / {metrics.RequestsCompleted} / {metrics.RequestsFailed} |");
        sb.AppendLine($"| Retained latency / queue samples | {metrics.TargetLatencySampleCount} / {metrics.QueueTimeSampleCount} |");
        sb.AppendLine($"| Latency sample window | {ReportContextFormatter.FormatMetricWindow(metrics.TargetLatencyWindow)} |");
        sb.AppendLine($"| Queue sample window | {ReportContextFormatter.FormatMetricWindow(metrics.QueueTimeWindow)} |");
        if (metrics.ValidatorProcessResources is { } resources)
        {
            sb.AppendLine($"| Validator process CPU time | {ReportContextFormatter.FormatOperationalMetric(resources.ProcessorTimeDeltaMs, true, "F1", "ms")} |");
            sb.AppendLine($"| Validator process working set (start / end) | {ReportContextFormatter.FormatOperationalMetric(resources.WorkingSetStartBytes, true, "F0", "bytes")} / {ReportContextFormatter.FormatOperationalMetric(resources.WorkingSetEndBytes, true, "F0", "bytes")} |");
            sb.AppendLine("| Resource observation scope | Concurrent process activity included; not target-server telemetry |");
        }
        sb.AppendLine($"| Evidence coverage | {metrics.EvidenceCoverageRatio:P1} |");
        sb.AppendLine();
        sb.AppendLine("### Stage And Rule Timings");
        sb.AppendLine();
        sb.AppendLine("| Stage | Duration |");
        sb.AppendLine("| :--- | ---: |");
        foreach (var stage in metrics.StageDurationMs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            sb.AppendLine($"| `{EscapeTableCell(stage.Key)}` | {stage.Value:F3} ms |");
        }
        sb.AppendLine();
    }

    private void AppendPriorityFindingsSection(StringBuilder sb, ValidationResult result, ref int sectionNumber)
    {
        var keyFindings = ExecutiveFindingSummaryBuilder.BuildPriorityFindings(result);
        if (keyFindings.Count == 0)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Priority Findings");
        sb.AppendLine();
        sb.AppendLine("These are the highest-signal outcomes from this validation run.");
        sb.AppendLine($"> **Authority legend:** {ValidationAuthorityHierarchy.Legend}");
        sb.AppendLine();
        foreach (var finding in keyFindings)
        {
            sb.AppendLine($"- {finding}");
        }
        sb.AppendLine();
    }

    private void AppendActionHintsSection(StringBuilder sb, IReadOnlyList<string> actionHints, ref int sectionNumber)
    {
        if (actionHints.Count == 0)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Action Hints");
        sb.AppendLine();
        sb.AppendLine("Compact next-step guidance derived from the highest-signal evidence in this run.");
        sb.AppendLine();
        foreach (var hint in actionHints)
        {
            sb.AppendLine($"- {hint}");
        }
        sb.AppendLine();
    }

    private void AppendRemediationOrderSection(StringBuilder sb, IReadOnlyList<RemediationOrderGroup> remediationOrder, bool followUpOnly, ref int sectionNumber)
    {
        if (remediationOrder.Count == 0)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Recommended Remediation Order");
        sb.AppendLine();
        sb.AppendLine(followUpOnly ? RemediationOrderBuilder.FollowUpNotice
            : "Fix blocking dependencies in this order so later validation evidence becomes trustworthy instead of merely quieter.");
        sb.AppendLine();

        foreach (var group in remediationOrder)
        {
            sb.AppendLine($"### Priority {group.Priority}: {group.Title}");
            sb.AppendLine();
            sb.AppendLine($"**Impact after fix:** {group.Impact}");
            sb.AppendLine();
            sb.AppendLine("| Issue | Fix | Component | Evidence |");
            sb.AppendLine("| :--- | :--- | :--- | :--- |");
            foreach (var item in group.Items)
            {
                sb.AppendLine($"| {EscapeTableCell(item.Issue)} | {EscapeTableCell(item.Remediation)} | `{EscapeTableCell(item.Component)}` | {EscapeTableCell(item.Authority)} · `{EscapeTableCell(item.Evidence)}` · {EscapeTableCell(item.Severity)} |");
            }
            sb.AppendLine();
        }
    }

    private static void AppendPerformanceCalibrationOverrides(StringBuilder sb, IReadOnlyList<PerformanceCalibrationOverride> overrides)
    {
        if (overrides.Count == 0)
        {
            return;
        }

        sb.AppendLine("### Calibration Override Audit");
        sb.AppendLine();
        sb.AppendLine("| Rule | Affected Tests | Status | Score | Severity | Deterministic Verdict | Reason |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- | :--- |");
        foreach (var overrideRecord in overrides)
        {
            var affectedTests = overrideRecord.AffectedTests.Count > 0 ? string.Join(", ", overrideRecord.AffectedTests) : "-";
            sb.AppendLine($"| `{EscapeTableCell(overrideRecord.RuleId)}` | {EscapeTableCell(affectedTests)} | `{overrideRecord.BeforeStatus}` -> `{overrideRecord.AfterStatus}` | {overrideRecord.BeforeScore:F1} -> {overrideRecord.AfterScore:F1} | `{overrideRecord.BeforeSeverity}` -> `{overrideRecord.AfterSeverity}` | {(overrideRecord.ChangedDeterministicVerdict ? "Changed" : "Preserved")} | {EscapeTableCell(overrideRecord.Reason)} |");
        }
        sb.AppendLine();

        sb.AppendLine("| Rule | Inputs |");
        sb.AppendLine("| :--- | :--- |");
        foreach (var overrideRecord in overrides)
        {
            var inputs = overrideRecord.Inputs.Count > 0
                ? string.Join("; ", overrideRecord.Inputs.Select(input => $"{input.Key}={input.Value}"))
                : "-";
            sb.AppendLine($"| `{EscapeTableCell(overrideRecord.RuleId)}` | {EscapeTableCell(inputs)} |");
        }
        sb.AppendLine();
    }

    private static string FormatProfileLabel(ValidationResult result)
    {
        if (result.ServerProfile == McpServerProfile.Unspecified)
        {
            return "unspecified";
        }

        var profile = result.ServerProfile.ToString();
        var sourceSuffix = result.ServerProfileSource != ServerProfileSource.Unknown
            ? $" ({result.ServerProfileSource})"
            : string.Empty;

        return profile + sourceSuffix;
    }

    private static string FormatVerdictLabel(ValidationVerdict verdict)
    {
        return verdict switch
        {
            ValidationVerdict.Trusted => "Trusted",
            ValidationVerdict.ConditionallyAcceptable => "Conditionally Acceptable",
            ValidationVerdict.ReviewRequired => "Review Required",
            ValidationVerdict.Reject => "Reject",
            _ => "Unknown"
        };
    }

    private static string FormatGateLabel(GateOutcome gate)
    {
        return gate switch
        {
            GateOutcome.Reject => "Reject",
            GateOutcome.ReviewRequired => "Review Required",
            GateOutcome.CoverageDebt => "Coverage Debt",
            _ => "Note"
        };
    }

    private static string FormatDecisionEvidence(DecisionRecord decision)
    {
        var parts = new List<string>();
        var evidenceIds = decision.RelatedEvidenceIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();

        if (evidenceIds.Count > 0)
        {
            parts.Add("IDs " + string.Join(", ", evidenceIds.Select(id => $"`{EscapeInline(id)}`")));
        }

        var preview = decision.EvidenceReferences
            .Select(reference => reference.RedactedPayloadPreview)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (!string.IsNullOrWhiteSpace(preview))
        {
            parts.Add($"preview: {EscapeInline(preview)}");
        }

        var specReference = decision.SpecReference ?? decision.EvidenceReferences
            .Select(reference => reference.SpecReference)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (!string.IsNullOrWhiteSpace(specReference))
        {
            parts.Add($"spec: {EscapeInline(specReference)}");
        }

        var remediation = decision.EvidenceReferences
            .Select(reference => reference.Remediation)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (!string.IsNullOrWhiteSpace(remediation))
        {
            parts.Add($"remediation: {EscapeInline(remediation)}");
        }

        return string.Join("; ", parts);
    }

    private static string EscapeInline(string value)
    {
        return value.Replace('`', '\'').Replace("\r", " ").Replace("\n", " ").Trim();
    }

    private static void AppendAiSafetyControlEvidence(StringBuilder sb, ToolTestResult tools)
    {
        if (tools.AiSafetyControlEvidence.Count == 0)
        {
            return;
        }

        sb.AppendLine("### AI Safety Control Evidence");
        sb.AppendLine();
        sb.AppendLine("This table separates server-declared tool metadata from host-side controls that the validator cannot directly observe.");
        sb.AppendLine();
        sb.AppendLine("| Control | Declared | Missing | Not Observable | Not Applicable | Representative Note |");
        sb.AppendLine("| :--- | ---: | ---: | ---: | ---: | :--- |");

        foreach (var group in tools.AiSafetyControlEvidence
                     .GroupBy(item => item.ControlKind)
                     .OrderBy(group => group.Key))
        {
            var entries = group.ToList();
            var representative = entries.FirstOrDefault(item => item.Status == AiSafetyControlStatus.Missing)
                                 ?? entries.FirstOrDefault(item => item.Status == AiSafetyControlStatus.NotObservable)
                                 ?? entries.FirstOrDefault();
            sb.AppendLine($"| {FormatControlKind(group.Key)} | {CountStatus(entries, AiSafetyControlStatus.Declared)} | {CountStatus(entries, AiSafetyControlStatus.Missing)} | {CountStatus(entries, AiSafetyControlStatus.NotObservable)} | {CountStatus(entries, AiSafetyControlStatus.NotApplicable)} | {EscapeTableCell(representative?.Summary ?? "-")} |");
        }

        sb.AppendLine();
    }

    private static int CountStatus(IEnumerable<AiSafetyControlEvidence> evidence, AiSafetyControlStatus status)
    {
        return evidence.Count(item => item.Status == status);
    }

    private static string FormatControlKind(AiSafetyControlKind controlKind)
    {
        return controlKind switch
        {
            AiSafetyControlKind.UserConfirmation => "User confirmation",
            AiSafetyControlKind.AuditTrail => "Audit trail",
            AiSafetyControlKind.DataSharingDisclosure => "Data-sharing disclosure",
            AiSafetyControlKind.DestructiveActionConfirmation => "Destructive-action confirmation",
            AiSafetyControlKind.HostServerResponsibilitySplit => "Host/server responsibility split",
            _ => controlKind.ToString()
        };
    }

    private static string FormatProbeContexts(IReadOnlyList<ProbeContext>? probeContexts)
    {
        var probe = probeContexts?.FirstOrDefault();
        if (probe == null)
        {
            return "-";
        }

        var method = string.IsNullOrWhiteSpace(probe.Method) ? "probe" : probe.Method;
        var transport = string.IsNullOrWhiteSpace(probe.Transport) ? "unknown" : probe.Transport;
        var statusCode = probe.StatusCode.HasValue
            ? $" HTTP {probe.StatusCode.Value.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;
        var suffix = probeContexts!.Count > 1 ? $" (+{probeContexts.Count - 1})" : string.Empty;

        return $"`{method}`/{transport}: {probe.ResponseClassification}{statusCode}; auth {probe.AuthStatus}{suffix}";
    }

    private static ValidationProducerInfo ResolveProducer(ValidationResult result)
    {
        var defaults = ValidationProducerInfo.CreateDefault();
        var producer = result.Producer ?? defaults;

        producer.Name = string.IsNullOrWhiteSpace(producer.Name) ? defaults.Name : producer.Name;
        producer.PackageId = string.IsNullOrWhiteSpace(producer.PackageId) ? defaults.PackageId : producer.PackageId;
        producer.RepositoryUrl = string.IsNullOrWhiteSpace(producer.RepositoryUrl) ? defaults.RepositoryUrl : producer.RepositoryUrl;
        producer.PackageUrl = string.IsNullOrWhiteSpace(producer.PackageUrl) ? defaults.PackageUrl : producer.PackageUrl;
        return producer;
    }

    private static EvidenceCoverageSummary ResolveEvidenceSummary(ValidationResult result)
    {
        return result.Assurance.EvidenceSummary;
    }

    private void AppendBootstrapSection(StringBuilder sb, ValidationResult result, HealthCheckResult? bootstrapHealth, ref int sectionNumber)
    {
        if (bootstrapHealth == null)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Connectivity & Session Bootstrap");
        sb.AppendLine();
        sb.AppendLine("This section explains how the validator established initial connectivity and whether validation started from a clean protocol bootstrap or a deferred advisory state.");
        sb.AppendLine();
        sb.AppendLine("| Bootstrap Signal | Value |");
        sb.AppendLine("| :--- | :--- |");
        sb.AppendLine($"| **Bootstrap State** | {FormatHealthDispositionLabel(bootstrapHealth)} |");
        sb.AppendLine($"| **Validation Proceeded Under Deferment** | {FormatDeferredValidationLabel(bootstrapHealth)} |");
        sb.AppendLine($"| **Protocol Bootstrap** | {FormatBootstrapOutcomeLabel(bootstrapHealth)} |");

        if (bootstrapHealth.InitializationDetails?.Transport.StatusCode is int statusCode)
        {
            sb.AppendLine($"| **Bootstrap HTTP Status** | `HTTP {statusCode}` |");
        }

        if (bootstrapHealth.ResponseTimeMs > 0)
        {
            sb.AppendLine($"| **Bootstrap Duration** | {bootstrapHealth.ResponseTimeMs:F1} ms |");
        }

        var effectiveProtocolVersion = result.ProtocolVersion ?? bootstrapHealth.ProtocolVersion;
        if (!string.IsNullOrWhiteSpace(effectiveProtocolVersion) && !string.Equals(effectiveProtocolVersion, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"| **Negotiated Protocol** | `{effectiveProtocolVersion}` |");
        }

        if (!string.IsNullOrWhiteSpace(bootstrapHealth.ServerVersion) && !string.Equals(bootstrapHealth.ServerVersion, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"| **Observed Server Version** | `{bootstrapHealth.ServerVersion}` |");
        }

        sb.AppendLine($"| **Server Profile Resolution** | `{FormatProfileLabel(result)}` |");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(bootstrapHealth.ErrorMessage))
        {
            sb.AppendLine($"> **Bootstrap Note:** {bootstrapHealth.ErrorMessage}");
            sb.AppendLine();
        }

        sb.AppendLine(GetBootstrapNarrative(bootstrapHealth));
        sb.AppendLine();
    }

    private void AppendCapabilitySnapshotSection(StringBuilder sb, ValidationResult result, ref int sectionNumber)
    {
        if (result.CapabilitySnapshot?.Payload is not CapabilitySummary snapshot)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Capability Snapshot");
        sb.AppendLine();
        sb.AppendLine("| Probe | Discovered | HTTP Status | Duration | Result |");
        sb.AppendLine("| :--- | :---: | :---: | :---: | :--- |");

        var toolResult = FormatProbeResult(snapshot.ToolListingSucceeded, snapshot.ToolListResponse?.StatusCode ?? 0, "Listed");
        if (!string.IsNullOrWhiteSpace(snapshot.FirstToolName) && snapshot.ToolInvocationAttempted)
        {
            var callIcon = snapshot.ToolInvocationSucceeded ? "✅" : "⚠️";
            toolResult += $"<br/>Call {callIcon}";
        }

        sb.AppendLine($"| Tools/list | {snapshot.DiscoveredToolsCount} | {FormatHttpStatus(snapshot.ToolListResponse?.StatusCode)} | {FormatDuration(snapshot.ToolListDurationMs)} | {toolResult} |");
        sb.AppendLine($"| Resources/list | {snapshot.DiscoveredResourcesCount} | {FormatHttpStatus(snapshot.ResourceListResponse?.StatusCode)} | {FormatDuration(snapshot.ResourceListDurationMs)} | {FormatProbeResult(snapshot.ResourceListingSucceeded, snapshot.ResourceListResponse?.StatusCode ?? 0, "Listed")} |");
        sb.AppendLine($"| Prompts/list | {snapshot.DiscoveredPromptsCount} | {FormatHttpStatus(snapshot.PromptListResponse?.StatusCode)} | {FormatDuration(snapshot.PromptListDurationMs)} | {FormatProbeResult(snapshot.PromptListingSucceeded, snapshot.PromptListResponse?.StatusCode ?? 0, "Listed")} |");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(snapshot.FirstToolName))
        {
            sb.AppendLine($"- **First Tool Probed:** `{snapshot.FirstToolName}`");
        }

        sb.AppendLine();
    }

    private void AppendClientCompatibilitySection(StringBuilder sb, ValidationResult result, ref int sectionNumber)
    {
        if (result.ClientCompatibility?.Assessments.Count > 0 != true)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Client Profile Compatibility");
        sb.AppendLine();
        sb.AppendLine("Documented host-side compatibility assessments derived from the neutral validation evidence collected during this run.");
        sb.AppendLine();
        sb.AppendLine("| Client Profile | Status | Requirements | Documentation |");
        sb.AppendLine("| :--- | :--- | :--- | :--- |");

        foreach (var assessment in result.ClientCompatibility.Assessments)
        {
            var requirementSummary = $"{assessment.PassedRequirements} passed / {assessment.WarningRequirements} warnings / {assessment.FailedRequirements} failed";
            var documentation = string.IsNullOrWhiteSpace(assessment.DocumentationUrl)
                ? "-"
                : $"[Open documentation]({assessment.DocumentationUrl})";
            sb.AppendLine($"| **{assessment.DisplayName}** | {FormatClientCompatibilityStatus(assessment.Status)} | {requirementSummary} | {documentation} |");
        }

        sb.AppendLine();

        foreach (var assessment in result.ClientCompatibility.Assessments)
        {
            sb.AppendLine($"### {assessment.DisplayName}");
            sb.AppendLine();
            sb.AppendLine($"**Status:** {FormatClientCompatibilityStatus(assessment.Status)}");
            sb.AppendLine();
            sb.AppendLine($"{assessment.Summary}");
            sb.AppendLine();

            var noteworthyRequirements = assessment.Requirements
                .Where(requirement => requirement.Outcome is ClientProfileRequirementOutcome.Warning or ClientProfileRequirementOutcome.Failed)
                .ToList();

            if (noteworthyRequirements.Count == 0)
            {
                sb.AppendLine("- No client-specific compatibility gaps were detected.");
                sb.AppendLine();
                continue;
            }

            sb.AppendLine("| Requirement | Level | Outcome | Rule IDs | Affected Components | Details |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");
            foreach (var requirement in noteworthyRequirements)
            {
                var ruleIds = requirement.RuleIds.Count > 0
                    ? string.Join(", ", requirement.RuleIds.Select(id => $"`{id}`"))
                    : "-";
                var components = requirement.ExampleComponents.Count > 0
                    ? string.Join(", ", requirement.ExampleComponents.Select(c => $"`{c}`"))
                    : "-";

                sb.AppendLine($"| {EscapeTableCell(requirement.Title)} | {requirement.Level} | {FormatRequirementOutcome(requirement.Outcome)} | {ruleIds} | {components} | {EscapeTableCell(requirement.Summary)} |");
            }

            sb.AppendLine();

            // Remediation guidance for failed/warning requirements
            var requirementsWithRemediation = noteworthyRequirements
                .Where(requirement => !string.IsNullOrWhiteSpace(requirement.Recommendation))
                .ToList();

            if (requirementsWithRemediation.Count > 0)
            {
                sb.AppendLine("#### Remediation");
                sb.AppendLine();
                foreach (var requirement in requirementsWithRemediation)
                {
                    var outcomeIcon = requirement.Outcome == ClientProfileRequirementOutcome.Failed ? "❌" : "⚠️";
                    sb.AppendLine($"- {outcomeIcon} **{EscapeTableCell(requirement.Title)}:** {EscapeTableCell(requirement.Recommendation!)}");
                }
                sb.AppendLine();
            }
        }
    }

    private void AppendValidationEnvelopeSection(StringBuilder sb, ValidationResult result, ref int sectionNumber)
    {
        var hasLayers = result.Assessments.Layers.Count > 0;
        var hasScenarios = result.Assessments.Scenarios.Count > 0;
        var hasCoverage = result.Evidence.Coverage.Count > 0;
        var hasAppliedPacks = result.Evidence.AppliedPacks.Count > 0;
        var hasObservations = result.Evidence.Observations.Count > 0;

        if (!hasLayers && !hasScenarios && !hasCoverage && !hasAppliedPacks && !hasObservations)
        {
            return;
        }

        sb.AppendLine($"## {sectionNumber++}. Validation Envelope");
        sb.AppendLine();
        sb.AppendLine("This section exposes the structured validation envelope used for layered reporting, coverage tracking, and pack provenance.");
        sb.AppendLine();

        if (hasLayers)
        {
            sb.AppendLine("### Assessment Layers");
            sb.AppendLine();
            sb.AppendLine("| Layer | Status | Findings | Summary |");
            sb.AppendLine("| :--- | :--- | :---: | :--- |");
            foreach (var layer in result.Assessments.Layers)
            {
                sb.AppendLine($"| `{layer.LayerId}` | {GetStatusIcon(layer.Status)} {layer.Status} | {layer.Findings.Count} | {EscapeTableCell(layer.Summary ?? "-")} |");
            }
            sb.AppendLine();
        }

        if (hasScenarios)
        {
            sb.AppendLine("### Scenario Outcomes");
            sb.AppendLine();
            sb.AppendLine("| Scenario | Status | Findings | Summary |");
            sb.AppendLine("| :--- | :--- | :---: | :--- |");
            foreach (var scenario in result.Assessments.Scenarios)
            {
                sb.AppendLine($"| `{scenario.ScenarioId}` | {GetStatusIcon(scenario.Status)} {scenario.Status} | {scenario.Findings.Count} | {EscapeTableCell(scenario.Summary ?? "-")} |");
            }
            sb.AppendLine();
        }

        if (hasCoverage)
        {
            var evidenceSummary = ResolveEvidenceSummary(result);
            sb.AppendLine("### Evidence Confidence");
            sb.AppendLine();
            sb.AppendLine("Score reflects observed behavior. Evidence coverage and confidence describe how much of the enabled surface was actually assessed.");
            sb.AppendLine();
            sb.AppendLine("| Metric | Value |");
            sb.AppendLine("| :--- | :---: |");
            sb.AppendLine($"| Evidence Coverage | {FormatPercent(evidenceSummary.EvidenceCoverageRatio, "F1")} |");
            sb.AppendLine($"| Evidence Confidence | {FormatPercent(evidenceSummary.EvidenceConfidenceRatio, "F1")} |");
            sb.AppendLine($"| Confidence Level | {evidenceSummary.ConfidenceLevel} |");
            sb.AppendLine($"| Authentication Required | {evidenceSummary.AuthRequired} |");
            sb.AppendLine($"| Inconclusive | {evidenceSummary.Inconclusive} |");
            sb.AppendLine($"| Blocked/Unavailable | {evidenceSummary.Blocked + evidenceSummary.Unavailable} |");
            sb.AppendLine();

            if (evidenceSummary.Categories.Count > 0)
            {
                sb.AppendLine("### Evidence Confidence By Layer");
                sb.AppendLine();
                sb.AppendLine("| Layer | Coverage | Confidence | Covered | Authentication Required | Inconclusive | Skipped | Blocked/Unavailable |");
                sb.AppendLine("| :--- | :---: | :---: | ---: | ---: | ---: | ---: | ---: |");
                foreach (var category in evidenceSummary.Categories)
                {
                    sb.AppendLine($"| `{category.LayerId}` | {FormatPercent(category.EvidenceCoverageRatio, "F1")} | {category.ConfidenceLevel} ({FormatPercent(category.EvidenceConfidenceRatio, "F1")}) | {category.Covered} | {category.AuthRequired} | {category.Inconclusive} | {category.Skipped} | {category.Blocked + category.Unavailable} |");
                }
                sb.AppendLine();
            }

            sb.AppendLine("### Coverage Declarations");
            sb.AppendLine();
            sb.AppendLine("| Layer | Scope | Status | Blocker | Confidence | Reason |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :---: | :--- |");
            foreach (var coverage in result.Evidence.Coverage)
            {
                sb.AppendLine($"| `{coverage.LayerId}` | `{coverage.Scope}` | `{coverage.Status}` ({coverage.Outcome}) | `{coverage.Blocker}` | {coverage.Confidence} | {EscapeTableCell(coverage.Reason ?? "-")} |");
                sb.AppendLine($"| | | Observed: {coverage.ObservedOutcome?.ToString() ?? "Not recorded"} | Lane: {coverage.Lane?.ToString() ?? "Not recorded"} | Origin: {coverage.Origin?.ToString() ?? "Not recorded"} | |");
            }
            sb.AppendLine();
        }

        if (hasAppliedPacks)
        {
            sb.AppendLine("### Applied Validation Packs");
            sb.AppendLine();
            foreach (var pack in result.Evidence.AppliedPacks)
            {
                sb.AppendLine($"- **{EscapeTableCell(pack.DisplayName)}** — `{pack.Key}` · revision `{pack.Revision}` · {pack.Kind} · {pack.Stability}");
            }
            sb.AppendLine();
        }

        if (hasObservations)
        {
            sb.AppendLine("### Recorded Observations");
            sb.AppendLine();
            sb.AppendLine("| Observation | Layer | Component | Kind | Preview |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");
            foreach (var observation in result.Evidence.Observations)
            {
                sb.AppendLine($"| `{observation.Id}` | `{observation.LayerId}` | `{observation.Component}` | `{observation.ObservationKind}` | {EscapeTableCell(observation.RedactedPayloadPreview ?? "-")} |");
            }
            sb.AppendLine();
        }
    }

    private void AddMatrixRow(StringBuilder sb, string category, TestStatus? status, double? score, int? issues, string? scoreOverride = null)
    {
        if (status == null) return;

        var statusStr = status == TestStatus.Skipped ? "Skipped" : status.ToString();
        var scoreStr = status == TestStatus.Skipped ? "-" : scoreOverride ?? $"{score:F1}%";
        var issuesStr = issues.HasValue && issues > 0 ? $"**{issues}**" : "-";
        var icon = GetStatusIcon(status.Value);

        sb.AppendLine($"| {category} | {icon} {statusStr} | {scoreStr} | {issuesStr} |");
    }

    private static string? FormatPerformanceMatrixScore(PerformanceTestResult? performance)
    {
        if (performance == null || performance.Status == TestStatus.Skipped)
        {
            return null;
        }

        return PerformanceMeasurementEvaluator.HasObservedMetrics(performance)
            ? null
            : "Unavailable";
    }

    private static int GetProtocolIssueCount(ComplianceTestResult? result)
    {
        if (result == null)
        {
            return 0;
        }

        return (result.Violations?.Count ?? 0) + (result.CriticalErrors?.Count ?? 0);
    }

    private string GetStatusIcon(ValidationStatus status) => status switch
    {
        ValidationStatus.Passed => "✅",
        ValidationStatus.Failed => "❌",
        _ => "ℹ️"
    };

    private string GetStatusIcon(TestStatus status) => status switch
    {
        TestStatus.Passed => "✅",
        TestStatus.Failed => "❌",
        TestStatus.Skipped => "➖",
        _ => "ℹ️"
    };

    private string GetPerformanceVerdict(double latency)
    {
        if (latency < 100) return "🚀 Excellent";
        if (latency < 500) return "✅ Good";
        if (latency < 1000) return "⚠️ Acceptable";
        return "❌ Slow";
    }

    private string FormatProbeResult(bool succeeded, string successText, string failureText = "Failed")
    {
        return succeeded
            ? $"{GetStatusIcon(ValidationStatus.Passed)} {successText}"
            : $"{GetStatusIcon(ValidationStatus.Failed)} {failureText}";
    }

    private string FormatProbeResult(bool succeeded, int statusCode, string successText)
    {
        if (succeeded) return $"{GetStatusIcon(ValidationStatus.Passed)} {successText}";
        if (statusCode == 401 || statusCode == 403) return "🔒 Authentication Required";
        return $"{GetStatusIcon(ValidationStatus.Failed)} Failed";
    }

    private static string FormatDuration(double durationMs)
    {
        return durationMs > 0 ? $"{durationMs:F1} ms" : "-";
    }

    private static string FormatHttpStatus(int? statusCode)
    {
        return statusCode.HasValue ? $"HTTP {statusCode}" : "Not available";
    }

    private static string FormatCoverage(int affectedComponents, int totalComponents)
    {
        if (affectedComponents <= 0)
        {
            return "0";
        }

        if (totalComponents <= 0)
        {
            return affectedComponents.ToString();
        }

        var percentage = ValidationFindingAggregator.CalculateCoverageRatio(affectedComponents, totalComponents) * 100;
        return $"{affectedComponents}/{totalComponents} ({percentage.ToString("0", CultureInfo.InvariantCulture)}%)";
    }

    private static string FormatPercent(double ratio, string format)
    {
        return $"{(ratio * 100).ToString(format, CultureInfo.InvariantCulture)}%";
    }

    private static string FormatAuthorityCoverage(int affectedComponents, int totalComponents)
    {
        if (totalComponents > 0)
        {
            var percentage = ValidationFindingAggregator.CalculateCoverageRatio(affectedComponents, totalComponents) * 100;
            return $"{affectedComponents}/{totalComponents} ({percentage.ToString("0", CultureInfo.InvariantCulture)}%)";
        }

        return affectedComponents.ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatAuthorityLabel(string authority)
    {
        if (string.IsNullOrWhiteSpace(authority))
        {
            return "Unspecified";
        }

        return char.ToUpperInvariant(authority[0]) + authority[1..].ToLowerInvariant();
    }

    private static string FormatFindingSeverity(ValidationFindingSeverity? severity)
    {
        if (severity == null)
        {
            return "-";
        }

        return ReportSeverityNormalizer.From(severity.Value) switch
        {
            ReportSeverity.Critical => "🔴 Critical",
            ReportSeverity.High => "🟠 High",
            ReportSeverity.Medium => "🟡 Medium",
            ReportSeverity.Low => "🔵 Low",
            _ => "⚪ Info"
        };
    }

    private static string FormatClientCompatibilityStatus(ClientProfileCompatibilityStatus status) => status switch
    {
        ClientProfileCompatibilityStatus.Compatible => "✅ Compatible",
        ClientProfileCompatibilityStatus.CompatibleWithWarnings => "⚠️ Compatible with warnings",
        ClientProfileCompatibilityStatus.Incompatible => "❌ Incompatible",
        _ => "ℹ️ Unknown"
    };

    private static string FormatRequirementOutcome(ClientProfileRequirementOutcome outcome) => outcome switch
    {
        ClientProfileRequirementOutcome.Satisfied => "✅ Satisfied",
        ClientProfileRequirementOutcome.Warning => "⚠️ Warning",
        ClientProfileRequirementOutcome.Failed => "❌ Failed",
        ClientProfileRequirementOutcome.NotApplicable => "➖ Not applicable",
        _ => "ℹ️ Unknown"
    };

    private static string BuildToolCatalogApplicabilityNote(ToolTestResult result)
    {
        if (IsNotAdvertised(result.Message) || result.Issues.Any(IsNotAdvertised))
        {
            return "Tools capability was not advertised during initialize; tools/list and tools/call probes were skipped; no tool executions were required.";
        }

        return result.ToolsDiscovered == 0
            ? "Tools capability was advertised, but tools/list returned an empty catalog; no tool executions were required."
            : "Tool catalog details were unavailable for this report.";
    }

    private static string BuildResourceCatalogApplicabilityNote(ResourceTestResult result)
    {
        if (IsNotAdvertised(result.Message) || result.Issues.Any(IsNotAdvertised))
        {
            return "Resources capability was not advertised during initialize; resources/list and resources/read probes were skipped; no resource reads were required.";
        }

        return result.ResourcesDiscovered == 0
            ? "Resources capability was advertised, but resources/list returned an empty catalog; no resource reads were required."
            : "Resource catalog details were unavailable for this report.";
    }

    private static string BuildPromptCatalogApplicabilityNote(PromptTestResult result)
    {
        if (IsNotAdvertised(result.Message) || result.Issues.Any(IsNotAdvertised))
        {
            return "Prompts capability was not advertised during initialize; prompts/list and prompts/get probes were skipped; no prompt executions were required.";
        }

        return result.PromptsDiscovered == 0
            ? "Prompts capability was advertised, but prompts/list returned an empty catalog; no prompt executions were required."
            : "Prompt catalog details were unavailable for this report.";
    }

    private static bool IsNotAdvertised(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (value.Contains("not advertised", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("does not advertise", StringComparison.OrdinalIgnoreCase));

    private static void AppendSurfaceIssues(StringBuilder sb, IReadOnlyCollection<string> issues)
    {
        if (issues.Count == 0)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine("**Surface Notes:**");
        foreach (var issue in issues)
        {
            sb.AppendLine($"- {issue}");
        }
    }

    private static string EscapeTableCell(string value)
    {
        return EscapeMarkdownText(value).Replace("|", "\\|", StringComparison.Ordinal);
    }

    private static string EscapeMarkdownText(string? value) =>
        (value ?? string.Empty).Replace("\n", " ", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal);

    private static bool ShouldIncludeDetailedSections(ValidationResult result)
    {
        return result.ValidationConfig.Reporting.IncludesDetailedSections();
    }

    private static void AppendToolMetadataCompletenessMatrix(StringBuilder sb, List<IndividualToolResult> toolResults)
    {
        sb.AppendLine("### Tool Metadata Completeness");
        sb.AppendLine();
        sb.AppendLine("Explicit annotation coverage across the discovered tool catalog. MCP protocol defaults still apply when optional behavioral annotations are omitted.");
        sb.AppendLine();
        sb.AppendLine("| Tool | title | description | readOnlyHint | destructiveHint | openWorldHint | idempotentHint |");
        sb.AppendLine("| :--- | :---: | :---: | :---: | :---: | :---: | :---: |");

        foreach (var tool in toolResults)
        {
            var title = !string.IsNullOrWhiteSpace(tool.DisplayTitle) ? "✅" : "❌";
            var description = !string.IsNullOrWhiteSpace(tool.Description) ? "✅" : "❌";
            var readOnly = tool.ReadOnlyHint.HasValue ? "✅" : "❌";
            var destructive = tool.DestructiveHint.HasValue ? "✅" : "❌";
            var openWorld = tool.OpenWorldHint.HasValue ? "✅" : "❌";
            var idempotent = tool.IdempotentHint.HasValue ? "✅" : "❌";
            sb.AppendLine($"| `{tool.ToolName}` | {title} | {description} | {readOnly} | {destructive} | {openWorld} | {idempotent} |");
        }

        // Summary row
        var total = toolResults.Count;
        if (total > 0)
        {
            var titleCount = toolResults.Count(t => !string.IsNullOrWhiteSpace(t.DisplayTitle));
            var descCount = toolResults.Count(t => !string.IsNullOrWhiteSpace(t.Description));
            var roCount = toolResults.Count(t => t.ReadOnlyHint.HasValue);
            var destCount = toolResults.Count(t => t.DestructiveHint.HasValue);
            var owCount = toolResults.Count(t => t.OpenWorldHint.HasValue);
            var idempCount = toolResults.Count(t => t.IdempotentHint.HasValue);
            sb.AppendLine($"| **Coverage** | **{titleCount}/{total}** | **{descCount}/{total}** | **{roCount}/{total}** | **{destCount}/{total}** | **{owCount}/{total}** | **{idempCount}/{total}** |");
        }

        sb.AppendLine();
    }

    private static HealthCheckResult? ResolveBootstrapHealth(ValidationResult result)
    {
        if (result.BootstrapHealth != null)
        {
            return result.BootstrapHealth;
        }

        if (result.InitializationHandshake == null)
        {
            return null;
        }

        return new HealthCheckResult
        {
            IsHealthy = result.InitializationHandshake.IsSuccessful,
            Disposition = ValidationReliability.ClassifyHealthCheck(result.InitializationHandshake),
            ResponseTimeMs = result.InitializationHandshake.Transport.Duration.TotalMilliseconds,
            ServerVersion = result.InitializationHandshake.Payload?.ServerInfo?.Version,
            ProtocolVersion = result.InitializationHandshake.Payload?.ProtocolVersion,
            ErrorMessage = result.InitializationHandshake.IsSuccessful ? null : result.InitializationHandshake.Error,
            InitializationDetails = result.InitializationHandshake
        };
    }

    private static string FormatHealthDispositionLabel(HealthCheckResult bootstrapHealth) => bootstrapHealth.Disposition switch
    {
        HealthCheckDisposition.Healthy => "✅ Healthy",
        HealthCheckDisposition.Protected => "🔒 Reachable (Protected)",
        HealthCheckDisposition.TransientFailure => "⚠️ Transient Failure",
        HealthCheckDisposition.Inconclusive => "ℹ️ Inconclusive",
        HealthCheckDisposition.Unhealthy => "❌ Unhealthy",
        _ => bootstrapHealth.IsHealthy ? "✅ Healthy" : "ℹ️ Unknown"
    };

    private static string FormatDeferredValidationLabel(HealthCheckResult bootstrapHealth)
    {
        if (bootstrapHealth.AllowsDeferredValidation && !bootstrapHealth.IsHealthy)
        {
            return "Yes — validation continued with a calibrated advisory bootstrap state.";
        }

        return "No — validation started from a clean bootstrap state.";
    }

    private static string FormatBootstrapOutcomeLabel(HealthCheckResult bootstrapHealth) => bootstrapHealth.Disposition switch
    {
        HealthCheckDisposition.Healthy => "✅ Protocol bootstrap succeeded.",
        HealthCheckDisposition.Protected => "🔒 Protocol bootstrap confirmed a protected endpoint boundary.",
        HealthCheckDisposition.TransientFailure => "⚠️ Protocol bootstrap encountered a transient capacity or transport constraint.",
        HealthCheckDisposition.Inconclusive => "ℹ️ Protocol bootstrap responded, but could not fully establish readiness.",
        HealthCheckDisposition.Unhealthy => "❌ Protocol bootstrap failed definitively.",
        _ => bootstrapHealth.IsHealthy ? "✅ Protocol bootstrap succeeded." : "ℹ️ Protocol bootstrap outcome is unknown."
    };

    private static string GetBootstrapNarrative(HealthCheckResult bootstrapHealth) => bootstrapHealth.Disposition switch
    {
        HealthCheckDisposition.Healthy => "Validation began from a clean bootstrap with no deferred connectivity risk carried into later categories.",
        HealthCheckDisposition.Protected => "Validation continued because the endpoint was classified as protected rather than unreachable; later authenticated checks provide the authoritative evidence.",
        HealthCheckDisposition.TransientFailure => "Validation continued because the preflight issue matched a retry-worthy transient constraint rather than a hard endpoint failure.",
        HealthCheckDisposition.Inconclusive => "Validation continued with caution because the bootstrap handshake was inconclusive but not definitively unhealthy.",
        HealthCheckDisposition.Unhealthy => "Bootstrap did not establish a viable validation path; any subsequent output should be treated as partial evidence only.",
        _ => "Bootstrap disposition was not available."
    };
}
