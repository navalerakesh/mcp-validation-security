using System.Text.Json;
using System.Text.Json.Serialization;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Utilities;

namespace Mcp.Benchmark.Core.Constants;

public static class OfficialConformanceContract
{
    private static readonly (OfficialConformancePin Manifest, string Sha256) Pinned = LoadPin();
    private static OfficialConformancePin Pin => Pinned.Manifest;

    public const int MaximumEvidenceBytes = 16 * 1024 * 1024;
    public const int MaximumDocumentDepth = 64;
    public const int MaximumScenarios = 512;
    public const int MaximumChecksPerScenario = 8192;
    public const int MaximumTextLength = 4096;
    public const int MaximumErrorDetailLength = 64 * 1024;

    public static string PackageName => Pin.PackageName;
    public static string PinDocumentSha256 => Pinned.Sha256;
    public static string PackageVersion => Pin.Version;
    public static string SourceCommit => Pin.SourceCommit;
    public static string PackageSha256 => Pin.PackageSha256;
    public static string PackageIntegrity => Pin.PackageIntegrity;
    public static string RequirementSetRevision => Pin.RequirementSet.Revision;
    public static string RequirementSetSha256 => Pin.RequirementSet.Sha256;
    public static IReadOnlyList<string> RequiredServerScenarios => Pin.RequirementSet.RequiredServerScenarios;
    public static IReadOnlyList<OfficialConformancePinnedScenario> NotScoredServerScenarios => Pin.RequirementSet.NotScoredServerScenarios;
    public static IReadOnlyList<OfficialConformanceAdapterPin> ExecutionAdapters => Pin.ExecutionAdapters;

    public static bool IsPinnedAdapter(OfficialConformanceAdapterIdentity adapter) =>
        adapter.Execution == "adapted" && Pin.ExecutionAdapters.Any(expected =>
            expected.Id == adapter.Id && expected.Revision == adapter.Revision &&
            expected.CodeSha256 == adapter.CodeSha256 && expected.DependencyLockSha256 == adapter.DependencyLockSha256 &&
            expected.ManifestSha256 == adapter.ManifestSha256);

    public static string GetCheckEvidenceId(string scenarioId, string checkId, int? sourceIndex) => sourceIndex is { } index
        ? $"official-conformance/{scenarioId}/check/{index}"
        : $"official-conformance/{scenarioId}/{checkId}";

