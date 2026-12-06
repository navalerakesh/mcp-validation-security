using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.Core.Services;

public static class ComprehensiveAssessmentRequirements
{
    public static IReadOnlyList<string> GetPreflightErrors(McpValidatorConfiguration configuration, bool conformanceEvidenceProvided, bool planningOnly = false,
        bool describeExecutionRequirements = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var errors = new List<string>();
        if (configuration.Validation?.Categories is { ToolTesting.AssessmentPlan: not null } savedCategories)
        {
            if (configuration.Server.HasRedactedEndpointComponents())
                errors.Add("Saved assessment does not admit private endpoint components (userinfo, query or fragment). Use approved credential references/headers or a separately admitted ordinary route; the target URL is not rewritten.");
            try
            {
                var cases = SavedAssessmentPlans.Capture(savedCategories.ToolTesting);
                if (!savedCategories.ToolTesting.TestToolDiscovery || !savedCategories.ToolTesting.TestToolExecution)
                    errors.Add("Saved assessment requires explicit tool discovery and execution admission.");
                if (!planningOnly && (configuration.Execution?.Mode is null or ExecutionMode.Safe ||
                    cases.Any(item => item.Operation is AssessmentOperation.Create or AssessmentOperation.Update or AssessmentOperation.Cleanup) &&
                    (configuration.Execution?.Mode != ExecutionMode.Elevated || configuration.Execution.ConfirmElevatedRisk != true)))
                    errors.Add("Saved assessment writes require elevated mode and explicit risk confirmation; read cases require standard admission.");
                AddInvocationProbeConflicts(savedCategories, errors);
                if (savedCategories.PerformanceTesting.HasWork)
                    errors.Add("Saved assessment does not admit a concurrent or subsequent load workload.");
                if (savedCategories.PromptTesting.TestPromptExecution || savedCategories.ResourceTesting.TestResourceReading ||
                    savedCategories.ResourceTesting.TestSubscriptions)
                    errors.Add("Saved tool assessment requires prompt execution, resource reading and subscriptions to be explicitly disabled.");
            }
            catch (ArgumentException) { errors.Add("Saved assessment plan could not be admitted."); }
        }
        var workloadErrors = configuration.Validation?.Categories?.PerformanceTesting?.GetUnsupportedWorkloadErrors() ?? [];
        errors.AddRange(workloadErrors);
        if (configuration.Validation?.Categories is { PerformanceTesting.HasReadWorkload: true } workloadCategories)
        {
            if (workloadErrors.Count == 0)
            {
                try { ReadOperationWorkloads.Capture(workloadCategories.PerformanceTesting, workloadCategories.ToolTesting); }
                catch (ArgumentException exception) { errors.Add(exception.Message); }
            }
            if (!planningOnly && configuration.Execution?.Mode is null or ExecutionMode.Safe)
                errors.Add("An explicit read workload requires standard or elevated execution admission.");
        }
        var profile = AssuranceProfileCatalog.Resolve(configuration.Assurance?.Profile).ProfileId;
        if ((!planningOnly || describeExecutionRequirements) &&
            (profile == AssuranceProfileCatalog.Native.ProfileId || profile == AssuranceProfileCatalog.Comprehensive.ProfileId) &&
            configuration.Validation?.Categories is { } selectedCategories)
            AddInvocationProbeConflicts(selectedCategories, errors);
        if (profile == AssuranceProfileCatalog.Native.ProfileId &&
            (!planningOnly || describeExecutionRequirements) &&
            (configuration.Execution == null || !Enum.IsDefined(configuration.Execution.Mode) ||
             configuration.Execution.Mode < AssuranceProfileCatalog.Native.MinimumExecutionMode))
            errors.Add("Native assessment requires explicit standard or elevated execution admission. No execution permission is granted by selecting this profile.");
        if (profile != AssuranceProfileCatalog.Comprehensive.ProfileId ||
            (planningOnly && !describeExecutionRequirements)) return errors;
        if (configuration.Execution?.DryRun == true && !planningOnly)
            errors.Add("A dry-run plan cannot be submitted to the validation execution API.");
        if (configuration.Execution == null || !Enum.IsDefined(configuration.Execution.Mode) ||
            configuration.Execution.Mode < AssuranceProfileCatalog.Comprehensive.MinimumExecutionMode)
            errors.Add("Comprehensive assessment requires explicit standard or elevated execution admission. Use --assurance inventory for Safe discovery.");
        if (!conformanceEvidenceProvided)
            errors.Add("Comprehensive assessment requires pinned official conformance evidence (qualified --conformance-results or feasible --collect-conformance).");
        var categories = configuration.Validation?.Categories;
        if (categories == null)
            errors.Add("Comprehensive assessment requires all validation categories.");
        else
        {
            foreach (var categoryProperty in typeof(ValidationScenarios).GetProperties())
            {
                var category = categoryProperty.GetValue(categories);
                if (category == null)
                {
                    errors.Add($"Comprehensive assessment requires category {categoryProperty.Name}.");
                    continue;
                }
                if (category is ToolTestingConfig tools)
                {
                    try { ToolScenarioInputs.CaptureScenarios(tools); }
                    catch (ArgumentException exception) { errors.Add($"ToolTesting.CustomScenarios cannot be executed: {exception.Message}"); }
                }
                if (category is PromptTestingConfig prompts)
                {
                    try { ToolScenarioInputs.CapturePromptScenarios(prompts); }
                    catch (ArgumentException exception) { errors.Add($"PromptTesting.CustomScenarios cannot be executed: {exception.Message}"); }
                }
                if (category is SecurityTestingConfig security)
                {
                    if (security.TestBufferOverflow)
                        errors.Add("Buffer-overflow assessment requires an explicitly admitted isolated stress harness, which is unavailable in this build.");
                    if (security.TestResourceExhaustion)
                        errors.Add("Resource-exhaustion assessment requires an explicitly admitted isolated stress harness, which is unavailable in this build.");
                }
                foreach (var flag in category.GetType().GetProperties().Where(property => property.PropertyType == typeof(bool) && property.Name.StartsWith("Test", StringComparison.Ordinal)))
                {
                    if (category is PerformanceTestingConfig && flag.Name == nameof(PerformanceTestingConfig.TestMemoryUsage)) continue;
                    if (category is SecurityTestingConfig && flag.Name is nameof(SecurityTestingConfig.TestBufferOverflow) or nameof(SecurityTestingConfig.TestResourceExhaustion)) continue;
                    if (flag.GetValue(category) is false)
                        errors.Add($"Comprehensive assessment cannot omit {categoryProperty.Name}.{flag.Name}; select an explicitly narrower profile instead.");
                }
            }
        }
        return errors;
    }

