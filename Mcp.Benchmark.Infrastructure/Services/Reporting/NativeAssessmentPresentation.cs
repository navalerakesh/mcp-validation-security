using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.Infrastructure.Services.Reporting;

public static class NativeAssessmentPresentation
{
    public static string Summary(NativeAssessment assessment) =>
        $"Native {assessment.Status} · {assessment.Name} / {assessment.Revision}. {assessment.Reason}";

    public static IEnumerable<(string Disposition, NativeScopeEvidence Evidence)> Scopes(NativeAssessment assessment) =>
        assessment.RequiredScopes.Select(scope => ("Required", scope))
            .Concat(assessment.ObservedScopes.Select(scope => ("Observed", scope)))
            .Concat(assessment.MissingScopes.Select(scope => ("Missing", scope)))
            .Concat(assessment.ExcludedScopes.Select(scope => ("Excluded", scope)));

    public static string Details(NativeAssessment assessment) => string.Join(Environment.NewLine,
        new[] { Summary(assessment), NativeAssessment.ScopeLimitation }.Concat(Scopes(assessment).Select(item =>
            $"{item.Disposition} {item.Evidence.LayerId}/{item.Evidence.Scope}: {item.Evidence.Outcome}; {item.Evidence.Reason}; Configured checks: {string.Join(", ", item.Evidence.ConfiguredChecks)}; Evidence: {string.Join(", ", item.Evidence.EvidenceIds)}")));

    public static IReadOnlyDictionary<string, object?>? Properties(NativeAssessment? assessment) => assessment == null ? null : new Dictionary<string, object?>
    {
        ["name"] = assessment.Name, ["revision"] = assessment.Revision, ["status"] = assessment.Status.ToString(),
        ["reason"] = assessment.Reason, ["scopeLimitation"] = NativeAssessment.ScopeLimitation,
        ["scopes"] = Scopes(assessment).Select(item => new
        {
            disposition = item.Disposition, item.Evidence.LayerId, item.Evidence.Scope,
            outcome = item.Evidence.Outcome.ToString(), item.Evidence.Reason,
            item.Evidence.ConfiguredChecks, item.Evidence.EvidenceIds
        }).ToArray()
    };
}
