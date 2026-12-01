namespace Mcp.Benchmark.Core.Models;

public enum NativeAssessmentStatus
{
    Satisfied,
    IssuesFound,
    Incomplete
}

public sealed record NativeScopeIdentity(string LayerId, string Scope);

public sealed class NativeScopeEvidence
{
    public required string LayerId { get; init; }
    public required string Scope { get; init; }
    public required ValidationOutcome Outcome { get; init; }
    public required string Reason { get; init; }
    public IReadOnlyList<string> ConfiguredChecks { get; init; } = [];
    public IReadOnlyList<string> EvidenceIds { get; init; } = [];
}

public sealed class NativeAssessment
{
    public const string ContractName = "mcpval.native-selected-scope";
    public const string ContractRevision = "1.0.0";
    public const string ScopeLimitation = "Native selected-scope diagnostics only; not full official MCP conformance or security certification. Core conformance may remain Incomplete when native scope is Satisfied. Independent assessments are not promoted; this profile does not issue certificates.";

    public string Name { get; init; } = ContractName;
    public string Revision { get; init; } = ContractRevision;
    public NativeAssessmentStatus Status { get; init; } = NativeAssessmentStatus.Incomplete;
    public required string Reason { get; init; }
    public IReadOnlyList<NativeScopeEvidence> RequiredScopes { get; init; } = [];
    public IReadOnlyList<NativeScopeEvidence> ObservedScopes { get; init; } = [];
    public IReadOnlyList<NativeScopeEvidence> MissingScopes { get; init; } = [];
    public IReadOnlyList<NativeScopeEvidence> ExcludedScopes { get; init; } = [];
}
