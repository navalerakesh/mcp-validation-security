using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mcp.Benchmark.Core.Models;

/// <summary>A private, explicitly admitted tools/call plan, not executable report content.</summary>
public sealed class SavedAssessmentPlan
{
    [JsonRequired]
    public string Revision { get; set; } = "1.0.0";
    [JsonRequired]
    public string RecoveryJournalPath { get; set; } = string.Empty;
    [JsonRequired]
    public List<SavedAssessmentCase> Cases { get; set; } = [];
}

public sealed class SavedAssessmentCase
{
    [JsonRequired]
    public string Id { get; set; } = string.Empty;
    [JsonRequired]
    public string ToolName { get; set; } = string.Empty;
    [JsonRequired]
    public Dictionary<string, object>? Arguments { get; set; } = new();
    public List<string> DependsOn { get; set; } = [];
    public Dictionary<string, AssessmentOutputBinding> Bindings { get; set; } = new();
    [JsonRequired]
    public AssessmentOperation Operation { get; set; }
    public AssessmentExpectedOutcome ExpectedOutcome { get; set; }
    public ToolResultAssertionConfig? Assertion { get; set; }
    public string? OwnedBy { get; set; }
    public string? RunOwnerArgument { get; set; }
    public string ResultSource { get; set; } = "result";
    public string? VerifyRunOwnerPointer { get; set; }
    public AssessmentOwnedIdentity? OwnedIdentity { get; set; }
    public string? IdentityArgument { get; set; }
}

public sealed class AssessmentOwnedIdentity
{
    [JsonRequired]
    public AssessmentOutputBinding Output { get; set; } = new();
    [JsonRequired]
    public List<string> ScopeArguments { get; set; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter<AssessmentOperation>))]
public enum AssessmentOperation { Read, Create, Update, Cleanup, VerifyCleanup }

[JsonConverter(typeof(JsonStringEnumConverter<AssessmentExpectedOutcome>))]
public enum AssessmentExpectedOutcome { Success, ApplicationError }

public sealed class AssessmentOutputBinding
{
    [JsonRequired]
    public string CaseId { get; set; } = string.Empty;
    [JsonRequired]
    public string Pointer { get; set; } = string.Empty;
    [JsonRequired]
    public string Type { get; set; } = "string";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AssessmentUrlPathIntegerExtraction? UrlPathInteger { get; set; }
}

public sealed class AssessmentUrlPathIntegerExtraction
{
    [JsonRequired]
    public string ExpectedOrigin { get; set; } = string.Empty;
    [JsonRequired]
    public string PathPrefix { get; set; } = string.Empty;
}

public sealed class AssessmentCaseEvidence
{
    public string CaseId { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty;
    public ValidationOutcome Outcome { get; set; } = ValidationOutcome.Inconclusive;
    public string Effect { get; set; } = "not-dispatched";
    public bool OutstandingCleanup { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AssessmentBindingFailure? BindingFailure { get; set; }
    public string Summary { get; set; } = "Case was not dispatched.";
}

public enum AssessmentBindingFailure
{
    MissingValue,
    UnexpectedTypeOrSize,
    UrlNotAdmitted,
    InvalidUrlInteger,
    PrivateValueUnavailable
}

public sealed record CapturedAssessmentCase(
    string Id, string ToolName, JsonElement Arguments, IReadOnlyList<string> DependsOn,
    IReadOnlyDictionary<string, AssessmentOutputBinding> Bindings, AssessmentOperation Operation,
    AssessmentExpectedOutcome ExpectedOutcome, Services.CapturedResultAssertion? Assertion,
    string? OwnedBy, string? RunOwnerArgument, string ResultSource, string? VerifyRunOwnerPointer,
    AssessmentOwnedIdentity? OwnedIdentity, string? IdentityArgument);
