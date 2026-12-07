using System.Text.Json;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Exceptions;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.Core.Services;

public sealed class ValidationInvocationScope : IDisposable
{
    private static readonly AsyncLocal<ValidationInvocationScope?> Current = new();
    private readonly ValidationInvocationScope? _parent;
    private readonly IReadOnlyDictionary<string, Selection> _selections;
    private readonly IReadOnlyList<CapturedAssessmentCase> _assessment;
    private static readonly AsyncLocal<(string CaseId, string Tool, JsonElement Arguments)?> ActiveCase = new();
    private bool _disposed;

    private ValidationInvocationScope(ValidationScenarios categories)
    {
        var tools = ToolScenarioInputs.CaptureScenarios(categories.ToolTesting);
        _assessment = SavedAssessmentPlans.Capture(categories.ToolTesting);
        var prompts = ToolScenarioInputs.CapturePromptScenarios(categories.PromptTesting);
        var toolSelection = new Selection(
            InvocationSelection.Capture(_assessment.Count > 0 ? _assessment.Select(item => item.ToolName).Distinct(StringComparer.Ordinal)
                : tools.Count > 0 ? tools.Keys : categories.ToolTesting.SpecificTools), tools);
        var promptSelection = new Selection(
            InvocationSelection.Capture(prompts.Count > 0 ? prompts.Keys : categories.PromptTesting.SpecificPrompts), prompts);
        var resourceSelection = new Selection(InvocationSelection.Capture(categories.ResourceTesting.SpecificResources), null);
        _selections = new Dictionary<string, Selection>(StringComparer.Ordinal)
        {
            [ValidationConstants.Methods.ToolsCall] = toolSelection,
            [ValidationConstants.Methods.PromptsGet] = promptSelection,
            [ValidationConstants.Methods.ResourcesRead] = resourceSelection,
            [ValidationConstants.Methods.ResourcesSubscribe] = resourceSelection,
            [ValidationConstants.Methods.ResourcesUnsubscribe] = resourceSelection
        };
        _parent = Current.Value;
        Current.Value = this;
    }

    public static ValidationInvocationScope BeginRun(ValidationScenarios categories) => new(categories);

    public static IDisposable BeginAssessmentCase(string caseId, string toolName, JsonElement arguments)
    {
        for (var scope = Current.Value; scope != null; scope = scope._parent)
        {
            if (scope._assessment.Count == 0) continue;
            var planned = scope._assessment.SingleOrDefault(item => item.Id == caseId && item.ToolName == toolName);
            if (scope._disposed || planned == null || arguments.ValueKind != JsonValueKind.Object ||
                arguments.EnumerateObject().Count() != planned.Arguments.EnumerateObject().Count() + planned.Bindings.Count +
                    (planned.RunOwnerArgument == null ? 0 : 1) ||
                planned.Arguments.EnumerateObject().Any(property => !arguments.TryGetProperty(property.Name, out var value) ||
                    !JsonElement.DeepEquals(property.Value, value)) ||
                planned.Bindings.Any(binding => !arguments.TryGetProperty(binding.Key, out var value) ||
                    !SavedAssessmentPlans.IsBoundScalar(value, binding.Value.Type)) ||
                planned.RunOwnerArgument is { } marker && (!arguments.TryGetProperty(marker, out var owner) ||
                    owner.ValueKind != JsonValueKind.String || owner.GetString() is not { Length: 32 }))
                throw Denied();
        }
        var previous = ActiveCase.Value;
        ActiveCase.Value = (caseId, toolName, arguments.Clone());
        return new CaseLease(() => ActiveCase.Value = previous);
    }

    public static bool HasRestrictions
    {
        get
        {
            for (var scope = Current.Value; scope != null; scope = scope._parent)
                if (scope._selections.Values.Any(selection => selection.Identities.IsRestricted)) return true;
            return false;
        }
    }

