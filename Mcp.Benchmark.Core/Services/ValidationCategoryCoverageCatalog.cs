using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.Core.Services;

public sealed record ValidationCategoryCoverage(
    string LayerId, string Scope, bool Enabled, bool MandatoryForNative,
    string? Capability, object Configuration, TestResultBase? Result)
{
    public string? MandatoryCheck => Configuration switch
    {
        ProtocolComplianceConfig => nameof(ProtocolComplianceConfig.TestJsonRpcCompliance),
        ToolTestingConfig => nameof(ToolTestingConfig.TestToolDiscovery),
        ResourceTestingConfig => nameof(ResourceTestingConfig.TestResourceDiscovery),
        PromptTestingConfig => nameof(PromptTestingConfig.TestPromptDiscovery),
        _ => null
    };

    public IReadOnlyList<string> ConfiguredChecks => Checks(true);
    public IReadOnlyList<string> DisabledChecks => Checks(false);

    private string[] Checks(bool enabled) => Configuration.GetType().GetProperties()
        .Where(property => property.PropertyType == typeof(bool) &&
            property.Name.StartsWith("Test", StringComparison.Ordinal) && Equals(property.GetValue(Configuration), enabled))
        .Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
}

public static class ValidationCategoryCoverageCatalog
{
    public static NativeScopeIdentity ProtocolScope { get; } = new("protocol-core", "json-rpc");
    private static readonly NativeScopeIdentity Tools = new("tool-surface", "tools/list");
    private static readonly NativeScopeIdentity Resources = new("resource-surface", "resources/list");
    private static readonly NativeScopeIdentity Prompts = new("prompt-surface", "prompts/list");

    public static IReadOnlyList<NativeScopeIdentity> MandatoryNativeScopes { get; } =
        Array.AsReadOnly(new[] { ProtocolScope, Tools, Resources, Prompts });

    public static IReadOnlyList<ValidationCategoryCoverage> Get(ValidationScenarios categories, ValidationResult result) =>
    [
        new(ProtocolScope.LayerId, ProtocolScope.Scope, categories.ProtocolCompliance.TestJsonRpcCompliance, true, null,
            categories.ProtocolCompliance, result.ProtocolCompliance),
        new(Tools.LayerId, Tools.Scope, categories.ToolTesting.TestToolDiscovery, true, McpSpecConstants.Capabilities.Tools,
            categories.ToolTesting, result.ToolValidation),
        new(Resources.LayerId, Resources.Scope, categories.ResourceTesting.TestResourceDiscovery, true, McpSpecConstants.Capabilities.Resources,
            categories.ResourceTesting, result.ResourceTesting),
        new(Prompts.LayerId, Prompts.Scope, categories.PromptTesting.TestPromptDiscovery, true, McpSpecConstants.Capabilities.Prompts,
            categories.PromptTesting, result.PromptTesting),
        new("security-boundaries", "security-assessment", categories.SecurityTesting.TestInputValidation, false, null,
            categories.SecurityTesting, result.SecurityTesting),
        new("performance", "load-testing", categories.PerformanceTesting.HasCatalogWork, false, null,
            categories.PerformanceTesting, result.PerformanceTesting),
        new("error-handling", "error-handling", IsErrorHandlingEnabled(categories.ErrorHandling), false, null,
            categories.ErrorHandling, result.ErrorHandling)
    ];

    public static bool IsErrorHandlingEnabled(ErrorHandlingConfig config) =>
        config.TestInvalidMethods || config.TestMalformedJson || config.TestConnectionInterruption ||
        config.TestTimeoutHandling || config.TestGracefulDegradation || config.CustomErrorScenarios.Count > 0;
}
