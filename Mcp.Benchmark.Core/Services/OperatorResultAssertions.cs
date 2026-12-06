using System.Globalization;
using System.Text;
using System.Text.Json;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.Core.Services;

public sealed record CapturedResultAssertion(IReadOnlyList<string> Segments, JsonElement Expected);

public static class OperatorResultAssertions
{
    public const string LayerId = "operator-result-assertions";
    public const string Revision = "1.0.0";
    public const int MaximumPointerCharacters = 512;
    public const int MaximumSegments = 16;
    public const int MaximumExpectedBytes = 4096;
    public const string ReadOnlyReason = "The assertion requires an operator-approved operation with an unambiguous read-only declaration; no assertion call was made.";

    public static string Scope(string toolName) => ValidationEvidenceIdBuilder.ForClaim("operator-result-assertion", toolName);

    public static bool IsAssertionClaim(AssuranceClaim claim) =>
        claim.Authority == AssuranceAuthority.ProviderPolicy && claim.Dimension == AssuranceDimension.Operations &&
        claim.Metadata.GetValueOrDefault("layerId") is LayerId or SavedAssessmentPlans.LayerId;

    public static string? Remediation(ValidationOutcome outcome) => outcome switch
    {
        ValidationOutcome.Succeeded => null,
        ValidationOutcome.Failed => "The target maintainer should correct the unexpected result against the approved private check, then rerun the same configuration. Changing the expectation does not prove recovery.",
        ValidationOutcome.AuthRequired => "The operator must supply approved target credentials and rerun the saved check. Authentication-required evidence cannot establish a satisfied assertion baseline.",
        ValidationOutcome.Cancelled => "The operator must resolve the interruption and approve a new bounded run of the saved check. Partial execution cannot establish a satisfied assertion baseline.",
        _ => "The operator must resolve the recorded completion blocker and rerun the approved private check. A completed valid result is required before accepting this assertion baseline."
    };

    public static CapturedResultAssertion Capture(ToolResultAssertionConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var pointer = configuration.Pointer;
        if (string.IsNullOrEmpty(pointer) || pointer.Length > MaximumPointerCharacters || pointer[0] != '/')
            throw new ArgumentException("ResultAssertion.Pointer must be a nonempty JSON Pointer starting with '/' and at most 512 characters.");
        var segments = pointer[1..].Split('/');
        if (segments.Length > MaximumSegments)
            throw new ArgumentException("ResultAssertion.Pointer exceeds the 16-segment limit.");
        for (var index = 0; index < segments.Length; index++)
        {
            var token = segments[index];
            for (var position = 0; position < token.Length; position++)
            {
                if (token[position] != '~') continue;
                if (++position >= token.Length || token[position] is not ('0' or '1'))
                    throw new ArgumentException("ResultAssertion.Pointer contains an invalid JSON Pointer escape; only ~0 and ~1 are supported.");
            }
            segments[index] = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        }
        if (configuration.Expected.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
            throw new ArgumentException("ResultAssertion.Expected must be an explicitly supplied JSON scalar: string, number, boolean or null.");
        if (Encoding.UTF8.GetByteCount(configuration.Expected.GetRawText()) > MaximumExpectedBytes)
            throw new ArgumentException("ResultAssertion.Expected exceeds the 4096-byte limit.");
        return new(Array.AsReadOnly(segments), configuration.Expected.Clone());
    }

    public static ValidationCoverageDeclaration EvaluateCompleted(string toolName, CapturedResultAssertion assertion,
        JsonElement completedResult, ProbeContext? probe = null)
    {
        var selected = completedResult;
        foreach (var token in assertion.Segments)
        {
            if (selected.ValueKind == JsonValueKind.Object && selected.TryGetProperty(token, out var property))
                selected = property;
            else if (selected.ValueKind == JsonValueKind.Array && token.Length > 0 &&
                (token.Length == 1 || token[0] != '0') && token.All(character => character is >= '0' and <= '9') &&
                int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < selected.GetArrayLength())
                selected = selected[index];
            else
                return Evidence(toolName, ValidationOutcome.Failed, "the selected value is missing from the completed result.", probe);
        }
        var matches = JsonElement.DeepEquals(selected, assertion.Expected);
        return Evidence(toolName, matches ? ValidationOutcome.Succeeded : ValidationOutcome.Failed,
            matches ? "the completed result matches the operator's expected scalar."
                : "the completed result does not match the operator's expected scalar.", probe);
    }

    public static ValidationCoverageDeclaration Incomplete(string toolName, TestStatus? status, string? reason = null,
        ProbeContext? probe = null)
    {
        var outcome = status switch
        {
            TestStatus.AuthRequired => ValidationOutcome.AuthRequired,
            TestStatus.Cancelled => ValidationOutcome.Cancelled,
            _ => ValidationOutcome.Inconclusive
        };
        return Evidence(toolName, outcome, reason ?? status switch
        {
            null => "the selected tool did not produce an operation record.",
            TestStatus.AuthRequired => "authentication was required; no completed result was available.",
            TestStatus.Cancelled => "the operation was cancelled; no completed result was available.",
            TestStatus.Skipped or TestStatus.NotRun => "the operation was not executed under the admitted configuration.",
            TestStatus.Error => "the operation ended with a validator or transport error.",
            TestStatus.Failed => "the operation did not yield a protocol-valid successful completed result.",
            _ => "no protocol-valid successful completed result was available."
        }, probe);
    }

    private static ValidationCoverageDeclaration Evidence(string toolName, ValidationOutcome outcome, string reason, ProbeContext? probe)
    {
        var mapped = ValidationCoverageFactory.FromOutcome(LayerId, Scope(toolName), outcome);
        return new()
        {
            LayerId = LayerId, Scope = mapped.Scope, Status = mapped.Status, ObservedOutcome = mapped.ObservedOutcome,
            Blocker = mapped.Blocker, Confidence = mapped.Confidence, ProbeContext = ValidationResult.SanitizeProbeContext(probe),
            Reason = $"Operator result assertion for tool '{toolName}': {reason}",
            Lane = EvaluationLane.Baseline, Origin = EvidenceOrigin.DeterministicObservation
        };
    }
}
