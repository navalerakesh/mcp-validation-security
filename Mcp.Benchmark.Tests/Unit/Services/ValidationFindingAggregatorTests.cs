using FluentAssertions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Tests.Unit.Services;

public class ValidationFindingAggregatorTests
{
    [Fact]
    public void GetToolCatalogSize_ShouldPreserveLegalAuthAndCaseDistinctNames()
    {
        var toolValidation = new ToolTestResult
        {
            ToolResults = new[] { "author_lookup", "auth_check", "Search", "search", "search" }.Select(name =>
                new IndividualToolResult { ToolName = name }).ToList()
        };
        ValidationFindingAggregator.GetToolCatalogSize(toolValidation).Should().Be(4);
        toolValidation.DiscoveredToolNames = ["tools/list", "Authentication Discovery", "Search", "search", "search"];
        ValidationFindingAggregator.GetToolCatalogSize(toolValidation).Should().Be(4, "recorded catalog identity overrides historical synthetic-name inference");
    }

    [Fact]
    public void SummarizeFindingsByRule_ShouldRetainStrongerAndConflictingObservations()
    {
        ValidationFinding Finding(string component, ValidationFindingSeverity severity, GateOutcome gate, string evidenceId) => new()
        {
            RuleId = "RULE.Contract", Component = component, Category = "Tool", Source = ValidationRuleSource.Spec,
            Summary = "Same description", Severity = severity, GateOverride = gate, Metadata = new() { ["evidenceId"] = evidenceId }
        };
        var findings = new[]
        {
            Finding("Search", ValidationFindingSeverity.Low, GateOutcome.ReviewRequired, "review"),
            Finding("Search", ValidationFindingSeverity.Critical, GateOutcome.Reject, "failure"),
            Finding("Search", ValidationFindingSeverity.Critical, GateOutcome.CoverageDebt, "debt"),
            Finding("search", ValidationFindingSeverity.High, GateOutcome.Reject, "case-distinct"),
            Finding("search.foo", ValidationFindingSeverity.High, GateOutcome.Reject, "punctuation"),
            Finding("search-foo", ValidationFindingSeverity.High, GateOutcome.Reject, "other-punctuation")
        };
        var forward = ValidationFindingAggregator.SummarizeFindingsByRule(findings, 8).Single();
        var reverse = ValidationFindingAggregator.SummarizeFindingsByRule(findings.Reverse(), 8).Single();

        forward.Severity.Should().Be(ValidationFindingSeverity.Critical);
        forward.AffectedComponents.Should().Be(4);
        forward.CoverageRatio.Should().Be(0.5);
        forward.Findings.Should().HaveCount(6);
        forward.Findings.Select(finding => finding.GateOverride).Should().Contain(GateOutcome.CoverageDebt);
        forward.EvidenceIds.Should().Contain(new[] { "review", "failure", "debt", "case-distinct", "punctuation", "other-punctuation" });
        System.Text.Json.JsonSerializer.Serialize(forward).Should().Be(System.Text.Json.JsonSerializer.Serialize(reverse));
    }

    [Fact]
    public void SummarizeFindingsByRule_ShouldNotMergeCaseOrDelimiterDistinctRules()
    {
        var findings = new[]
        {
            new ValidationFinding { RuleId = "RULE", Category = "a|b", Component = "one" },
            new ValidationFinding { RuleId = "RULE|a", Category = "b", Component = "one" },
            new ValidationFinding { RuleId = "rule", Category = "a|b", Component = "one" }
        };
        ValidationFindingAggregator.SummarizeFindingsByRule(findings).Should().HaveCount(3);
    }

    [Fact]
    public void GetToolCatalogSize_ShouldIgnoreSyntheticAuthenticationEntries()
    {
        var toolValidation = new ToolTestResult
        {
            ToolResults = new List<IndividualToolResult>
            {
                new() { ToolName = "Authentication Discovery" },
                new() { ToolName = "tools/list (Auth Check)" },
                new() { ToolName = "search" },
                new() { ToolName = "search" }
            }
        };

        var toolCatalogSize = ValidationFindingAggregator.GetToolCatalogSize(toolValidation);

        toolCatalogSize.Should().Be(1);
    }

    [Fact]
    public void SummarizeFindingsByRule_ShouldDeduplicateFindingsAndComputeCoverage()
    {
        var findings = new List<ValidationFinding>
        {
            new()
            {
                RuleId = ValidationFindingRuleIds.ToolGuidelineReadOnlyHintMissing,
                Category = "McpGuideline",
                Component = "search",
                Severity = ValidationFindingSeverity.High,
                Summary = "Tool is missing a read-only hint.",
                Recommendation = "Annotate read-only tools."
            },
            new()
            {
                RuleId = ValidationFindingRuleIds.ToolGuidelineReadOnlyHintMissing,
                Category = "McpGuideline",
                Component = "search",
                Severity = ValidationFindingSeverity.High,
                Summary = "Tool is missing a read-only hint.",
                Recommendation = "Annotate read-only tools."
            },
            new()
            {
                RuleId = ValidationFindingRuleIds.ToolGuidelineReadOnlyHintMissing,
                Category = "McpGuideline",
                Component = "lookup",
                Severity = ValidationFindingSeverity.Low,
                Summary = "Tool is missing a read-only hint.",
                Recommendation = "Annotate read-only tools."
            }
        };

        var rollup = ValidationFindingAggregator.SummarizeFindingsByRule(findings, totalComponents: 4)
            .Should().ContainSingle().Which;

        rollup.RuleId.Should().Be(ValidationFindingRuleIds.ToolGuidelineReadOnlyHintMissing);
        rollup.Severity.Should().Be(ValidationFindingSeverity.High);
        rollup.AffectedComponents.Should().Be(2);
        rollup.TotalComponents.Should().Be(4);
        rollup.CoverageRatio.Should().Be(0.5);
        rollup.ExampleComponents.Should().Contain(new[] { "search", "lookup" });
    }
}