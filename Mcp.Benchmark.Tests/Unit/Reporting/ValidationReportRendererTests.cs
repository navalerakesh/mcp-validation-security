using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Mcp.Benchmark.CLI.Utilities;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Tests.Fixtures;
using Mcp.Benchmark.Infrastructure.Services.Reporting;
using Xunit;

namespace Mcp.Benchmark.Tests.Unit.Reporting;

public class ValidationReportRendererTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordedPolicyBlocker_ShouldLeadUnrelatedCollectionAdviceWithoutReevaluation(bool regressionOnly)
    {
        var assertion = new AssuranceClaim
        {
            ClaimId = "owned-assertion", Subject = "get_counter", Dimension = AssuranceDimension.Operations,
            Authority = AssuranceAuthority.ProviderPolicy, RequirementLevel = AssuranceRequirementLevel.OperationalObjective,
            Source = new() { Revision = "fixture" },
            Outcome = AssuranceClaimOutcome.Violated, Summary = "Completed value differs from the private expectation.",
            Remediation = "Correct the target behavior and rerun the approved check.", EvidenceIds = ["owned-operation"]
        };
        var result = new ValidationResult
        {
            OverallStatus = ValidationStatus.Passed,
            Assurance = new()
            {
                Profile = AssuranceProfileCatalog.Inventory,
                CertificateEligibility = new() { ProfileId = "inventory", Status = CertificateEligibilityStatus.Ineligible },
                Claims = [new()
                {
                    ClaimId = "protocol-debt", Subject = "protocol", Dimension = AssuranceDimension.CoreProtocol,
                    Authority = AssuranceAuthority.ProviderPolicy, Outcome = AssuranceClaimOutcome.Incomplete,
                    Source = new() { Revision = "fixture" }, RequirementLevel = AssuranceRequirementLevel.Policy,
                    Summary = "Broader protocol evidence is missing."
                }, assertion]
            }
        };
        result.Run.TerminationOutcome = ValidationOutcome.Succeeded;
        if (regressionOnly)
            result.BaselineComparison = new()
            {
                ProfileId = "inventory", ProfileRevision = "fixture", IsComparable = true, IsRegression = true,
                NewNonSuccessClaims = [new(assertion.ClaimId, assertion.Dimension, assertion.Authority, assertion.Outcome, assertion.Subject)]
            };
        result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, new ValidationPolicyConfig { RegressionOnly = regressionOnly });
        var policyJson = JsonSerializer.Serialize(result.PolicyOutcome);
        var model = new ValidationHtmlReportDocumentFactory().Create(result, new(), false);
        model.PriorityActions.First().Item.ClaimId.Should().Be(assertion.ClaimId);
        model.DecisionReason.Should().Be(assertion.Summary);
        model.DecisionTitle.Should().Be("Inventory policy requirements not met");
        var markdown = new MarkdownReportGenerator().GenerateReport(result);
        markdown.IndexOf(assertion.Remediation, StringComparison.Ordinal)
            .Should().BeLessThan(markdown.IndexOf("Collect the missing admitted evidence", StringComparison.Ordinal));
        var html = _renderer.GenerateHtmlReport(result, new(), false);
        html.Should().Contain("owned-operation");
        JsonSerializer.Serialize(result.PolicyOutcome).Should().Be(policyJson);

        result.PolicyOutcome.BlockingClaimIds = null;
        var historical = new ValidationHtmlReportDocumentFactory().Create(result, new(), false);
        historical.RemediationOrder.Should().NotContain(group => group.Title == "Current policy blockers");
        result.PolicyOutcome.BlockingClaimIds.Should().BeNull("rendering must not reconstruct historical policy attribution");
    }

    [Fact]
    public void NativeAssessment_ShouldRetainRecordedScopeAcrossMachineFormatsWithoutRewritingNames()
    {
        var result = Services.NativeAssessmentEvaluatorTests.CompleteResult();
        result.Run.NativeScopeInventory = [new("owned", "schema")];
        result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome("owned", "schema", ValidationOutcome.Succeeded));
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Native);
        var renderer = new ValidationReportRenderer();
        var native = result.Assurance.Assessments.NativeAssessment!;
        using var sarif = JsonDocument.Parse(renderer.GenerateSarifReport(result));
        var properties = sarif.RootElement.GetProperty("runs")[0].GetProperty("invocations")[0].GetProperty("properties");
        properties.GetProperty("nativeAssessment").GetProperty("status").GetString().Should().Be("Satisfied");
        properties.GetProperty("nativeAssessment").GetProperty("scopes").EnumerateArray()
            .Should().Contain(item => item.GetProperty("scope").GetString() == "schema");
        var xml = System.Xml.Linq.XDocument.Parse(renderer.GenerateXmlReport(result, true));
        xml.Descendants("NativeAssessment").Single().Attribute("status")!.Value.Should().Be("Satisfied");
        var junit = System.Xml.Linq.XDocument.Parse(renderer.GenerateJunitReport(result));
        junit.Descendants("testcase").Should().Contain(item => item.Attribute("name")!.Value == NativeAssessment.ContractName);
        foreach (var id in native.RequiredScopes.SelectMany(scope => scope.EvidenceIds))
        {
            xml.Descendants("NativeAssessment").Single().Value.Should().Contain(id);
            junit.Descendants("testsuite").Single(item => item.Attribute("name")!.Value == "assurance-native").Value.Should().Contain(id);
        }
    }

    private readonly ValidationReportRenderer _renderer = new();

    [Fact]
    public void SarifReviewResults_ShouldNotAssignFailureSeverityToMissingEvidence()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        using var report = JsonDocument.Parse(_renderer.GenerateSarifReport(result));
        var results = report.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray().ToArray();

        results.Should().Contain(entry => entry.GetProperty("kind").GetString() != "fail");
        foreach (var entry in results.Where(entry => entry.GetProperty("kind").GetString() != "fail"))
            entry.GetProperty("level").GetString().Should().Be("none");
    }

    [Fact]
    public void JunitInventory_ShouldNotFailBecauseTheProfileDoesNotIssueCertificates()
    {
        var result = new ValidationResult
        {
            OverallStatus = ValidationStatus.Passed,
            Assurance = new AssuranceEvaluation
            {
                Profile = AssuranceProfileCatalog.Inventory,
                CertificateEligibility = new CertificateEligibilityAssessment
                {
                    ProfileId = "inventory", Status = CertificateEligibilityStatus.Ineligible,
                    Reasons = ["Inventory profile does not issue provider certificates."]
                }
            }
        };

        var report = XDocument.Parse(_renderer.GenerateJunitReport(result));
        var certificate = report.Descendants("testsuite").Single(suite => (string?)suite.Attribute("name") == "assurance-certificate");

        certificate.Descendants("failure").Should().BeEmpty();
        certificate.Descendants("skipped").Should().ContainSingle();
        report.Root!.Attribute("failures")!.Value.Should().Be("0");
        report.Root.Attribute("errors")!.Value.Should().Be("0");
    }

    [Fact]
    public void XmlAndMarkdown_ShouldPreserveClaimReferencesAndCoveredErrorOutcome()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.OverallStatus = ValidationStatus.Error;
        result.Evidence.Coverage.Add(new ValidationCoverageDeclaration
        {
            LayerId = "recorded-error-layer", Scope = "recorded-error-scope", Status = ValidationCoverageStatus.Covered,
            ObservedOutcome = ValidationOutcome.Error, Reason = "Synthetic validator observation."
        });

        var xml = XDocument.Parse(_renderer.GenerateXmlReport(result, verbose: false));
        var coverage = xml.Descendants("Declaration").Single(element => (string?)element.Attribute("scope") == "recorded-error-scope");
        coverage.Attribute("status")!.Value.Should().Be("Covered");
        coverage.Attribute("outcome")!.Value.Should().Be("Error");
        coverage.Attribute("observedOutcome")!.Value.Should().Be("Error");
        xml.Root!.Element("RunIntegrity")!.Element("RecommendedExitCode")!.Value.Should().Be("70");
        foreach (var claim in result.Assurance.Claims)
        {
            var element = xml.Descendants("Claim").Single(item => (string?)item.Attribute("id") == claim.ClaimId);
            element.Element("Source")!.Attribute("revision")!.Value.Should().Be(claim.Source.Revision);
            element.Element("EvidenceReferences")!.Elements("EvidenceId").Select(item => item.Value).Should().Equal(claim.EvidenceIds);
            element.Attribute("applicability")!.Value.Should().Be(claim.Applicability.ToString());
        }
        var markdown = new MarkdownReportGenerator().GenerateReport(result);
        markdown.Should().Contain("`recorded-error-scope` | `Covered` (Error)");
        markdown.Should().Contain("Observed: Error");
    }

    [Fact]
    public void Markdown_ShouldRetainAllCanonicalClaimsAndEvidenceWithoutInventingSuccess()
    {
        var result = new ValidationResult
        {
            OverallStatus = ValidationStatus.Cancelled,
            Assurance = new AssuranceEvaluation
            {
                Profile = AssuranceProfileCatalog.Inventory,
                CertificateEligibility = new CertificateEligibilityAssessment { ProfileId = "inventory", Status = CertificateEligibilityStatus.Ineligible },
                Claims = Enumerable.Range(0, 25).Select(index => new AssuranceClaim
                {
                    ClaimId = $"claim-{index:D2}", Subject = $"subject-{index}",
                    Outcome = index == 0 ? AssuranceClaimOutcome.Satisfied : index == 1 ? AssuranceClaimOutcome.NotApplicable : AssuranceClaimOutcome.Error,
                    Dimension = AssuranceDimension.CoreProtocol, RequirementLevel = AssuranceRequirementLevel.Must,
                    Authority = AssuranceAuthority.OfficialSpecification, Source = new AssuranceSourceReference { Revision = "fixture-revision" },
                    Summary = $"Summary {index}.", EvidenceIds = [$"evidence-{index:D2}"]
                }).ToArray()
            }
        };

        var report = new MarkdownReportGenerator().GenerateReport(result);

        foreach (var claim in result.Assurance.Claims)
        {
            report.Should().Contain($"#### {claim.Subject}");
            report.Should().Contain($"- Claim ID: `{claim.ClaimId}`");
            report.Should().Contain($"Evidence reference: `{claim.EvidenceIds[0]}`");
        }
        report.Should().Contain("| **Recommended Exit** | 124 |");
        report.Should().Contain("| **Run Termination** | Cancelled |");
        report.Should().Contain("No certificate-eligibility explanation was recorded for this profile.");
        report.Should().NotContain("All requirements for the selected assurance profile are satisfied.");
    }

    [Theory]
    [InlineData(ValidationStatus.Error, "error", "70")]
    [InlineData(ValidationStatus.Cancelled, "error", "124")]
    [InlineData(ValidationStatus.InProgress, "skipped", "1")]
    [InlineData(ValidationStatus.Passed, null, "1")]
    public void Junit_ShouldRetainRunIntegrityAndIndependentPolicy(ValidationStatus status, string? elementName, string expectedExit)
    {
        var result = new ValidationResult
        {
            OverallStatus = status,
            PolicyOutcome = new ValidationPolicyOutcome { Passed = false, RecommendedExitCode = 1, Summary = "Synthetic policy rejection." },
            Assurance = new AssuranceEvaluation
            {
                Profile = AssuranceProfileCatalog.Inventory,
                CertificateEligibility = new CertificateEligibilityAssessment
                {
                    ProfileId = "inventory", Status = CertificateEligibilityStatus.Ineligible
                }
            }
        };

        var report = XDocument.Parse(_renderer.GenerateJunitReport(result));
        var run = report.Root!.Elements("testsuite").Single(suite => (string?)suite.Attribute("name") == "run-integrity");
        var testCase = run.Element("testcase")!;

        if (elementName == null) testCase.Elements().Should().NotContain(element => element.Name == "error" || element.Name == "failure" || element.Name == "skipped");
        else testCase.Element(elementName).Should().NotBeNull();
        run.Element("properties")!.Elements("property").Single(property => (string?)property.Attribute("name") == "recommendedExitCode")
            .Attribute("value")!.Value.Should().Be(expectedExit);
        report.Root.Elements("testsuite").Single(suite => (string?)suite.Attribute("name") == "host-policy")
            .Descendants("failure").Should().ContainSingle();
    }

    [Theory]
    [InlineData(ValidationStatus.Passed, true, 1)]
    [InlineData(ValidationStatus.Error, false, 70)]
    [InlineData(ValidationStatus.Cancelled, false, 124)]
    [InlineData(ValidationStatus.InProgress, false, 1)]
    public void SarifInvocation_ShouldSeparateExecutionFromPolicyExit(ValidationStatus status, bool completed, int expectedExit)
    {
        var result = new ValidationResult
        {
            OverallStatus = status,
            PolicyOutcome = new ValidationPolicyOutcome { Passed = false, RecommendedExitCode = 1 },
            Assurance = new AssuranceEvaluation
            {
                Profile = AssuranceProfileCatalog.Inventory,
                CertificateEligibility = new CertificateEligibilityAssessment
                {
                    ProfileId = "inventory", Status = CertificateEligibilityStatus.Ineligible
                }
            }
        };

        using var report = JsonDocument.Parse(_renderer.GenerateSarifReport(result));
        var run = report.RootElement.GetProperty("runs")[0];
        run.GetProperty("properties").GetProperty("recommendedExitCode").GetInt32().Should().Be(expectedExit);
        if (result.Run.TerminationOutcome == null)
        {
            run.GetProperty("invocations").GetArrayLength().Should().Be(0);
            run.GetProperty("properties").GetProperty("executionEvidenceAvailable").GetBoolean().Should().BeFalse();
            return;
        }
        var invocation = run.GetProperty("invocations")[0];

        invocation.GetProperty("executionSuccessful").GetBoolean().Should().Be(completed);
        invocation.GetProperty("properties").GetProperty("recommendedExitCode").GetInt32().Should().Be(expectedExit);
        invocation.GetProperty("properties").GetProperty("runTerminationOutcome").GetString()
            .Should().Be(result.Run.TerminationOutcome?.ToString());
    }

    [Theory]
    [InlineData(ValidationStatus.Error, ValidationOutcome.Error, 70)]
    [InlineData(ValidationStatus.Cancelled, ValidationOutcome.Cancelled, 124)]
    [InlineData(ValidationStatus.Passed, ValidationOutcome.Succeeded, 0)]
    [InlineData(ValidationStatus.Failed, ValidationOutcome.Succeeded, 0)]
    [InlineData(ValidationStatus.PartiallyCompleted, ValidationOutcome.Inconclusive, 2)]
    [InlineData(ValidationStatus.InProgress, null, 2)]
    public void RecordedRunTermination_ShouldPreserveExitAfterJsonRoundTrip(
        ValidationStatus status, ValidationOutcome? expectedTermination, int expectedExit)
    {
        var result = new ValidationResult
        {
            OverallStatus = status,
            CriticalErrors = ["Synthetic validation interruption."],
            Assurance = new AssuranceEvaluation
            {
                Profile = AssuranceProfileCatalog.Inventory,
                CertificateEligibility = new CertificateEligibilityAssessment
                {
                    ProfileId = "inventory", Status = CertificateEligibilityStatus.Ineligible
                }
            }
        };
        var options = ArtifactJsonOptions.Create(writeIndented: false);
        var saved = JsonSerializer.Serialize(result.CloneWithoutSecrets(), options);
        var reloaded = JsonSerializer.Deserialize<ValidationResult>(saved, options)!;

        AssuranceExitCodeMapper.Map(result).Should().Be(expectedExit);
        AssuranceExitCodeMapper.Map(reloaded).Should().Be(expectedExit);
        reloaded.Run.TerminationOutcome.Should().Be(expectedTermination);
        reloaded.CloneWithoutSecrets().Run.TerminationOutcome.Should().Be(expectedTermination);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OperationalReports_ShouldLabelUnavailableMetricsAndWindowScope(bool legacyZeros)
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.Run.OperationalMetrics = new ValidationOperationalMetrics
        {
            TargetLatencyP50Ms = legacyZeros ? 0 : null,
            TargetLatencyP95Ms = legacyZeros ? 0 : null,
            TargetLatencyP99Ms = legacyZeros ? 0 : null,
            QueueTimeP95Ms = legacyZeros ? 0 : null,
            ErrorRate = legacyZeros ? 0 : null
        };

        foreach (var report in new[]
        {
            _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true),
            new MarkdownReportGenerator().GenerateReport(result)
        })
        {
            report.Should().Contain("Unavailable");
            report.Should().NotContain(" /  /  ms");
        }

        result.Run.OperationalMetrics = new ValidationOperationalMetrics
        {
            TargetLatencyP50Ms = 1, TargetLatencyP95Ms = 1, TargetLatencyP99Ms = 1,
            TargetLatencySampleCount = 4096,
            TargetLatencyWindow = new MetricSampleWindow(5001, 4096, 4096, 1),
            ValidatorProcessResources = new ValidatorProcessResourceMetrics(15, 100, 200)
        };
        var htmlReport = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);
        Regex.Matches(htmlReport, "<table class=\"data-table data-table--operations\">").Count.Should().Be(2);
        foreach (var report in new[]
        {
            htmlReport,
            new MarkdownReportGenerator().GenerateReport(result)
        })
        {
            report.Should().Contain("Most recent 4096 of 5001");
            report.Should().Contain("904 discarded");
            report.Should().Contain("1 rejected");
            report.Should().Contain("Validator process CPU time");
            report.Should().Contain("Concurrent process activity included");
        }
    }

    [Fact]
    public void GenerateHtmlReport_WithBaselineWaiverAndHostileEndpoint_ShouldEncodeAndAlignGovernance()
    {
        var result = new ValidationResult
        {
            ValidationId = "validation-1",
            OverallStatus = ValidationStatus.Passed,
            ServerConfig = new McpServerConfig { Endpoint = "https://example.test/<script>alert(1)</script>", Transport = "http" },
            ValidationConfig = new McpValidatorConfiguration(),
            PolicyOutcome = new ValidationPolicyOutcome
            {
                Passed = true,
                AppliedSuppressions = [new AppliedPolicySuppression { Id = "waiver-1" }]
            }
        };
        result.Run.OperationalMetrics = new ValidationOperationalMetrics
        {
            RunCorrelationId = result.ValidationId,
            ValidatorOverheadMs = 12,
            TotalRunDurationMs = 123.4,
            RequestsStarted = 4,
            RequestsCompleted = 4,
            RequestsFailed = 1,
            TargetLatencyP50Ms = 2,
            TargetLatencyP95Ms = 4,
            TargetLatencyP99Ms = 8,
            RetryCount = 1,
            QueueTimeP95Ms = 3,
            TargetLatencySampleCount = 4,
            QueueTimeSampleCount = 2,
            EvidenceCoverageRatio = 0.75,
            StageDurationMs = new SortedDictionary<string, double>(StringComparer.Ordinal)
            {
                ["rule.MCP.TEST@1"] = 1.25
            }
        };

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().NotContain("Baseline regression:");
        html.Should().Contain("1 governed waiver(s) applied");
        html.Should().Contain("Run Overhead");
        html.Should().Contain("Target 95th-Percentile Latency");
        html.Should().Contain("Total run wall time");
        html.Should().Contain("4 / 4 / 1");
        html.Should().Contain("4 / 2");
        html.Should().Contain("75.0%");
        html.Should().Contain("rule.MCP.TEST@1");
        html.Should().NotContain("<script>alert(1)</script>");
        html.Should().Contain("&lt;script&gt;alert(1)&lt;/script&gt;");
    }

    [Fact]
    public void GenerateHtmlReport_WithActiveProducerAndSpecUris_ShouldRenderInertText()
    {
        var result = new ValidationResult
        {
            ValidationId = "validation-1",
            OverallStatus = ValidationStatus.Failed,
            ServerConfig = new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http" },
            ValidationConfig = new McpValidatorConfiguration(),
            Producer = new ValidationProducerInfo
            {
                Name = "Unsafe producer",
                PackageId = "Unsafe package",
                RepositoryUrl = "javascript:alert(1)",
                PackageUrl = "data:text/html,unsafe"
            },
            ProtocolCompliance = new ComplianceTestResult
            {
                Violations =
                [
                    new ComplianceViolation
                    {
                        CheckId = "TEST.URI",
                        Description = "Unsafe spec reference.",
                        Severity = ViolationSeverity.High,
                        SpecReference = "javascript:alert(2)"
                    }
                ],
                Findings =
                [
                    new ValidationFinding
                    {
                        RuleId = "TEST.URI.CLAIM",
                        Source = ValidationRuleSource.Spec,
                        Component = "response",
                        Severity = ValidationFindingSeverity.High,
                        Summary = "Unsafe decision spec reference.",
                        SpecReference = "javascript:alert(3)"
                    }
                ]
            }
        };
        result.Assurance = AssuranceAssessmentEngine.Evaluate(
            result,
            Mcp.Benchmark.Core.Constants.AssuranceProfileCatalog.Inventory);

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().NotContain("href=\"javascript:");
        html.Should().NotContain("<a href=\"data:");
        html.Should().Contain("Unsafe producer");
        html.Should().Contain("javascript:alert(2)");
        html.Should().Contain("javascript:alert(3)");
    }

    [Fact]
    public void GenerateSarifReport_ShouldIncludeStructuredFindingsViolationsAndVulnerabilities()
    {
        var result = new ValidationResult
        {
            ValidationId = "validation-123",
            StartTime = new DateTime(2026, 04, 20, 10, 00, 00, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 04, 20, 10, 00, 10, DateTimeKind.Utc),
            OverallStatus = ValidationStatus.Failed,
            ServerConfig = new McpServerConfig
            {
                Endpoint = "https://example.test/mcp",
                Transport = "http"
            },
            ValidationConfig = new McpValidatorConfiguration
            {
                Reporting = new ReportingConfig
                {
                    SpecProfile = "2025-11-25"
                }
            },
            ToolValidation = new ToolTestResult
            {
                ToolResults = new List<IndividualToolResult>
                {
                    new()
                    {
                        ToolName = "fetch_document",
                        Findings = new List<ValidationFinding>
                        {
                            new()
                            {
                                RuleId = ValidationFindingRuleIds.ToolGuidelineOpenWorldHintMissing,
                                Category = "McpGuideline",
                                Component = "fetch_document",
                                Severity = ValidationFindingSeverity.Low,
                                Summary = "Tool 'fetch_document' does not declare annotations.openWorldHint.",
                                Recommendation = "Declare open-world behavior explicitly."
                            }
                        }
                    }
                }
            },
            ProtocolCompliance = new ComplianceTestResult
            {
                Violations = new List<ComplianceViolation>
                {
                    new()
                    {
                        CheckId = "MCP.INIT.VERSION_NEGOTIATION",
                        Category = "Initialization",
                        Severity = ViolationSeverity.High,
                        Description = "Server ignored the requested MCP protocol version.",
                        Rule = "initialize.result.protocolVersion must reflect negotiation.",
                        Recommendation = "Return the negotiated protocol version.",
                        SpecReference = "https://modelcontextprotocol.io/specification/2025-11-25/basic/lifecycle",
                        Context = new Dictionary<string, object>
                        {
                            ["requestedProtocolVersion"] = "2025-11-25",
                            ["serverProtocolVersion"] = "2025-03-26",
                            ["statusCode"] = 200
                        }
                    }
                }
            },
            SecurityTesting = new SecurityTestResult
            {
                Vulnerabilities = new List<SecurityVulnerability>
                {
                    new()
                    {
                        Id = "MCP.SECURITY.PROMPT_INJECTION",
                        Name = "Prompt injection reflection",
                        Description = "Server reflected untrusted prompt content without sanitization.",
                        Category = "PromptInjection",
                        AffectedComponent = "prompt:get",
                        Severity = VulnerabilitySeverity.Critical,
                        Remediation = "Sanitize and label untrusted content before returning it.",
                        IsExploitable = true,
                        CvssScore = 9.1
                    }
                }
            }
        };
        result.Assurance = CreateAssurance(
            CreateClaim(ValidationFindingRuleIds.ToolGuidelineOpenWorldHintMissing, "fetch_document", AssuranceDimension.CapabilityContract, AssuranceAuthority.Heuristic, AssuranceClaimOutcome.ReviewRequired),
            CreateClaim("MCP.INIT.VERSION_NEGOTIATION", "initialize", AssuranceDimension.CoreProtocol, AssuranceAuthority.OfficialSpecification, AssuranceClaimOutcome.Violated, "https://modelcontextprotocol.io/specification/2025-11-25/basic/lifecycle"),
            CreateClaim("MCP.SECURITY.PROMPT_INJECTION", "prompt:get", AssuranceDimension.Security, AssuranceAuthority.DeterministicSecurity, AssuranceClaimOutcome.Violated));

        var sarif = _renderer.GenerateSarifReport(result);

        using var document = JsonDocument.Parse(sarif);
        var root = document.RootElement;
        root.GetProperty("version").GetString().Should().Be("2.1.0");
        root.GetProperty("$schema").GetString().Should().Be("https://json.schemastore.org/sarif-2.1.0.json");

        var run = root.GetProperty("runs")[0];
        run.GetProperty("automationDetails").GetProperty("id").GetString().Should().Be("validation-123");
        run.GetProperty("invocations")[0].GetProperty("properties").GetProperty("specProfile").GetString().Should().Be("2025-11-25");

        var results = run.GetProperty("results");
        results.GetArrayLength().Should().Be(3);
        results.EnumerateArray().Select(result => result.GetProperty("ruleId").GetString()).Should().Contain(new[]
        {
            ValidationFindingRuleIds.ToolGuidelineOpenWorldHintMissing,
            "MCP.INIT.VERSION_NEGOTIATION",
            "MCP.SECURITY.PROMPT_INJECTION"
        });

        results.EnumerateArray()
            .Single(resultElement => resultElement.GetProperty("ruleId").GetString() == "MCP.INIT.VERSION_NEGOTIATION")
            .GetProperty("level").GetString().Should().Be("error");

        results.EnumerateArray()
            .Single(resultElement => resultElement.GetProperty("ruleId").GetString() == ValidationFindingRuleIds.ToolGuidelineOpenWorldHintMissing)
            .GetProperty("locations")[0]
            .GetProperty("logicalLocations")[0]
            .GetProperty("name").GetString().Should().Be("fetch_document");

        var rules = run.GetProperty("tool").GetProperty("driver").GetProperty("rules");
        rules.EnumerateArray()
            .Single(rule => rule.GetProperty("id").GetString() == "MCP.INIT.VERSION_NEGOTIATION")
            .GetProperty("helpUri").GetString().Should().Be("https://modelcontextprotocol.io/specification/2025-11-25/basic/lifecycle");

        rules.EnumerateArray()
            .Single(rule => rule.GetProperty("id").GetString() == ValidationFindingRuleIds.ToolGuidelineOpenWorldHintMissing)
            .GetProperty("properties").GetProperty("source").GetString().Should().Be("Heuristic");

        results.EnumerateArray()
            .Single(resultElement => resultElement.GetProperty("ruleId").GetString() == "MCP.SECURITY.PROMPT_INJECTION")
            .GetProperty("properties").GetProperty("authority").GetString().Should().Be("DeterministicSecurity");
        results.EnumerateArray().All(resultElement =>
            resultElement.GetProperty("properties").TryGetProperty("claimId", out _) &&
            resultElement.GetProperty("properties").TryGetProperty("outcome", out _)).Should().BeTrue();
    }

    [Fact]
    public void GenerateSarifReport_WithMissingHighSeverityRuleIds_ShouldFlagFallbackPolicy()
    {
        var result = new ValidationResult
        {
            ValidationId = "validation-missing-rule-ids",
            ServerConfig = new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http" },
            ProtocolCompliance = new ComplianceTestResult
            {
                Violations = new List<ComplianceViolation>
                {
                    new()
                    {
                        Category = "Initialization",
                        Severity = ViolationSeverity.High,
                        Rule = "initialize.result.protocolVersion",
                        Description = "Server did not return a negotiated protocol version."
                    }
                }
            },
            ToolValidation = new ToolTestResult
            {
                Findings = new List<ValidationFinding>
                {
                    new()
                    {
                        Category = "McpGuideline",
                        Component = "delete_repo",
                        Severity = ValidationFindingSeverity.High,
                        Summary = "Tool is missing a stable guideline identifier."
                    }
                }
            },
            SecurityTesting = new SecurityTestResult
            {
                Vulnerabilities = new List<SecurityVulnerability>
                {
                    new()
                    {
                        Name = "Prompt injection reflection",
                        Description = "Server reflected untrusted prompt content without sanitization.",
                        Category = "PromptInjection",
                        AffectedComponent = "prompt:get",
                        Severity = VulnerabilitySeverity.Critical
                    }
                }
            }
        };
        result.Assurance = CreateAssurance(
            CreateClaim("security:prompt-reflection", "prompt:get", AssuranceDimension.Security, AssuranceAuthority.DeterministicSecurity, AssuranceClaimOutcome.Violated));

        var sarif = _renderer.GenerateSarifReport(result);

        using var document = JsonDocument.Parse(sarif);
        var results = document.RootElement.GetProperty("runs")[0].GetProperty("results");
        results.GetArrayLength().Should().Be(1);
        results[0].GetProperty("ruleId").GetString().Should().Be("security:prompt-reflection");
        results[0].GetProperty("properties").TryGetProperty("ruleIdSource", out _).Should().BeFalse();
    }

    [Fact]
    public void GenerateSarifReport_ForComprehensiveSnapshot_ShouldNotUseFallbackRuleIds()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();

        var sarif = _renderer.GenerateSarifReport(result);

        using var document = JsonDocument.Parse(sarif);
        var results = document.RootElement.GetProperty("runs")[0].GetProperty("results");
        results.EnumerateArray().All(resultElement =>
            resultElement.GetProperty("properties").TryGetProperty("claimId", out _) &&
            resultElement.GetProperty("properties").TryGetProperty("authority", out _)).Should().BeTrue();
    }

    [Fact]
    public void GenerateSarifReport_ShouldDeduplicateRepeatedEntries()
    {
        var duplicateFinding = new ValidationFinding
        {
            RuleId = ValidationFindingRuleIds.ToolGuidelineDisplayTitleMissing,
            Category = "McpGuideline",
            Component = "search_docs",
            Severity = ValidationFindingSeverity.Low,
            Summary = "Tool 'search_docs' does not declare a display title."
        };

        var result = new ValidationResult
        {
            ValidationId = "validation-dup",
            ServerConfig = new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http" },
            ToolValidation = new ToolTestResult
            {
                ToolResults = new List<IndividualToolResult>
                {
                    new()
                    {
                        ToolName = "search_docs",
                        Findings = new List<ValidationFinding>
                        {
                            duplicateFinding,
                            new()
                            {
                                RuleId = duplicateFinding.RuleId,
                                Category = duplicateFinding.Category,
                                Component = duplicateFinding.Component,
                                Severity = duplicateFinding.Severity,
                                Summary = duplicateFinding.Summary
                            }
                        }
                    }
                }
            }
        };
        var duplicateClaim = CreateClaim("guideline:display-title", "search_docs", AssuranceDimension.CapabilityContract, AssuranceAuthority.Heuristic, AssuranceClaimOutcome.ReviewRequired);
        result.Assurance = CreateAssurance(duplicateClaim, duplicateClaim);

        var sarif = _renderer.GenerateSarifReport(result);

        using var document = JsonDocument.Parse(sarif);
        var results = document.RootElement.GetProperty("runs")[0].GetProperty("results");
        results.GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void GenerateJunitReport_ShouldIncludeAssuranceClaimAndCertificateSuites()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();

        var junit = _renderer.GenerateJunitReport(result);

        var document = XDocument.Parse(junit);
        var root = document.Root;
        root.Should().NotBeNull();
        root!.Name.LocalName.Should().Be("testsuites");
        root.Attribute("tests")!.Value.Should().Be((result.Assurance.Claims.Count + 2 + (result.PolicyOutcome == null ? 0 : 1)).ToString());
        root.Elements("testsuite").Should().Contain(suite => suite.Attribute("name")!.Value == "assurance-certificate");
        var incompleteCases = root.Descendants("testcase")
            .Where(testCase => result.Assurance.Claims.Any(claim =>
                claim.ClaimId == testCase.Attribute("name")!.Value && claim.Outcome == AssuranceClaimOutcome.Incomplete))
            .ToList();
        incompleteCases.Should().OnlyContain(testCase => testCase.Element("skipped") != null);
    }

    [Fact]
    public void GenerateReports_WithZeroCatalogs_ShouldUseApplicabilityLanguage()
    {
        var result = new ValidationResult
        {
            ValidationId = "validation-zero-catalogs",
            ServerConfig = new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http" },
            ValidationConfig = new McpValidatorConfiguration
            {
                Reporting = new ReportingConfig { SpecProfile = "2025-11-25" }
            },
            OverallStatus = ValidationStatus.Passed,
            ComplianceScore = 100,
            ToolValidation = new ToolTestResult
            {
                Status = TestStatus.Skipped,
                Score = 100,
                Message = "Server does not advertise the tools capability.",
                Issues = new List<string> { "Tools capability was not advertised during initialize; tools/list and tools/call probes were skipped." }
            },
            ResourceTesting = new ResourceTestResult
            {
                Status = TestStatus.Skipped,
                Score = 100,
                Message = "Server does not advertise the resources capability.",
                Issues = new List<string> { "Resources capability was not advertised during initialize; resources/list and resources/read probes were skipped." }
            },
            PromptTesting = new PromptTestResult
            {
                Status = TestStatus.Skipped,
                Score = 100,
                Message = "Server does not advertise the prompts capability.",
                Issues = new List<string> { "Prompts capability was not advertised during initialize; prompts/list and prompts/get probes were skipped." }
            }
        };

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);
        var junit = _renderer.GenerateJunitReport(result);

        html.Should().Contain("Tools capability was not advertised during initialize; tools/list and tools/call probes were skipped; no tool executions were required.");
        html.Should().Contain("Resources capability was not advertised during initialize; resources/list and resources/read probes were skipped; no resource reads were required.");
        html.Should().Contain("Prompts capability was not advertised during initialize; prompts/list and prompts/get probes were skipped; no prompt executions were required.");
        html.Should().NotContain("Tools discovered 0; passed 0; failed 0.");
        html.Should().NotContain("Resources discovered 0; accessible 0.");
        html.Should().NotContain("Prompts discovered 0; passed 0; failed 0.");

        junit.Should().Contain("assurance-certificate");
        junit.Should().NotContain("Catalog Applicability:");
    }

    [Fact]
    public void GenerateHtmlReport_WithBootstrapHealth_ShouldIncludeConnectivitySection()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Connectivity &amp; Session Bootstrap");
        html.Should().Contain("Protected endpoint");
        html.Should().Contain("Deferred Validation");
    }

    [Fact]
    public void GenerateHtmlReport_WithDiscoveryOnlyPolicy_ShouldNotImplyToolInvocation()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.ValidationConfig.Validation.Categories.ToolTesting.TestToolExecution = false;
        result.ValidationConfig.Validation.Categories.ToolTesting.TestParameterValidation = false;
        result.ValidationConfig.Validation.Categories.ResourceTesting.TestResourceReading = false;
        result.ValidationConfig.Validation.Categories.PromptTesting.TestPromptExecution = false;
        result.ResourceTesting = new ResourceTestResult
        {
            Status = TestStatus.Passed,
            ResourcesDiscovered = 1,
            ResourceResults = new List<IndividualResourceResult>
            {
                new() { ResourceName = "README", ResourceUri = "file:///README.md", Status = TestStatus.Passed }
            }
        };
        result.PromptTesting = new PromptTestResult
        {
            Status = TestStatus.Passed,
            PromptsDiscovered = 1,
            PromptsTestPassed = 1,
            PromptResults = new List<IndividualPromptResult>
            {
                new() { PromptName = "summarize", Status = TestStatus.Passed }
            }
        };
        result.CapabilitySnapshot = new TransportResult<CapabilitySummary>
        {
            IsSuccessful = true,
            Payload = new CapabilitySummary
            {
                ToolListingSucceeded = true,
                ResourceListingSucceeded = true,
                PromptListingSucceeded = true,
                DiscoveredToolsCount = 2,
                FirstToolName = "delete_repo",
                ToolInvocationAttempted = false
            }
        };

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Tool Catalog Validation Details");
        html.Should().Contain("Tool invocation was not attempted under the active execution policy.");
        html.Should().Contain("was discovered; invocation was not attempted.");
        html.Should().Contain("Catalog Status");
        html.Should().Contain("Discovery / Metadata Time");
        html.Should().Contain("Resource Catalog Validation Details");
        html.Should().Contain("Resource reads were not attempted under the active execution policy.");
        html.Should().Contain("Prompt Catalog Validation Details");
        html.Should().Contain("Prompt execution was not attempted under the active execution policy.");
        html.Should().NotContain("could not be invoked");
        html.Should().NotContain("Tools discovered 2; passed 2; failed 0.");
    }

    [Fact]
    public void GenerateHtmlReport_ShouldExposeHeroDecisionSignals()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain(">Certificate</span>");
        html.Should().Contain(">Execution</span>");
        html.Should().Contain(">Assurance</span>");
        html.Should().Contain("aria-label=\"Configured scope\"");
        html.Should().Contain(result.Assurance.CertificateEligibility.Status.ToString());
        html.Should().NotContain(">Trust Level</span>");
    }

    [Fact]
    public void GenerateHtmlReport_WithInventoryProfile_ShouldFrameAssessmentWithoutCertificationFailure()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.ValidationConfig.Validation.Categories.ToolTesting.TestToolExecution = false;
        result.ValidationConfig.Validation.Categories.ToolTesting.TestParameterValidation = false;
        result.ValidationConfig.Validation.Categories.ResourceTesting.TestResourceReading = false;
        result.ValidationConfig.Validation.Categories.PromptTesting.TestPromptExecution = false;
        result.SecurityTesting = new SecurityTestResult { Status = TestStatus.Skipped };
        result.PerformanceTesting = new PerformanceTestResult { Status = TestStatus.Skipped };
        result.Run.SchemaVersion = "2025-06-18";
        result.ValidationConfig.Reporting.SpecProfile = "latest";
        result.Assurance = AssuranceAssessmentEngine.Evaluate(
            result,
            AssuranceProfileCatalog.Inventory,
            new AssuranceEvaluationContext { ExecutionMode = ExecutionMode.Safe });

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Inventory policy requirements not met");
        html.Should().Contain("Profile does not issue certificates");
        html.Should().Contain("inventory / " + AssuranceProfileCatalog.Inventory.Revision);
        html.Should().Contain("<div class=\"fact-item__value\">2025-06-18</div>");
        html.Should().NotContain("Assurance Requirements Not Met");
        html.Should().NotContain("Selected assurance profile is not satisfied");
        html.Should().Contain("<span class=\"scope-item__label\">Tool invocation</span><strong>Not configured</strong>");
        html.Should().Contain("<span class=\"scope-item__label\">Security probes</span><strong>Skipped</strong>");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenerateHtmlReport_InventoryAnalysisError_ShouldNotClaimCompletion(bool verbose)
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.ToolValidation!.Status = TestStatus.Error;
        result.Assurance = AssuranceAssessmentEngine.Evaluate(
            result, AssuranceProfileCatalog.Inventory,
            new AssuranceEvaluationContext { ExecutionMode = ExecutionMode.Safe });
        var before = JsonSerializer.Serialize(result.CloneWithoutSecrets());

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose);

        html.Should().NotContain("Inventory Assessment Complete");
        html.Should().NotContain("Inventory completed with assurance evidence gaps");
        html.Should().Contain("Inventory policy requirements not met");
        JsonSerializer.Serialize(result.CloneWithoutSecrets()).Should().Be(before);
    }

    [Theory]
    [InlineData(CertificateEligibilityStatus.Ineligible)]
    [InlineData(CertificateEligibilityStatus.ReviewRequired)]
    public void GenerateHtmlReport_MissingEligibilityReasons_ShouldNotInventSuccess(CertificateEligibilityStatus status)
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.Assurance = new AssuranceEvaluation
        {
            Profile = AssuranceProfileCatalog.Inventory,
            CertificateEligibility = new CertificateEligibilityAssessment { ProfileId = "inventory", Status = status }
        };

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: false);

        html.Should().Contain("No certificate-eligibility explanation was recorded for this profile.");
        html.Should().NotContain("All requirements for the selected assurance profile are satisfied.");
        html.Should().NotContain("Certificate eligibility requirements for the selected profile are satisfied.");
    }

    [Fact]
    public void GenerateHtmlReport_WithRunSchemaVersion_ShouldIgnoreRendererProfile()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.Run.SchemaVersion = "2025-06-18";
        var rendererConfig = new ReportingConfig { SpecProfile = "2026-07-28" };

        var html = _renderer.GenerateHtmlReport(result, rendererConfig, verbose: true);

        Regex.IsMatch(
            html,
            @"MCP Specification Profile</div>\s*<div class=""fact-item__value"">2025-06-18</div>")
            .Should().BeTrue();
        html.Should().NotContain("<div class=\"fact-item__value\">2026-07-28</div>");
    }

    [Fact]
    public void GenerateHtmlReport_WithoutCanonicalSchemaVersion_ShouldUseRendererProfileFallback()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.Run.SchemaVersion = null;
        result.Run.ApplicabilityContext = null;
        var rendererConfig = new ReportingConfig { SpecProfile = "2025-11-25" };

        var html = _renderer.GenerateHtmlReport(result, rendererConfig, verbose: true);

        Regex.IsMatch(
            html,
            @"MCP Specification Profile</div>\s*<div class=""fact-item__value"">2025-11-25</div>")
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateHtmlReport_ShouldDefineReportSpecificTermsAndExpandPriorityLabels()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Terms and abbreviations");
        html.Should().Contain("Model Context Protocol, the communication protocol evaluated by this report.");
        html.Should().Contain("Priority is not severity.");
        html.Should().Contain("Certificate eligibility");
        html.Should().Contain("Typed claim");
        html.Should().Contain("RFC 2119: MUST / SHOULD / MAY");
        html.Should().Contain("P50 / P95 / P99");
        html.Should().Contain("ledger-kicker\">Priority 1</div>");
        html.Should().NotContain("section-abstract__label\">P1</dt>");
    }

    [Fact]
    public void GenerateHtmlReport_WithMixedEvidenceConfidence_ShouldRenderLayerConfidenceSummary()
    {
        var result = new ValidationResult
        {
            ValidationId = "validation-confidence",
            ServerConfig = new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http" },
            ValidationConfig = new McpValidatorConfiguration
            {
                Reporting = new ReportingConfig { SpecProfile = "2025-11-25" }
            },
            OverallStatus = ValidationStatus.Passed,
            ComplianceScore = 90
        };
        result.Evidence.Coverage.Add(new ValidationCoverageDeclaration
        {
            LayerId = "tool-surface",
            Scope = "tools/list",
            Status = ValidationCoverageStatus.Covered,
            ObservedOutcome = ValidationOutcome.Succeeded,
            Confidence = EvidenceConfidenceLevel.Low,
            Reason = "Only partial parser-boundary evidence was available."
        });

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("<th>Coverage</th><th>Confidence</th>");
        html.Should().Contain("<td data-label=\"Layer\" class=\"table-cell--code\"><code>tool-surface</code></td>");
        html.Should().Contain("<td data-label=\"Coverage\" class=\"table-cell--numeric\">100.0%</td>");
        html.Should().Contain("<td data-label=\"Confidence\"><div class=\"cell-copy cell-copy--compact\">Low (35.0%)</div></td>");
    }

    [Fact]
    public void GenerateHtmlReport_ShouldOpenExecutiveDecisionAndKeepReferenceMaterialLast()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
        document.QuerySelectorAll("details.report-section[open]").Should().NotBeEmpty();
        var decisionPosition = html.IndexOf("id=\"assessment-decision\"", StringComparison.Ordinal);
        decisionPosition.Should().BeGreaterThanOrEqualTo(0);
        decisionPosition.Should().BeLessThan(html.IndexOf("id=\"report-glossary\"", StringComparison.Ordinal));
        document.GetElementById("report-glossary-title")!.TextContent.Should().Be("Terms and abbreviations");
        html.IndexOf("id=\"method-and-provenance\"", StringComparison.Ordinal).Should()
            .BeLessThan(html.IndexOf("id=\"recorded-claims\"", StringComparison.Ordinal));
        html.Should().Contain("<details class=\"assessment-reference\"");
    }

    [Fact]
    public void GenerateHtmlReport_WithClientCompatibility_ShouldIncludeCompatibilitySection()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.ClientCompatibility = new ClientCompatibilityReport
        {
            RequestedProfiles = new List<string> { "github-copilot-cloud-agent" },
            Assessments = new List<ClientProfileAssessment>
            {
                new()
                {
                    ProfileId = "github-copilot-cloud-agent",
                    DisplayName = "GitHub Copilot Cloud Agent",
                    Revision = "2026-04",
                    Status = ClientProfileCompatibilityStatus.CompatibleWithWarnings,
                    Summary = "Required compatibility checks passed; 1 advisory requirement still needs follow-up.",
                    PassedRequirements = 2,
                    WarningRequirements = 1,
                    Requirements = new List<ClientProfileRequirementAssessment>
                    {
                        new()
                        {
                            RequirementId = "surface-tools-only-surface",
                            Title = "Only the tool surface is currently consumed",
                            Outcome = ClientProfileRequirementOutcome.Warning,
                            Level = ClientProfileRequirementLevel.Recommended,
                            Summary = "This profile currently consumes tools only; 1 prompt(s) will not contribute to compatibility.",
                            ExampleComponents = new List<string> { "triage_issue" }
                        }
                    }
                }
            }
        };

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Client Compatibility");
        html.Should().Contain("GitHub Copilot Cloud Agent");
        html.Should().Contain("tools only");
    }

    [Fact]
    public void GenerateHtmlReport_WithMultipleCompatibilityWarnings_ShouldRenderAllAdvisoryRequirements()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.ClientCompatibility = new ClientCompatibilityReport
        {
            RequestedProfiles = new List<string> { "claude-code" },
            Assessments = new List<ClientProfileAssessment>
            {
                new()
                {
                    ProfileId = "claude-code",
                    DisplayName = "Claude Code",
                    Revision = "2026-04",
                    Status = ClientProfileCompatibilityStatus.CompatibleWithWarnings,
                    Summary = "Required compatibility checks passed; 3 advisory requirements still need follow-up.",
                    PassedRequirements = 3,
                    WarningRequirements = 3,
                    Requirements = new List<ClientProfileRequirementAssessment>
                    {
                        new() { RequirementId = "tool-tool-metadata", Title = "Tool presentation and approval metadata is complete", Outcome = ClientProfileRequirementOutcome.Warning, Summary = "Advisory tool guidance gaps affect 1/1 tool(s)." },
                        new() { RequirementId = "tool-tool-schema", Title = "Tool schemas are clear enough for agent planning", Outcome = ClientProfileRequirementOutcome.Warning, Summary = "Advisory schema guidance gaps affect 1/1 tool(s)." },
                        new() { RequirementId = "prompt-prompt-metadata", Title = "Prompt guidance is explicit enough for callers", Outcome = ClientProfileRequirementOutcome.Warning, Summary = "Advisory prompt guidance gaps affect 1/1 prompt(s)." }
                    }
                }
            }
        };

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("3 advisory requirements still need follow-up.");
        html.Should().Contain("Tool presentation and approval metadata is complete");
        html.Should().Contain("Tool schemas are clear enough for agent planning");
        html.Should().Contain("Prompt guidance is explicit enough for callers");
    }

    [Fact]
    public void GenerateHtmlReport_WithTimedOutPerformanceAndNoMeasurements_ShouldShowUnavailableReason()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.PerformanceTesting = new PerformanceTestResult
        {
            Status = TestStatus.Failed,
            Duration = TimeSpan.FromMinutes(2),
            CriticalErrors = new List<string> { "Operation timed out or was cancelled" }
        };

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Measurements:</strong> Unavailable");
        html.Should().Contain("Operation timed out or was cancelled");
        html.Should().NotContain("<div class=\"metric-value\">0.00 ms</div><div class=\"metric-label\">Average Latency</div>");
    }

    [Fact]
    public void GenerateHtmlReport_WithHighSeverityViolationContext_ShouldRenderContextDetails()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.ProtocolCompliance!.Violations[0].Context = new Dictionary<string, object>
        {
            ["requestedProtocolVersion"] = "2025-11-25",
            ["serverProtocolVersion"] = "2025-03-26",
            ["expected"] = "initialize.result.protocolVersion matches negotiated version",
            ["actual"] = "2025-03-26"
        };

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("<strong>Context</strong>");
        html.Should().Contain("Requested protocol=2025-11-25");
        html.Should().Contain("Server protocol=2025-03-26");
        html.Should().Contain("Expected=initialize.result.protocolVersion matches negotiated version");
        html.Should().Contain("Actual=2025-03-26");
    }

    [Fact]
    public void GenerateHtmlReport_WithRemediationOrder_ShouldRenderRoadmapSection()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Priority actions");
        html.Should().Contain("Read evidence here");
        html.Should().Contain("Priority 1");
        html.Should().Contain("Current policy blockers");
        html.Should().Contain("Why this matters");
        html.Should().Contain("Echo the negotiated protocol version in initialize.result.");
    }

    [Fact]
    public void GenerateHtmlReport_WithObservedProbePressureSignals_ShouldShowCalibrationTelemetry()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.PerformanceTesting = new PerformanceTestResult
        {
            Status = TestStatus.Passed,
            Score = 91,
            LoadTesting = new LoadTestResult
            {
                TotalRequests = 20,
                SuccessfulRequests = 18,
                FailedRequests = 2,
                AverageResponseTimeMs = 125,
                P95ResponseTimeMs = 240,
                RequestsPerSecond = 15,
                ProbeRoundsExecuted = 2,
                ObservedRateLimitedRequests = 3,
                ObservedTransientFailures = 1
            }
        };

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Probe rounds executed: 2");
        html.Should().Contain("Rate-limited requests observed across calibration: 3");
        html.Should().Contain("Retryable transient failures observed across calibration: 1");
    }

    [Fact]
    public void GenerateHtmlReport_WithPerformanceCalibrationOverride_ShouldShowAuditEvidence()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.PerformanceTesting = CreatePerformanceResultWithCalibrationOverride();

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Calibration Override Audit");
        html.Should().Contain("MCP.GUIDELINE.PERFORMANCE.PUBLIC_REMOTE_ADVISORY");
        html.Should().Contain("Failed -> Skipped");
        html.Should().Contain("55.0 -> 70.0");
        html.Should().Contain("Deterministic verdict");
        html.Should().Contain("serverProfile=Public; successRatio=0.900");
    }

    [Fact]
    public void GenerateHtmlReport_WithToolCatalogAdvisories_ShouldShowAuthorityBreakdown()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();

        var html = _renderer.GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);

        html.Should().Contain("Tool Catalog Advisory Breakdown");
        html.Should().Contain("Remaining tool-catalog debt grouped by specification, MCP guidance, and deterministic AI-oriented heuristics.");
        html.Should().Contain("AI Readiness Evidence Basis");
        html.Should().Contain("Deterministic schema and payload heuristics are reported separately from measured model-evaluation impact.");
        html.Should().Contain("authority-summary-grid");
        html.Should().Contain("authority-card__title\">Spec");
        html.Should().Contain("authority-card__metric-label\">Coverage");
        html.Should().Contain("authority-card__title\">Guideline");
        html.Should().Contain("authority-card__metric-value\">1/2 (50%)");
        html.Should().Contain("authority-card__title\">Heuristic");
    }

    [Fact]
    public void GenerateXmlReport_WithClientCompatibility_ShouldIncludeProfileAssessments()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.ClientCompatibility = new ClientCompatibilityReport
        {
            RequestedProfiles = new List<string> { "claude-code" },
            Assessments = new List<ClientProfileAssessment>
            {
                new()
                {
                    ProfileId = "claude-code",
                    DisplayName = "Claude Code",
                    Revision = "2026-04",
                    Status = ClientProfileCompatibilityStatus.Incompatible,
                    Summary = "1 required compatibility check failed.",
                    FailedRequirements = 1,
                    Requirements = new List<ClientProfileRequirementAssessment>
                    {
                        new()
                        {
                            RequirementId = "prompt-prompts-contract",
                            Title = "Prompt get/list contract is structurally valid",
                            Outcome = ClientProfileRequirementOutcome.Failed,
                            Level = ClientProfileRequirementLevel.Required,
                            Summary = "Blocking prompt contract gaps affect 1/1 prompt(s).",
                            RuleIds = new List<string> { ValidationFindingRuleIds.PromptGetMissingMessagesArray },
                            ExampleComponents = new List<string> { "triage_issue" }
                        }
                    }
                }
            }
        };

        var xml = _renderer.GenerateXmlReport(result, verbose: true);

        var document = XDocument.Parse(xml);
        var compatibility = document.Root!.Element("ClientCompatibility");
        compatibility.Should().NotBeNull();
        compatibility!.Elements("Profile").Should().ContainSingle();
        compatibility.Elements("Profile").Single().Attribute("id")!.Value.Should().Be("claude-code");
        compatibility.Descendants("Requirement").Single().Attribute("outcome")!.Value.Should().Be(ClientProfileRequirementOutcome.Failed.ToString());
    }

    [Fact]
    public void GenerateXmlReport_WithViolationsAndVulnerabilities_ShouldIncludeNormalizedSeverity()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();

        var xml = _renderer.GenerateXmlReport(result, verbose: true);

        var document = XDocument.Parse(xml);
        var violation = document.Root!
            .Element("TestCategories")!
            .Element("ProtocolCompliance")!
            .Element("Violations")!
            .Elements("Violation")
            .Single();
        violation.Attribute("normalizedSeverity")!.Value.Should().Be("high");
        violation.Attribute("normalizedSeverityRank")!.Value.Should().Be(((int)ReportSeverity.High).ToString());

        var vulnerability = document.Root
            .Element("TestCategories")!
            .Element("SecurityTesting")!
            .Element("Vulnerabilities")!
            .Elements("Vulnerability")
            .Single();
        vulnerability.Attribute("normalizedSeverity")!.Value.Should().Be("critical");
        vulnerability.Attribute("normalizedSeverityRank")!.Value.Should().Be(((int)ReportSeverity.Critical).ToString());
    }

    [Fact]
    public void GenerateXmlReport_WithTimedOutPerformanceAndNoMeasurements_ShouldMarkMetricsUnavailable()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.PerformanceTesting = new PerformanceTestResult
        {
            Status = TestStatus.Failed,
            Duration = TimeSpan.FromMinutes(2),
            CriticalErrors = new List<string> { "Operation timed out or was cancelled" }
        };

        var xml = _renderer.GenerateXmlReport(result, verbose: true);

        var document = XDocument.Parse(xml);
        var performance = document.Root!
            .Element("TestCategories")!
            .Element("PerformanceTesting");

        performance.Should().NotBeNull();
        performance!.Element("MeasurementStatus")!.Value.Should().Be("Unavailable");
        performance.Element("Reason")!.Value.Should().Be("Operation timed out or was cancelled");
        performance.Element("LoadTesting").Should().BeNull();
    }

    [Fact]
    public void GenerateXmlReport_WithPerformanceCalibrationOverride_ShouldIncludeAuditEvidence()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.PerformanceTesting = CreatePerformanceResultWithCalibrationOverride();

        var xml = _renderer.GenerateXmlReport(result, verbose: true);

        var document = XDocument.Parse(xml);
        var overrideElement = document.Root!
            .Element("TestCategories")!
            .Element("PerformanceTesting")!
            .Element("CalibrationOverrides")!
            .Element("Override");

        overrideElement.Should().NotBeNull();
        overrideElement!.Attribute("ruleId")!.Value.Should().Be(ValidationFindingRuleIds.PerformancePublicRemoteAdvisory);
        overrideElement.Attribute("beforeStatus")!.Value.Should().Be("Failed");
        overrideElement.Attribute("afterStatus")!.Value.Should().Be("Skipped");
        overrideElement.Attribute("beforeSeverity")!.Value.Should().Be("Medium");
        overrideElement.Attribute("afterSeverity")!.Value.Should().Be("Info");
        overrideElement.Attribute("changedDeterministicVerdict")!.Value.Should().Be("False");
        overrideElement.Element("AffectedTests")!.Elements("Test").Single().Value.Should().Be("performance/load-testing");
        overrideElement.Element("Inputs")!.Elements("Input").Single(input => input.Attribute("name")!.Value == "successRatio").Value.Should().Be("0.900");
    }

    [Fact]
    public void GenerateJunitReport_WithPerformanceCalibrationOverride_ShouldIncludeAuditEvidence()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        result.PerformanceTesting = CreatePerformanceResultWithCalibrationOverride();

        var junit = _renderer.GenerateJunitReport(result);

        var document = XDocument.Parse(junit);
        document.Root!.Elements("testsuite").Should().NotContain(suite => suite.Attribute("name")!.Value == "performance-testing");
        document.Root.Elements("testsuite").Should().Contain(suite => suite.Attribute("name")!.Value == "assurance-certificate");
    }

    private static PerformanceTestResult CreatePerformanceResultWithCalibrationOverride()
    {
        return new PerformanceTestResult
        {
            Status = TestStatus.Skipped,
            Score = 70,
            LoadTesting = new LoadTestResult
            {
                TotalRequests = 20,
                SuccessfulRequests = 18,
                FailedRequests = 2,
                AverageResponseTimeMs = 250,
                P95ResponseTimeMs = 400,
                RequestsPerSecond = 12
            },
            CalibrationOverrides =
            [
                new()
                {
                    RuleId = ValidationFindingRuleIds.PerformancePublicRemoteAdvisory,
                    Reason = "Synthetic load probe hit remote capacity limits.",
                    Recommendation = "Use endpoint-specific benchmarks or production telemetry for final capacity judgments.",
                    AffectedTests = ["performance/load-testing"],
                    Inputs = new Dictionary<string, string>
                    {
                        ["serverProfile"] = "Public",
                        ["successRatio"] = "0.900"
                    },
                    BeforeStatus = TestStatus.Failed,
                    AfterStatus = TestStatus.Skipped,
                    BeforeScore = 55,
                    AfterScore = 70,
                    BeforeSeverity = ValidationFindingSeverity.Medium,
                    AfterSeverity = ValidationFindingSeverity.Info,
                    ChangedComponentStatus = true,
                    ChangedDeterministicVerdict = false
                }
            ]
        };
    }

    private static AssuranceEvaluation CreateAssurance(params AssuranceClaim[] claims)
    {
        return new AssuranceEvaluation
        {
            Profile = Mcp.Benchmark.Core.Constants.AssuranceProfileCatalog.Provider,
            Claims = claims,
            CertificateEligibility = new CertificateEligibilityAssessment
            {
                ProfileId = "provider",
                Status = CertificateEligibilityStatus.Ineligible,
                Reasons = ["Test assurance evidence is intentionally incomplete."]
            }
        };
    }

    private static AssuranceClaim CreateClaim(
        string id,
        string subject,
        AssuranceDimension dimension,
        AssuranceAuthority authority,
        AssuranceClaimOutcome outcome,
        string? sourceUri = null)
    {
        return new AssuranceClaim
        {
            ClaimId = id,
            Subject = subject,
            Dimension = dimension,
            RequirementLevel = authority == AssuranceAuthority.OfficialSpecification
                ? AssuranceRequirementLevel.Must
                : AssuranceRequirementLevel.SecurityControl,
            Authority = authority,
            Source = new AssuranceSourceReference { Uri = sourceUri, Revision = "test" },
            Outcome = outcome,
            Confidence = EvidenceConfidenceLevel.High,
            EvidenceIds = [$"evidence:{id}"],
            Summary = $"Assurance claim {id} requires attention."
        };
    }
}