    public static bool Includes(string method, string identity)
    {
        for (var scope = Current.Value; scope != null; scope = scope._parent)
            if (scope._disposed || scope._selections.TryGetValue(method, out var selection) && !selection.Identities.Includes(identity))
                return false;
        return true;
    }

    public static bool BindCatalog(string method, IEnumerable<string> identities, bool complete)
    {
        var captured = identities.Take(CatalogEnumerationLimits.MaximumItems + 1).ToArray();
        var admitted = true;
        for (var scope = Current.Value; scope != null; scope = scope._parent)
        {
            if (scope._disposed) throw Denied();
            if (!scope._selections.TryGetValue(method, out var selection) || !selection.Identities.IsRestricted) continue;
            if (captured.Length > CatalogEnumerationLimits.MaximumItems ||
                !selection.Identities.MatchesCompleteCatalog(captured, complete))
                Interlocked.Exchange(ref selection.CatalogBinding, 2);
            else
                Interlocked.CompareExchange(ref selection.CatalogBinding, 1, 0);
            admitted &= Volatile.Read(ref selection.CatalogBinding) == 1;
        }
        return admitted;
    }

    public static void EnsureAllowed(string envelope)
    {
        if (!HasRestrictions) return;
        if (envelope.Length > ExecutionPolicyDefaults.MaximumResponseBytes)
            throw Denied();
        try
        {
            using var document = JsonDocument.Parse(envelope,
                new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
            EnsureAllowed(document.RootElement);
        }
        catch (JsonException) { throw Denied(); }
    }

    public static void EnsureAllowed(JsonElement envelope)
    {
        if (!HasRestrictions) return;
        JsonElement method = default;
        if (envelope.ValueKind != JsonValueKind.Object ||
            !envelope.TryGetProperty("method", out method) || method.ValueKind != JsonValueKind.String)
            throw Denied();
        for (var scope = Current.Value; scope != null; scope = scope._parent)
        {
            if (scope._disposed) throw Denied();
            if (!scope._selections.TryGetValue(method.GetString()!, out var selection) || !selection.Identities.IsRestricted)
                continue;
            if (Volatile.Read(ref selection.CatalogBinding) != 1) throw Denied();
            var identityProperty = method.GetString() is ValidationConstants.Methods.ToolsCall or ValidationConstants.Methods.PromptsGet
                ? "name" : "uri";
            JsonElement parameters = default;
            JsonElement identity = default;
            if (!envelope.TryGetProperty("params", out parameters) || parameters.ValueKind != JsonValueKind.Object ||
                !parameters.TryGetProperty(identityProperty, out identity) || identity.ValueKind != JsonValueKind.String ||
                !selection.Identities.Includes(identity.GetString()!))
                throw Denied();
            if (selection.Inputs is { Count: > 0 })
            {
                if (!selection.Inputs.TryGetValue(identity.GetString()!, out var input) ||
                    !parameters.TryGetProperty("arguments", out var arguments) || !JsonElement.DeepEquals(arguments, input.Arguments))
                    throw Denied();
            }
            if (method.ValueEquals(ValidationConstants.Methods.ToolsCall) && scope._assessment.Count > 0 &&
                (ActiveCase.Value is not { } active ||
                 !scope._assessment.Any(item => item.Id == active.CaseId && item.ToolName == active.Tool) ||
                 identity.GetString() != active.Tool || !parameters.TryGetProperty("arguments", out var supplied) ||
                 !JsonElement.DeepEquals(supplied, active.Arguments)))
                throw Denied();
        }
    }

    private static OperationAdmissionException Denied() =>
        new("Invocation was not admitted by the exact operation/input selection; request was not sent.");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Current.Value = _parent;
    }

    private sealed record Selection(InvocationSelection Identities, IReadOnlyDictionary<string, CapturedToolScenario>? Inputs)
    {
        public int CatalogBinding;
    }

    private sealed class CaseLease(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
