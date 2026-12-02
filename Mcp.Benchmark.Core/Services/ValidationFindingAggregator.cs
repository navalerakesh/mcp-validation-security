using System.Collections.ObjectModel;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Utilities;

namespace Mcp.Benchmark.Core.Services;

/// <summary>
/// Aggregates structured validation findings into reportable coverage summaries.
/// </summary>
public static class ValidationFindingAggregator
{
    public static int GetToolCatalogSize(ToolTestResult? toolValidation)
    {
        if (toolValidation == null)
        {
            return 0;
        }

        if (toolValidation.DiscoveredToolNames.Count > 0)
        {
            return toolValidation.DiscoveredToolNames.Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal).Count();
        }

        if (toolValidation.ToolsDiscovered > 0)
        {
            return toolValidation.ToolsDiscovered;
        }

        return toolValidation.ToolResults
            .Select(tool => tool.ToolName)
            // Only historical synthetic records are excluded; "auth" is legal in a tool name.
            .Where(name => !string.IsNullOrWhiteSpace(name) &&
                name is not ("Authentication Discovery" or "tools/list (Auth Check)" or "tools/list"))
            .Distinct(StringComparer.Ordinal)
            .Count();
    }

    public static double CalculateCoverageRatio(int affectedComponents, int totalComponents)
    {
        if (affectedComponents <= 0)
        {
            return 0.0;
        }

        if (totalComponents <= 0)
        {
            return 1.0;
        }

        return Math.Clamp((double)affectedComponents / totalComponents, 0.0, 1.0);
    }

    public static IReadOnlyList<ValidationFindingCoverage> SummarizeFindingsByRule(IEnumerable<ValidationFinding>? findings, int totalComponents = 0)
    {
        if (findings == null)
        {
            return Array.Empty<ValidationFindingCoverage>();
        }

        var distinctFindings = findings
            .Where(finding => !string.IsNullOrWhiteSpace(finding.RuleId))
            .GroupBy(
                finding => CanonicalJsonDigest.ComputeObject(finding),
                StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();

        if (distinctFindings.Count == 0)
        {
            return Array.Empty<ValidationFindingCoverage>();
        }

        return distinctFindings
            .GroupBy(
                finding => (finding.RuleId, finding.Category, finding.EffectiveSourceLabel))
            .Select(group =>
            {
                var ordered = group
                    .OrderByDescending(finding => finding.Severity)
                    .ThenBy(finding => finding.Component, StringComparer.Ordinal)
                    .ThenBy(finding => CanonicalJsonDigest.ComputeObject(finding), StringComparer.Ordinal)
                    .ToList();
                var representative = ordered[0];
                var components = ordered
                    .Select(finding => finding.Component)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var affectedComponents = components.Count;
                var denominator = totalComponents > 0 ? Math.Max(totalComponents, affectedComponents) : affectedComponents;

                return new ValidationFindingCoverage
                {
                    RuleId = representative.RuleId,
                    Category = string.IsNullOrWhiteSpace(representative.Category) ? "Validation" : representative.Category,
                    SourceLabel = representative.EffectiveSourceLabel,
                    Severity = ordered.Max(finding => finding.Severity),
                    Summary = representative.Summary,
                    Recommendation = representative.Recommendation,
                    EvidenceKind = representative.Metadata.TryGetValue(AiReadinessEvidenceKinds.MetadataKey, out var evidenceKind)
                        ? evidenceKind
                        : string.Empty,
                    AffectedComponents = affectedComponents,
                    TotalComponents = denominator,
                    CoverageRatio = CalculateCoverageRatio(affectedComponents, denominator),
                    ExampleComponents = new ReadOnlyCollection<string>(components.Take(3)
                        .Select(component => string.IsNullOrWhiteSpace(component) ? "unknown" : component).ToList()),
                    Findings = ordered.AsReadOnly(),
                    EvidenceIds = ordered.SelectMany(finding =>
                            finding.Metadata.TryGetValue("evidenceId", out var id)
                                ? new[] { ValidationEvidenceIdBuilder.ForFinding(finding), id }
                                : new[] { ValidationEvidenceIdBuilder.ForFinding(finding) })
                        .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                };
            })
            .OrderByDescending(rollup => rollup.Severity)
            .ThenByDescending(rollup => rollup.CoverageRatio)
            .ThenBy(rollup => rollup.RuleId, StringComparer.Ordinal)
            .ThenBy(rollup => rollup.Category, StringComparer.Ordinal)
            .ThenBy(rollup => rollup.SourceLabel, StringComparer.Ordinal)
            .ToList();
    }
}

public sealed class ValidationFindingCoverage
{
    public string RuleId { get; init; } = string.Empty;

    public string Category { get; init; } = string.Empty;

    public string SourceLabel { get; init; } = string.Empty;

    public ValidationFindingSeverity Severity { get; init; } = ValidationFindingSeverity.Low;

    public string Summary { get; init; } = string.Empty;

    public string? Recommendation { get; init; }

    public string EvidenceKind { get; init; } = string.Empty;

    public int AffectedComponents { get; init; }

    public int TotalComponents { get; init; }

    public double CoverageRatio { get; init; }

    public IReadOnlyList<string> ExampleComponents { get; init; } = Array.Empty<string>();

    public IReadOnlyList<ValidationFinding> Findings { get; init; } = Array.Empty<ValidationFinding>();

    public IReadOnlyList<string> EvidenceIds { get; init; } = Array.Empty<string>();
}