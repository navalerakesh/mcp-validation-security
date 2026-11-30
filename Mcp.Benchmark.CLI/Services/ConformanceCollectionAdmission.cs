using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Mcp.Benchmark.CLI.Exceptions;
using Mcp.Benchmark.CLI.Models;
using Mcp.Benchmark.CLI.Utilities;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.CLI.Services;

internal static class ConformanceCollectionAdmission
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32
    };

    internal static string CompanionRoot => Path.Combine(AppContext.BaseDirectory, "conformance");

    internal static async Task<ConformanceCollectionConfig> PrepareAsync(
        FileInfo file, ExecutionPlan plan, McpValidatorConfiguration configuration, CancellationToken cancellationToken)
    {
        if (plan.ExecutionMode is not (ExecutionMode.Standard or ExecutionMode.Elevated))
            throw new CliUsageException("External conformance collection requires admitted Standard or Elevated execution.");
        if (string.IsNullOrWhiteSpace(plan.OutputDirectory))
            throw new CliUsageException("External conformance collection requires an explicit --output directory.");
        var categories = configuration.Validation.Categories;
        if (plan.InvocationSelections.Count != 0 ||
            !categories.ToolTesting.TestToolDiscovery || !categories.ToolTesting.TestToolExecution || !categories.ToolTesting.TestParameterValidation ||
            !categories.ResourceTesting.TestResourceDiscovery || !categories.ResourceTesting.TestResourceReading ||
            !categories.ResourceTesting.TestUriValidation || !categories.ResourceTesting.TestSubscriptions ||
            !categories.PromptTesting.TestPromptDiscovery || !categories.PromptTesting.TestPromptExecution || !categories.PromptTesting.TestArgumentValidation)
            throw new CliUsageException("External conformance collection has unsupported scope: restrictive native operation selections cannot be applied to the official suite.");
        if (!string.Equals(plan.Transport, "http", StringComparison.OrdinalIgnoreCase))
            throw new CliUsageException("External conformance collection supports only HTTP targets.");
        if (plan.ResolvedSchemaVersion != OfficialConformanceContract.RequirementSetRevision)
            throw new CliUsageException("External conformance collection supports only the pinned official requirement-set protocol revision.");
        if (plan.MaxRequests < 2)
            throw new CliUsageException("External conformance collection requires at least two target requests, including one reserved native attempt.");

        try
        {
            var json = await BoundedArtifactReader.ReadTextAsync(file, BoundedArtifactReader.MaximumConfigurationBytes, cancellationToken);
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = JsonOptions.MaxDepth });
            RejectDuplicates(document.RootElement);
            var config = JsonSerializer.Deserialize<ConformanceCollectionConfig>(json, JsonOptions)
                ?? throw new JsonException();
            if (config.Target != configuration.Server.Endpoint ||
                !Uri.TryCreate(config.Target, UriKind.Absolute, out var target) ||
                target.AbsoluteUri != config.Target || target.UserInfo.Length != 0 ||
                target.Query.Length != 0 || target.Fragment.Length != 0 ||
                (target.Scheme != "https" && !(target.Scheme == "http" && config.AllowHttp)))
                throw new CliUsageException("Conformance configuration must bind the exact canonical HTTP(S) validation target without userinfo, query, or fragment.");
            if (config.ValidationId != null && config.ValidationId != plan.ValidationId)
                throw new CliUsageException("Conformance configuration validationId does not match the reserved validation run.");
            config.ValidationId = plan.ValidationId;
            if (config.AllowPrivateAddresses && !plan.AllowPrivateAddresses)
                throw new CliUsageException("Conformance configuration cannot broaden private-address admission.");
            if (config.Credential is { } credential &&
                (credential.Target != config.Target || credential.EnvironmentVariable == null ||
                 !Regex.IsMatch(credential.EnvironmentVariable, "^[A-Z][A-Z0-9_]{0,127}$", RegexOptions.CultureInvariant) ||
                 IsRuntimeVariable(credential.EnvironmentVariable)))
                throw new CliUsageException("Conformance credential must be an exact-target, non-runtime environment reference.");
            if (config.CaCertificate is { } ca &&
                (target.Scheme != "https" || ca.Target != config.Target || string.IsNullOrWhiteSpace(ca.FilePath) ||
                 ca.FilePath.Length > 4096 || ca.FilePath.Contains('\0') || !Path.IsPathFullyQualified(ca.FilePath) || !File.Exists(ca.FilePath)))
                throw new CliUsageException("Conformance CA must be an existing absolute file reference bound to the exact target.");

            var expected = OfficialConformanceContract.RequiredServerScenarios.Concat(
                OfficialConformanceContract.NotScoredServerScenarios.Select(item => item.ScenarioId)).ToHashSet(StringComparer.Ordinal);
            if (config.ScenarioAuth == null || config.ScenarioAuth.Count != expected.Count)
                throw new CliUsageException("Conformance configuration requires explicit scenarioAuth for every pinned scenario.");
            foreach (var item in config.ScenarioAuth)
            {
                if (item == null || !expected.Remove(item.ScenarioId) ||
                    item.Intention is not ("credential" or "preserve" or "omit") ||
                    (item.Intention == "credential" && config.Credential == null))
                    throw new CliUsageException("Conformance configuration contains invalid or duplicate scenario authentication intentions.");
            }
            var manifestBytes = await OfficialConformanceCollector.ReadBundledAssetAsync(
                "scripts/conformance-adapter/manifest.json", cancellationToken);
            using var manifest = JsonDocument.Parse(manifestBytes);
            var feasibility = DescribeFeasibility(config, target, manifest.RootElement,
                Mcp.Benchmark.Core.Utilities.CanonicalJsonDigest.ComputeBytes(manifestBytes));
            var limits = manifest.RootElement.GetProperty("limits").EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.GetInt32(), StringComparer.Ordinal);
            if (config.Limits == null) throw new JsonException();
            foreach (var (name, value) in config.Limits)
            {
                if (!limits.TryGetValue(name, out var maximum) || value < 1 || value > maximum)
                    throw new CliUsageException("Conformance configuration contains an unsupported limit.");
                limits[name] = value;
            }
            var requested = limits["maxRequests"];
            limits["maxRequests"] = Math.Min(requested, plan.MaxRequests - 1);
            limits["maxConcurrency"] = Math.Min(limits["maxConcurrency"], plan.MaxConcurrency);
            limits["maxResponseBytes"] = Math.Min(limits["maxResponseBytes"], plan.MaxResponseBytes);
            limits["scenarioTimeoutMs"] = (int)Math.Min(limits["scenarioTimeoutMs"], (long)plan.TimeoutSeconds * 1000);
            config.Limits = limits;
            plan.ConformanceCollection = new ConformanceCollectionPlan
            {
                Feasibility = feasibility,
                ConfigurationSha256 = Mcp.Benchmark.Core.Utilities.CanonicalJsonDigest.ComputeObject(config, JsonOptions),
                TotalTargetRequestBudget = plan.MaxRequests,
                RequestedExternalRequestBudget = requested,
                EffectiveExternalRequestBudget = limits["maxRequests"],
                ReservedNativeRequestBudget = plan.MaxRequests - limits["maxRequests"]
            };
            if (!plan.DryRun && AssuranceProfileCatalog.Resolve(configuration.Assurance.Profile).RequiresOfficialConformance &&
                feasibility.CanCompleteRequiredCollection == false)
                throw new CliUsageException("Required conformance collection is structurally blocked: " +
                    string.Join(", ", feasibility.Prerequisites.Where(item => item.Required && item.Status == "blocked")
                        .Select(item => $"{item.Requirement}:{item.ReasonCode}")) +
                    ". Inspect --dry-run feasibility. Use a separately approved diagnostic scope or qualified imported evidence; do not remove safety restrictions.");
            return config;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new CliUsageException("Conformance configuration is incompatible with the bounded adapter contract.");
        }
    }

    private static ConformanceCollectionFeasibility DescribeFeasibility(
        ConformanceCollectionConfig config, Uri target, JsonElement manifest, string manifestSha256)
    {
        var prerequisites = new List<ConformanceCollectionPrerequisite>();
        foreach (var condition in manifest.GetProperty("requestPathAudit").GetProperty("conditional").EnumerateArray())
        {
            var scenario = condition.GetProperty("scenarioId").GetString()!;
            var required = OfficialConformanceContract.RequiredServerScenarios.Contains(scenario, StringComparer.Ordinal);
            if (condition.TryGetProperty("requiredIntention", out var intention) &&
                config.ScenarioAuth.Single(item => item.ScenarioId == scenario).Intention != intention.GetString())
                prerequisites.Add(new(scenario, required, "blocked", condition.GetProperty("credentialBlockReason").GetString()!,
                    "This scenario requires credential-free omit. Review its separate authority; do not forward positive credentials into Host/Origin tests.", "assessment-operator"));
            if (condition.TryGetProperty("allowedHostnames", out var hosts) &&
                !hosts.EnumerateArray().Any(host => host.GetString() == target.Host))
                prerequisites.Add(new(scenario, required, "blocked", condition.GetProperty("targetBlockReason").GetString()!,
                    "The shipped collector cannot complete this requirement for the unchanged remote target. Use explicit partial diagnostics or an independently qualified evidence path; do not relabel a proxy as the target.", "assessment-operator"));
            if (condition.GetProperty("kind").GetString() == "node-http")
                prerequisites.Add(new(scenario, required, "unknown", "runtime-not-probed",
                    "Verify Node against the adapter's qualifiedRuntimeVersions before execution. Offline planning does not start the runtime.", "runtime-operator"));
        }
        prerequisites.Add(new("official-fixtures", true, "unknown", "fixtures-not-observed",
            "Provision the pinned scenario fixtures or retain missing prerequisites as evidence debt. Catalog discovery does not prove fixture availability.", "fixture-operator"));
        prerequisites.Add(new("node-npm", true, "unknown", "runtime-not-probed",
            "Provide the supported Node/npm installation. No subprocess or package setup is performed by this plan.", "runtime-operator"));
        if (config.Credential != null)
            prerequisites.Add(new("credential", true, "unknown", "credential-not-validated",
                "Provision the referenced credential privately. Configuration does not prove token validity, scope or target authorization.", "identity-operator"));
        return new(manifest.GetProperty("revision").GetString()!,
            manifestSha256,
            prerequisites.Any(item => item.Required && item.Status == "blocked") ? false : null,
            false, prerequisites);
    }

    internal static bool IsRuntimeVariable(string name) =>
        name.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("NPM_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("SSL_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("LD_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase) ||
        new[] { "PATH", "HOME", "SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT", "TMP", "TEMP", "TMPDIR" }
            .Contains(name, StringComparer.OrdinalIgnoreCase);

    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException();
                RejectDuplicates(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicates(item);
    }
}