    private static void AddInvocationProbeConflicts(ValidationScenarios categories, List<string> errors)
    {
        var hasToolSelection = categories.ToolTesting is { } tools &&
            (tools.AssessmentPlan != null || tools.CustomScenarios is { Count: > 0 } || tools.SpecificTools is { Count: > 0 });
        var hasPromptSelection = categories.PromptTesting is { } prompts &&
            (prompts.CustomScenarios is { Count: > 0 } || prompts.SpecificPrompts is { Count: > 0 });
        var hasResourceSelection = categories.ResourceTesting?.SpecificResources is { Count: > 0 };
        if (!hasToolSelection && !hasPromptSelection && !hasResourceSelection) return;

        var conflicts = new List<string>();
        if (categories.ProtocolCompliance is { TestJsonRpcCompliance: true } protocol &&
            (protocol.TestMessageFormat || protocol.TestNotifications))
            conflicts.Add("protocol message-format/notification probes (including malformed envelopes)");
        if (categories.ErrorHandling?.TestMalformedJson == true)
            conflicts.Add("errorHandling.testMalformedJson");
        if ((categories.ToolTesting?.CustomScenarios is { Count: > 0 } || categories.ToolTesting?.AssessmentPlan != null) &&
            categories.SecurityTesting?.TestInputValidation == true)
            conflicts.Add("security.testInputValidation (including tool-input variations)");
        if (conflicts.Count == 0) return;
        errors.Add($"Exact operation/input selection cannot admit the required or configured probes: {string.Join(", ", conflicts)}. " +
            "Malformed envelopes and tool-input variations cannot be verified against the approved operation identities and arguments. " +
            "No target request is permitted for this configuration. Use --assurance inventory with explicitly disabled broad probes " +
            "for the selected functional checks, or run a separately authorized unrestricted protocol assessment. " +
            "Inventory success does not establish native or comprehensive satisfaction; do not remove selection restrictions merely to obtain a pass.");
    }
}