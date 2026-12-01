using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Utilities;
using System.Text.Json;

namespace Mcp.Benchmark.Core.Services;

public static class ValidationEvidenceIdBuilder
{
    // v2 identities are exact and tuple-delimited by canonical JSON, not display slugs.
    // Saved v1 IDs remain opaque references; they must not be rewritten on read.
    // MCP 2025-11-25 /server/tools#tool-names says names SHOULD be case-sensitive,
    // not MUST. Our server-identity policy selects ordinal equality, including punctuation.
    public static string ForClaim(string kind, params string?[] identity) => ForCanonicalObservation(kind, identity);

    // Scalar arrays and fixed objects whose scalar properties are declared in ordinal
    // order are already canonical; avoid a JSON DOM and second serialization for them.
    private static string ForCanonicalObservation<T>(string kind, T observation) =>
        $"{kind}:v2:{CanonicalJsonDigest.ComputeBytes(JsonSerializer.SerializeToUtf8Bytes(observation))}";

    internal static string ForObservation<T>(string kind, T observation) =>
        $"{kind}:v2:{CanonicalJsonDigest.ComputeObject(observation)}";

    public static string ForExecutionError(string? message) => ForObservation("execution-error", message);

    public static string ForComplianceViolation(ComplianceViolation violation)
    {
        ArgumentNullException.ThrowIfNull(violation);

        return ForObservation("protocol-violation", ValidationResult.SanitizeAssessmentEvidence(violation));
    }

    public static string ForSecurityVulnerability(SecurityVulnerability vulnerability)
    {
        ArgumentNullException.ThrowIfNull(vulnerability);

        vulnerability = ValidationResult.SanitizeAssessmentEvidence(vulnerability);
        return ForObservation("security-vulnerability", new
        {
            vulnerability.Id, vulnerability.Name, vulnerability.Category, vulnerability.AffectedComponent,
            vulnerability.Description, vulnerability.Severity, vulnerability.CvssScore, vulnerability.IsExploitable,
            vulnerability.ProofOfConcept, vulnerability.Remediation,
            ImpactAreas = vulnerability.ImpactAreas?.Distinct().Order().ToArray(),
            Probes = vulnerability.ProbeContexts?.Select(ForProbe).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
        });
    }

    public static string ForAttackSimulation(AttackSimulationResult attack)
    {
        ArgumentNullException.ThrowIfNull(attack);

        attack = ValidationResult.SanitizeAssessmentEvidence(attack);
        return ForObservation("attack-simulation", new
        {
            attack.AttackVector, attack.Description, attack.Outcome, attack.Authority, attack.Severity, attack.Gate,
            attack.AttackSuccessful, attack.DefenseSuccessful, attack.ServerResponse, attack.Evidence,
            ImpactAreas = attack.ImpactAreas?.Distinct().Order().ToArray(),
            Probes = attack.ProbeContexts?.Select(ForProbe).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
        });
    }

    public static string ForFinding(ValidationFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);

        finding = ValidationResult.SanitizeAssessmentEvidence(finding);
        var observation = new
        {
            finding.RuleId, finding.Category, finding.Component, finding.Severity, finding.Summary,
            finding.Recommendation, finding.EffectiveSource, finding.EffectiveSpecReference,
            finding.Score, finding.ExcludedFromAggregate, finding.GateOverride,
            ImpactAreas = finding.ImpactAreas?.Distinct().Order().ToArray(),
            Metadata = finding.Metadata.Where(pair => pair.Key != "evidenceId")
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
        };
        if (finding.Requirement == null && finding.RequirementRevision == null && finding.ObservedOutcome == null)
            return ForObservation("structured-finding", observation);
        var attributed = JsonSerializer.SerializeToNode(observation)!.AsObject();
        if (finding.Requirement is { } requirement) attributed[nameof(finding.Requirement)] = (int)requirement;
        if (finding.RequirementRevision is { } revision) attributed[nameof(finding.RequirementRevision)] = revision;
        if (finding.ObservedOutcome is { } outcome) attributed[nameof(finding.ObservedOutcome)] = (int)outcome;
        return ForObservation("structured-finding", attributed);
    }

    public static string ForContentSafetyFinding(ContentSafetyFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);

        return ForObservation("content-safety", ValidationResult.SanitizeAssessmentEvidence(finding));
    }

    public static string ForCoverage(ValidationCoverageDeclaration coverage)
    {
        ArgumentNullException.ThrowIfNull(coverage);

        return ForCanonicalObservation("coverage", new
        {
            coverage.Blocker, coverage.Confidence, coverage.Lane, coverage.LayerId, coverage.ObservedOutcome, coverage.Origin,
            Probe = coverage.ProbeContext == null ? null : ForProbe(ValidationResult.SanitizeAssessmentEvidence(coverage.ProbeContext)),
            coverage.Reason, coverage.Scope, coverage.Status
        });
    }

    public static string ForProbe(ProbeContext probe)
    {
        ArgumentNullException.ThrowIfNull(probe);

        return ForObservation("probe", probe);
    }

    /// <summary>Builds a display token only; never use this lossy form as semantic identity.</summary>
    public static string NormalizeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        var normalized = new string(value
            .Trim()
            .ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray())
            .Trim('-');

        return string.IsNullOrWhiteSpace(normalized) ? "unknown" : normalized;
    }
}
