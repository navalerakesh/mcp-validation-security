using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Utilities;

namespace Mcp.Benchmark.Core.Services;

public static class ValidationComparisonIdentity
{
    public static string ComputeScopeDigest(McpValidatorConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var execution = OperationPolicySnapshot.From(configuration.Execution ?? new ExecutionPolicy());
        var categories = configuration.Validation.Categories;
        if (categories.ToolTesting.AssessmentPlan != null)
        {
            categories = System.Text.Json.JsonSerializer.Deserialize<ValidationScenarios>(
                System.Text.Json.JsonSerializer.Serialize(categories))!;
            categories.ToolTesting.AssessmentPlan!.RecoveryJournalPath = string.Empty;
        }
        return CanonicalJsonDigest.ComputeObject(new
        {
            Revision = "2026-12-01.1",
            Categories = categories,
            Extensions = configuration.Validation.Extensions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            configuration.Server.Profile,
            configuration.Server.TimeoutMs,
            TestExecution = configuration.TestExecution ?? new TestExecutionConfig(),
            execution.Mode,
            execution.ConfirmElevatedRisk,
            execution.AllowPrivateAddresses,
            execution.MaxRequests,
            execution.MaxConcurrency,
            execution.TimeoutSeconds,
            execution.MaxResponseBytes,
            execution.MaxCatalogPayloadCharacters,
            AllowedHosts = execution.AllowedHosts.Order(StringComparer.Ordinal).ToArray(),
            AllowedOrigins = execution.AllowedOrigins.Order(StringComparer.Ordinal).ToArray()
        });
    }
}
