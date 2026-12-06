using System.Collections.Frozen;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Utilities;

namespace Mcp.Benchmark.Core.Services;

public sealed class InvocationSelection
{
    private readonly FrozenSet<string> _identities;

    private InvocationSelection(FrozenSet<string> identities) => _identities = identities;

    public bool IsRestricted => _identities.Count > 0;
    public IReadOnlySet<string> Identities => _identities;

    public static InvocationSelection Capture(IEnumerable<string>? identities)
    {
        if (identities is null)
            throw new ArgumentException("Invocation selection must be an available bounded list.");
        var captured = new HashSet<string>(StringComparer.Ordinal);
        foreach (var identity in identities)
        {
            if (string.IsNullOrWhiteSpace(identity) || identity.Length > ToolScenarioInputs.MaximumToolNameCharacters ||
                captured.Count >= CatalogEnumerationLimits.MaximumItems || !captured.Add(identity))
                throw new ArgumentException("Invocation selection requires bounded, unique, exact identities.");
        }
        return new(captured.ToFrozenSet(StringComparer.Ordinal));
    }

    public bool Includes(string identity) => !IsRestricted || _identities.Contains(identity);

    public bool MatchesCompleteCatalog(IEnumerable<string> identities, bool complete)
    {
        if (!IsRestricted) return true;
        if (!complete) return false;
        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var identity in identities)
        {
            if (_identities.Contains(identity) && !observed.Add(identity)) return false;
        }
        return observed.SetEquals(_identities);
    }

    public static IReadOnlyList<InvocationSelectionPlan> Describe(ValidationScenarios categories)
    {
        var tools = ToolScenarioInputs.CaptureScenarios(categories.ToolTesting);
        var prompts = ToolScenarioInputs.CapturePromptScenarios(categories.PromptTesting);
        var plans = new List<InvocationSelectionPlan>();
        var assessment = SavedAssessmentPlans.Capture(categories.ToolTesting);
        if (assessment.Count > 0)
            plans.Add(new(ValidationConstants.Methods.ToolsCall,
                assessment.Select(item => item.ToolName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                true, CanonicalJsonDigest.ComputeObject(assessment)));
        else
            Add(ValidationConstants.Methods.ToolsCall, tools.Count > 0 ? tools.Keys : categories.ToolTesting.SpecificTools, tools);
        Add(ValidationConstants.Methods.PromptsGet, prompts.Count > 0 ? prompts.Keys : categories.PromptTesting.SpecificPrompts, prompts);
        Add(ValidationConstants.Methods.ResourcesRead, categories.ResourceTesting.SpecificResources, null);
        Add(ValidationConstants.Methods.ResourcesSubscribe, categories.ResourceTesting.SpecificResources, null);
        Add(ValidationConstants.Methods.ResourcesUnsubscribe, categories.ResourceTesting.SpecificResources, null);
        return plans.AsReadOnly();

        void Add(string method, IEnumerable<string> identities, IReadOnlyDictionary<string, CapturedToolScenario>? inputs)
        {
            var selection = Capture(identities);
            if (!selection.IsRestricted) return;
            plans.Add(new InvocationSelectionPlan(method,
                Array.AsReadOnly(selection.Identities.Order(StringComparer.Ordinal).ToArray()), inputs is { Count: > 0 },
                inputs is { Count: > 0 } ? CanonicalJsonDigest.ComputeObject(inputs) : null));
        }
    }
}

public sealed record InvocationSelectionPlan(
    string Method, IReadOnlyList<string> Identities, bool ExplicitInputsOnly, string? InputsSha256);
