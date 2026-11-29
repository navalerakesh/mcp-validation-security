namespace Mcp.Benchmark.Core.Models;

public class OfficialConformanceAdapterIdentity
{
    public required string Id { get; init; }
    public required string Revision { get; init; }
    public required string ValidationId { get; init; }
    public required string CodeSha256 { get; init; }
    public required string DependencyLockSha256 { get; init; }
    public required string ManifestSha256 { get; init; }
    public required string Execution { get; init; }
}

public sealed class OfficialConformanceAdapterRecord : OfficialConformanceAdapterIdentity
{
    public required IReadOnlyList<ConformanceScenarioAuthentication> ScenarioAuth { get; init; }
    public required IReadOnlyList<ConformanceBlockedScenario> BlockedScenarios { get; init; }
    public required IReadOnlyList<ConformanceScenarioPrerequisite> Prerequisites { get; init; }
    public required ConformanceAdapterLimits Limits { get; init; }
    public required ConformanceAdapterObservations Observed { get; init; }

    public OfficialConformanceAdapterAssessment CaptureAssessment() => new()
    {
        Id = Id, Revision = Revision, ValidationId = ValidationId, CodeSha256 = CodeSha256,
        DependencyLockSha256 = DependencyLockSha256, ManifestSha256 = ManifestSha256, Execution = Execution,
        ScenarioAuth = Array.AsReadOnly(ScenarioAuth.ToArray()), Limits = Limits, Observed = Observed
    };
}

public sealed class OfficialConformanceAdapterAssessment : OfficialConformanceAdapterIdentity
{
    public required IReadOnlyList<ConformanceScenarioAuthentication> ScenarioAuth { get; init; }
    public required ConformanceAdapterLimits Limits { get; init; }
    public required ConformanceAdapterObservations Observed { get; init; }
}

public sealed record ConformanceScenarioAuthentication(string ScenarioId, string Intention);
public sealed record ConformanceBlockedScenario(string ScenarioId, string Reason, string ExecutionState);
public sealed record ConformanceScenarioPrerequisite(
    string ScenarioId, string Description, ConformanceScenarioSource Source,
    string Classification, string? SourcePath, string Authority);
public sealed record ConformanceScenarioSource(string? IntroducedIn, string? RemovedIn, string? ExtensionId);

public sealed record ConformanceAdapterLimits(
    int MaxRequests, int MaxConcurrency, int MaxResponseBytes, int MaxOutputBytes,
    int MaxEvidenceBytes, int ScenarioTimeoutMs, int RunTimeoutMs);
public sealed record ConformanceAdapterObservations(long Requests, long ResponseBytes, long OutputBytes);

public sealed class OfficialConformanceAdapterPin
{
    public required string Id { get; init; }
    public required string Revision { get; init; }
    public required string CodeSha256 { get; init; }
    public required string DependencyLockSha256 { get; init; }
    public required string ManifestSha256 { get; init; }
}
