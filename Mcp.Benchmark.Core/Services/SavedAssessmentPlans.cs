using System.Text.Json;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.Core.Services;

public static class SavedAssessmentPlans
{
    public const string Revision = "1.0.0";
    public const string LayerId = "saved-assessment";
    public static string Scope(string id) => ValidationEvidenceIdBuilder.ForClaim("saved-assessment-v1", id);

    public static IReadOnlyList<CapturedAssessmentCase> Capture(ToolTestingConfig configuration)
    {
        var plan = configuration.AssessmentPlan;
        if (plan == null) return [];
        if (plan.Revision != Revision || plan.Cases is not { Count: > 0 and <= 64 } ||
            configuration.CustomScenarios is not { Count: 0 } || configuration.SpecificTools is not { Count: 0 } ||
            string.IsNullOrWhiteSpace(plan.RecoveryJournalPath) || plan.RecoveryJournalPath.Length > 4096)
            throw Invalid();
        var cases = new Dictionary<string, CapturedAssessmentCase>(StringComparer.Ordinal);
        var bytes = 0;
        var cleanupPhase = false;
        var bindingCount = 0;
        foreach (var item in plan.Cases)
        {
            if (item == null || !ValidId(item.Id) || cases.Keys.Contains(item.Id, StringComparer.OrdinalIgnoreCase) ||
                item.DependsOn is not { Count: <= 16 } || item.DependsOn.Distinct(StringComparer.Ordinal).Count() != item.DependsOn.Count ||
                item.DependsOn.Any(id => !cases.ContainsKey(id)) || item.Bindings is not { Count: <= 16 } ||
                !Enum.IsDefined(item.Operation) || !Enum.IsDefined(item.ExpectedOutcome) ||
                item.ResultSource is not ("result" or "text-content-json"))
                throw Invalid();
            var inputs = ToolScenarioInputs.CaptureScenarios(new()
            {
                CustomScenarios = [new() { ToolName = item.ToolName, Parameters = item.Arguments }]
            })[item.ToolName].Arguments;
            bytes += System.Text.Encoding.UTF8.GetByteCount(inputs.GetRawText());
            if (bytes > ToolScenarioInputs.MaximumAggregateArgumentBytes) throw Invalid();
            bindingCount += item.Bindings.Count;
            if (bindingCount > 64) throw Invalid();
            foreach (var (argument, binding) in item.Bindings)
            {
                if (string.IsNullOrWhiteSpace(argument) || argument.Length > 512 || inputs.TryGetProperty(argument, out _) ||
                    binding == null || !item.DependsOn.Contains(binding.CaseId, StringComparer.Ordinal) ||
                    binding.Type is not ("string" or "integer" or "number" or "boolean"))
                    throw Invalid();
                OperatorResultAssertions.Capture(new() { Pointer = binding.Pointer, Expected = JsonSerializer.SerializeToElement(0) });
                ValidateExtraction(binding);
            }
            if (item.Operation == AssessmentOperation.Create)
            {
                var identity = item.OwnedIdentity?.Output;
                var scopeArguments = item.OwnedIdentity?.ScopeArguments;
                if (string.IsNullOrWhiteSpace(item.RunOwnerArgument) || item.RunOwnerArgument.Length > 512 ||
                    inputs.TryGetProperty(item.RunOwnerArgument, out _) || item.Bindings.ContainsKey(item.RunOwnerArgument) ||
                    item.OwnedBy != null || item.ExpectedOutcome != AssessmentExpectedOutcome.Success ||
                    identity == null || identity.CaseId != item.Id ||
                    item.IdentityArgument != null || scopeArguments is not { Count: <= 16 } ||
                    scopeArguments.Distinct(StringComparer.Ordinal).Count() != scopeArguments.Count ||
                    scopeArguments.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 512 || !inputs.TryGetProperty(name, out _)))
                    throw Invalid();
                ValidateExtraction(identity);
                if (identity.Type is not ("string" or "integer" or "number" or "boolean")) throw Invalid();
                OperatorResultAssertions.Capture(new() { Pointer = identity.Pointer, Expected = JsonSerializer.SerializeToElement(0) });
            }
            else if (item.RunOwnerArgument != null || item.OwnedIdentity != null) throw Invalid();
            if (item.Operation is AssessmentOperation.Update or AssessmentOperation.Cleanup or AssessmentOperation.VerifyCleanup ||
                item.OwnedBy != null)
            {
                CapturedAssessmentCase? owner = null;
                AssessmentOutputBinding? identity = null;
                if (item.OwnedBy == null || !cases.TryGetValue(item.OwnedBy, out owner) ||
                    owner.Operation != AssessmentOperation.Create || owner.OwnedIdentity == null ||
                    item.IdentityArgument == null || item.Bindings.Count != 1 ||
                    !item.Bindings.TryGetValue(item.IdentityArgument, out identity) ||
                    BindingIdentity(identity) != BindingIdentity(owner.OwnedIdentity.Output) ||
                    owner.OwnedIdentity.ScopeArguments.Any(name =>
                        !inputs.TryGetProperty(name, out var value) || !JsonElement.DeepEquals(value, owner.Arguments.GetProperty(name))))
                    throw Invalid();
            }
            else if (item.IdentityArgument != null) throw Invalid();
            if (item.Operation is AssessmentOperation.Cleanup or AssessmentOperation.VerifyCleanup) cleanupPhase = true;
            else if (cleanupPhase) throw Invalid();
            if (item.Operation == AssessmentOperation.VerifyCleanup &&
                (item.Assertion == null ||
                 !item.DependsOn.Any(id => cases[id].Operation == AssessmentOperation.Cleanup && cases[id].OwnedBy == item.OwnedBy)))
                throw Invalid();
            if (item.VerifyRunOwnerPointer != null)
            {
                if (item.Operation != AssessmentOperation.Read || item.OwnedBy == null) throw Invalid();
                OperatorResultAssertions.Capture(new() { Pointer = item.VerifyRunOwnerPointer, Expected = JsonSerializer.SerializeToElement(0) });
            }
            var ownedIdentity = item.OwnedIdentity;
            cases.Add(item.Id, new(item.Id, item.ToolName, inputs, item.DependsOn.ToArray(),
                item.Bindings.ToDictionary(pair => pair.Key, pair => CloneBinding(pair.Value), StringComparer.Ordinal),
                item.Operation, item.ExpectedOutcome, item.Assertion == null ? null : OperatorResultAssertions.Capture(item.Assertion),
                item.OwnedBy, item.RunOwnerArgument, item.ResultSource, item.VerifyRunOwnerPointer,
                ownedIdentity != null ? new() { Output = CloneBinding(ownedIdentity.Output), ScopeArguments = ownedIdentity.ScopeArguments.ToList() } : null,
                item.IdentityArgument));
        }
        var ordered = cases.Values.ToArray();
        foreach (var owner in ordered.Where(item => item.Operation == AssessmentOperation.Create))
        {
            if (!cases.Values.Any(item => item.Operation == AssessmentOperation.Cleanup && item.OwnedBy == owner.Id) ||
                !cases.Values.Any(item => item.Operation == AssessmentOperation.VerifyCleanup && item.OwnedBy == owner.Id) ||
                !cases.Values.Any(item => item.VerifyRunOwnerPointer != null && item.OwnedBy == owner.Id))
                throw Invalid();
            var lastMutation = Array.FindLastIndex(ordered, item => item.OwnedBy == owner.Id &&
                item.Operation is AssessmentOperation.Update or AssessmentOperation.Cleanup);
            if (ordered.Select((item, index) => (item, index)).Any(pair => pair.item.OwnedBy == owner.Id &&
                pair.item.Operation == AssessmentOperation.VerifyCleanup &&
                (pair.index <= lastMutation || !pair.item.DependsOn.Contains(ordered[lastMutation].Id, StringComparer.Ordinal))))
                throw Invalid();
        }
        return ordered;
    }

    private static AssessmentOutputBinding CloneBinding(AssessmentOutputBinding binding)
    {
        var extraction = binding.UrlPathInteger;
        return new()
        {
            CaseId = binding.CaseId, Pointer = binding.Pointer, Type = binding.Type,
            UrlPathInteger = extraction != null ? new()
            { ExpectedOrigin = extraction.ExpectedOrigin, PathPrefix = extraction.PathPrefix } : null
        };
    }

    public static ValidationOutcome EffectiveOutcome(AssessmentCaseEvidence evidence) =>
        evidence.OutstandingCleanup && evidence.Outcome == ValidationOutcome.Succeeded ? ValidationOutcome.Inconclusive : evidence.Outcome;

    public static void FinalizeResiduals(IEnumerable<AssessmentCaseEvidence> cases)
    {
        foreach (var evidence in cases.Where(item => item.OutstandingCleanup && item.Outcome == ValidationOutcome.Succeeded))
        {
            evidence.Outcome = ValidationOutcome.Inconclusive;
            evidence.Summary += " The completed create response is retained, but outstanding cleanup prevents a satisfied owned-object outcome.";
        }
    }

    public static bool TrySelect(JsonElement result, AssessmentOutputBinding binding, out JsonElement selected,
        Func<JsonElement, bool>? canRetain = null) =>
        TrySelect(result, binding, out selected, out _, canRetain);

    public static bool TrySelect(JsonElement result, AssessmentOutputBinding binding, out JsonElement selected,
        out AssessmentBindingFailure? failure, Func<JsonElement, bool>? canRetain = null)
    {
        failure = null;
        selected = result;
        var pointer = OperatorResultAssertions.Capture(new() { Pointer = binding.Pointer, Expected = JsonSerializer.SerializeToElement(0) });
        foreach (var segment in pointer.Segments)
        {
            if (selected.ValueKind == JsonValueKind.Object && selected.TryGetProperty(segment, out var property)) selected = property;
            else if (selected.ValueKind == JsonValueKind.Array && segment.Length > 0 && (segment.Length == 1 || segment[0] != '0') &&
                segment.All(character => character is >= '0' and <= '9') && int.TryParse(segment, out var index) &&
                index < selected.GetArrayLength()) selected = selected[index];
            else { failure = AssessmentBindingFailure.MissingValue; return false; }
        }
        if (canRetain != null && !canRetain(selected))
        { selected = default; failure = AssessmentBindingFailure.PrivateValueUnavailable; return false; }
        var extraction = binding.UrlPathInteger;
        if (extraction != null)
        {
            ValidateExtraction(binding);
            if (selected.ValueKind != JsonValueKind.String || !IsBoundScalar(selected, "string"))
            { failure = AssessmentBindingFailure.UnexpectedTypeOrSize; return false; }
            var prefix = extraction.ExpectedOrigin + extraction.PathPrefix;
            var url = selected.GetString()!;
            if (!url.StartsWith(prefix, StringComparison.Ordinal))
            { failure = AssessmentBindingFailure.UrlNotAdmitted; return false; }
            var suffix = url.AsSpan(prefix.Length);
            if (suffix.Length is < 1 or > 19 || suffix[0] is < '1' or > '9')
            { failure = AssessmentBindingFailure.InvalidUrlInteger; return false; }
            foreach (var character in suffix)
                if (character is < '0' or > '9')
                { failure = AssessmentBindingFailure.InvalidUrlInteger; return false; }
            if (!long.TryParse(suffix, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var number))
            { failure = AssessmentBindingFailure.InvalidUrlInteger; return false; }
            selected = JsonSerializer.SerializeToElement(number);
        }
        if (canRetain != null && !canRetain(selected))
        { selected = default; failure = AssessmentBindingFailure.PrivateValueUnavailable; return false; }
        if (IsBoundScalar(selected, binding.Type)) return true;
        failure = AssessmentBindingFailure.UnexpectedTypeOrSize;
        return false;
    }

    public static string BindingIdentity(AssessmentOutputBinding binding) =>
        Mcp.Benchmark.Core.Utilities.CanonicalJsonDigest.ComputeObject(binding);

    private static void ValidateExtraction(AssessmentOutputBinding binding)
    {
        var extraction = binding.UrlPathInteger;
        if (extraction == null) return;
        var origin = extraction.ExpectedOrigin;
        var prefix = extraction.PathPrefix;
        Uri? uri = null;
        if (binding.Type != "integer" || origin is not { Length: > 0 and <= 512 } ||
            !origin.StartsWith("https://", StringComparison.Ordinal) || origin.Any(character => !char.IsAscii(character) || char.IsWhiteSpace(character)) ||
            !Uri.TryCreate(origin, UriKind.Absolute, out uri) || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.GetLeftPart(UriPartial.Authority) != origin ||
            prefix is not { Length: > 0 and <= 512 } || prefix[0] != '/' || prefix[^1] != '/' ||
            prefix.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('/' or '-' or '_' or '.' or '~')) ||
            prefix != "/" && prefix[1..^1].Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException("URL-path integer extraction requires an integer binding, canonical literal HTTPS origin and unescaped literal path prefix.");
    }

    public static bool IsBoundScalar(JsonElement selected, string type)
    {
        if (selected.ValueKind == JsonValueKind.Undefined ||
            System.Text.Encoding.UTF8.GetByteCount(selected.GetRawText()) > OperatorResultAssertions.MaximumExpectedBytes) return false;
        return type switch
        {
            "string" => selected.ValueKind == JsonValueKind.String && selected.GetString()!.Length > 0,
            "integer" => selected.ValueKind == JsonValueKind.Number && selected.TryGetInt64(out _),
            "number" => selected.ValueKind == JsonValueKind.Number && selected.TryGetDouble(out var number) && double.IsFinite(number),
            "boolean" => selected.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => false
        };
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 64 } &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    private static ArgumentException Invalid() => new("Saved assessment plan is invalid: use versioned bounded unique cases, backward dependencies, typed bindings, run-owned writes and explicit cleanup verification.");
}