    public static void ValidateCheckIdentities(OfficialConformanceAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        if (assessment.Scenarios is null || assessment.Scenarios.Count > MaximumScenarios)
            throw new JsonException("Official conformance scenario inventory is invalid.");
        var scenarios = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var evidenceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claimIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scenario in assessment.Scenarios)
        {
            if (scenario is null || string.IsNullOrWhiteSpace(scenario.ScenarioId) || scenario.ScenarioId.Length > MaximumTextLength ||
                !scenarios.Add(scenario.ScenarioId) || scenario.Checks is null || scenario.Checks.Count > MaximumChecksPerScenario)
                throw new JsonException("Official conformance scenario inventory is invalid.");
            foreach (var check in scenario.Checks)
            {
                if (check is null || string.IsNullOrWhiteSpace(check.Id) || check.Id.Length > MaximumTextLength ||
                    check.SourceIndex is < 0 or >= MaximumChecksPerScenario ||
                    !evidenceIds.Add(GetCheckEvidenceId(scenario.ScenarioId, check.Id, check.SourceIndex)) ||
                    !claimIds.Add(Mcp.Benchmark.Core.Services.AssuranceClaimProjector.GetExternalCheckClaimId(scenario.ScenarioId, check.Id, check.SourceIndex)))
                    throw new JsonException("Official conformance check identity is invalid or ambiguous.");
            }
        }
    }

    public static void ValidateRetainedAssessment(OfficialConformanceAssessment assessment)
    {
        ValidateCheckIdentities(assessment);
        if (assessment.Adapter is { } adapter)
        {
            if (string.IsNullOrWhiteSpace(adapter.Id) || adapter.Id.Length > MaximumTextLength ||
                string.IsNullOrWhiteSpace(adapter.Revision) || adapter.Revision.Length > MaximumTextLength ||
                adapter.Execution != "adapted" ||
                !Mcp.Benchmark.Core.Services.ControlledEvidenceAdmission.IsValidIdentifier(adapter.ValidationId) ||
                !Mcp.Benchmark.Core.Services.ControlledEvidenceAdmission.IsSha256(adapter.CodeSha256) ||
                !Mcp.Benchmark.Core.Services.ControlledEvidenceAdmission.IsSha256(adapter.DependencyLockSha256) ||
                !Mcp.Benchmark.Core.Services.ControlledEvidenceAdmission.IsSha256(adapter.ManifestSha256) ||
                adapter.ScenarioAuth is null || adapter.ScenarioAuth.Count > MaximumScenarios ||
                adapter.Limits is null || adapter.Observed is null ||
                adapter.Limits.MaxRequests is < 1 or > ExecutionPolicyDefaults.MaximumRequests ||
                adapter.Observed.Requests < 0 || adapter.Observed.Requests > adapter.Limits.MaxRequests ||
                adapter.Observed.ResponseBytes < 0 || adapter.Observed.OutputBytes < 0 ||
                assessment.VerificationStatus == OfficialConformanceVerificationStatus.Verified && !IsPinnedAdapter(adapter))
                throw new JsonException("Retained conformance adapter provenance is invalid.");
            var scenarios = new HashSet<string>(StringComparer.Ordinal);
            foreach (var intention in adapter.ScenarioAuth)
                if (intention == null || string.IsNullOrWhiteSpace(intention.ScenarioId) ||
                    intention.ScenarioId.Length > MaximumTextLength || !scenarios.Add(intention.ScenarioId) ||
                    intention.Intention is not ("credential" or "omit" or "preserve"))
                    throw new JsonException("Retained conformance adapter intentions are invalid.");
        }
        foreach (var check in assessment.Scenarios.SelectMany(scenario => scenario.Checks))
            if (!Enum.IsDefined(check.Status) || !Enum.IsDefined(check.Applicability) ||
                check.Applicability == AssuranceApplicability.NotApplicable && check.Status != OfficialConformanceCheckStatus.Info ||
                check.PrerequisiteMissing && (check.Applicability != AssuranceApplicability.Applicable ||
                    check.Status is not (OfficialConformanceCheckStatus.Failure or OfficialConformanceCheckStatus.Warning)))
                throw new JsonException("Official conformance check applicability or prerequisite metadata is invalid.");
    }

    public static JsonSerializerOptions CreateJsonOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaximumDocumentDepth,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static byte[] SerializeChecks(IReadOnlyList<OfficialConformanceCheckRecord> checks) =>
        JsonSerializer.SerializeToUtf8Bytes(checks, CreateJsonOptions());

    public static string ComputeChecksSha256(ReadOnlySpan<byte> checksJson) =>
        CanonicalJsonDigest.ComputeBytes(checksJson);

    public static bool IsPinnedRunner(OfficialConformanceRunnerIdentity runner) =>
        string.Equals(runner.PackageName, PackageName, StringComparison.Ordinal) &&
        string.Equals(runner.Version, PackageVersion, StringComparison.Ordinal) &&
        string.Equals(runner.SourceCommit, SourceCommit, StringComparison.Ordinal) &&
        string.Equals(runner.PackageSha256, PackageSha256, StringComparison.Ordinal) &&
        string.Equals(runner.PackageIntegrity, PackageIntegrity, StringComparison.Ordinal);

    public static bool IsPinnedRequirementSet(OfficialConformanceRequirementSet requirementSet) =>
        string.Equals(requirementSet.Revision, RequirementSetRevision, StringComparison.Ordinal) &&
        string.Equals(requirementSet.Sha256, RequirementSetSha256, StringComparison.Ordinal);

    private static (OfficialConformancePin Manifest, string Sha256) LoadPin()
    {
        const string resourceName = "Mcp.Benchmark.Core.Resources.official-conformance-pin.json";
        using var stream = typeof(OfficialConformanceContract).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded conformance pin '{resourceName}' is unavailable.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var manifest = JsonSerializer.Deserialize<OfficialConformancePin>(bytes, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException("Embedded conformance pin is invalid.");
        return (manifest, CanonicalJsonDigest.ComputeBytes(bytes));
    }

    private sealed class OfficialConformancePin
    {
        public IReadOnlyList<OfficialConformanceAdapterPin> ExecutionAdapters { get; init; } = [];

        public required string PackageName { get; init; }
        public required string Version { get; init; }
        public required string SourceCommit { get; init; }
        public required string PackageSha256 { get; init; }
        public required string PackageIntegrity { get; init; }
        public required OfficialConformanceRequirementSetPin RequirementSet { get; init; }
    }

    private sealed class OfficialConformanceRequirementSetPin
    {
        public required string Revision { get; init; }
        public required string Sha256 { get; init; }
        public required IReadOnlyList<string> RequiredServerScenarios { get; init; }
        public required IReadOnlyList<OfficialConformancePinnedScenario> NotScoredServerScenarios { get; init; }
    }
}

public sealed class OfficialConformancePinnedScenario
{
    public required string ScenarioId { get; init; }
    public required string Reason { get; init; }
    public string? ExtensionId { get; init; }
}