using System.Text.Json.Serialization;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.CLI.Models;

public sealed class ConformanceCollectionConfig
{
    public required string Target { get; init; }
    public string? ValidationId { get; set; }
    public ConformanceCredentialReference? Credential { get; init; }
    public ConformanceCaReference? CaCertificate { get; init; }
    public required IReadOnlyList<ConformanceScenarioAuthentication> ScenarioAuth { get; init; }
    public bool AllowHttp { get; init; }
    public bool AllowPrivateAddresses { get; init; }
    public Dictionary<string, int> Limits { get; set; } = new(StringComparer.Ordinal);
}

public sealed record ConformanceCredentialReference(string Target, string EnvironmentVariable);
public sealed record ConformanceCaReference(string Target, string FilePath);

public sealed record ConformanceCollectionRequest(ConformanceCollectionConfig Configuration, string OutputDirectory);
public sealed record ConformanceCollectionResult(string EvidenceJson, int ExitCode);

public sealed class ConformanceCollectionPlan
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConformanceCollectionFeasibility? Feasibility { get; init; }
    public required string ConfigurationSha256 { get; init; }
    public required int TotalTargetRequestBudget { get; init; }
    public required int RequestedExternalRequestBudget { get; init; }
    public required int EffectiveExternalRequestBudget { get; init; }
    public required int ReservedNativeRequestBudget { get; init; }
    public int? EffectiveNativeRequestBudget { get; set; }
    public ConformanceAdapterObservations? ExternalObserved { get; set; }
    public int? CollectorExitCode { get; set; }
    public int? RecommendedExitCode { get; set; }
    public string SetupPolicy { get; init; } = "Explicit pinned package download/install; separate setup traffic, bounded by the shared invocation deadline and cancellation.";
    public string Isolation { get; init; } = "Minimal child environment and best-effort process-tree termination; not an OS sandbox.";
    [JsonIgnore]
    public string? AcceptedEvidenceJson { get; set; }
}

public sealed record ConformanceCollectionFeasibility(
    string AdapterRevision,
    string ManifestSha256,
    bool? CanCompleteRequiredCollection,
    bool TargetContacted,
    IReadOnlyList<ConformanceCollectionPrerequisite> Prerequisites);

public sealed record ConformanceCollectionPrerequisite(
    string Requirement,
    bool Required,
    string Status,
    string ReasonCode,
    string NextAction,
    string ResponsibleRole);
