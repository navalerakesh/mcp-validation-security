using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Utilities;

namespace Mcp.Benchmark.Core.Services;

public static class ValidationComparisonIdentity
{
    public static string ComputeScopeDigest(McpValidatorConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var execution = OperationPolicySnapshot.From(configuration.Execution ?? new ExecutionPolicy());
        return CanonicalJsonDigest.ComputeObject(new
        {
            Revision = "2026-12-01.1",
            Categories = configuration.Validation.Categories,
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
