using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Infrastructure.Services.Reporting;

internal static class ReportContextFormatter
{
    internal static string? DescribeReadWorkloadScope(PerformanceTestResult? performance) =>
        performance?.ReadWorkload is { } workload
            ? FormattableString.Invariant($"Selected read workload: {workload.Name}; {performance.LoadTesting.SuccessfulRequests}/{workload.RequestedMeasurements} successful measured reads, {workload.UnconfirmedMeasurements} unconfirmed, {workload.UnstartedMeasurements} not started. Warm-up is separate. This is not target-capacity, broad security or core-conformance assurance.")
            : null;

    internal static string? DescribeReadWorkload(PerformanceTestResult performance)
    {
        if (performance.ReadWorkload is not { } workload) return null;
        return string.Join(" ", new FormattableString[]
        {
            $"Read-operation workload '{workload.Name}' on '{workload.ToolName}': {workload.Model}, {workload.Concurrency} configured measured workers, deadline {workload.DeadlineSeconds}s.",
            $"Effective transport concurrency limit: {workload.EffectiveTransportConcurrency?.ToString(CultureInfo.InvariantCulture) ?? "not recorded"}. This is an admitted client limit, not independently observed target overlap.",
            $"Measured calls: {performance.LoadTesting.TotalRequests}/{workload.RequestedMeasurements} started, {performance.LoadTesting.SuccessfulRequests} successful, {performance.LoadTesting.FailedRequests} failed (including {workload.AssertionFailures} assertion mismatches), {workload.UnconfirmedMeasurements} unconfirmed, {workload.UnstartedMeasurements} not started.",
            $"Warm-up: {workload.Warmup.TotalRequests}/{workload.RequestedWarmups} started, {workload.Warmup.SuccessfulRequests} successful, {workload.WarmupAssertionFailures} assertion mismatches, excluded from measured latency and throughput.",
            $"Latency samples: {performance.LoadTesting.TimingSampleCount ?? 0}; operator average-latency limit: {workload.ResponseTimeThresholdMs}ms (inclusive). Termination: {workload.Termination}."
        }.Select(FormattableString.Invariant)) +
            " Closed-loop throughput includes client overhead and is not arrival-rate capacity. Target telemetry, generator saturation and independent read-only effects were not measured.";
    }

    internal static string FormatTargetEndpoint(McpServerConfig server) =>
        string.Equals(server.Transport, "stdio", StringComparison.OrdinalIgnoreCase)
            ? "STDIO command withheld from shareable report"
            : server.Endpoint ?? "Endpoint unavailable";

    internal static string FormatToolStatus(IndividualToolResult tool) =>
        tool.Status == TestStatus.Skipped && tool.MetadataInspected == true && tool.RecordedCalls == null
            ? "Metadata inspected; not selected for execution"
            : tool.Status.ToString();

    internal static string FormatToolTime(IndividualToolResult tool) =>
        tool.RecordedCalls is { } calls
            ? calls.Dispatched == 0 ? "Not executed"
                : calls.TimingSampleCount == 0 ? "Not recorded"
                : FormattableString.Invariant($"{tool.ExecutionTimeMs:F2} ms total ({calls.TimingSampleCount}/{calls.Dispatched} calls timed)")
            : tool.MetadataInspected.HasValue ? "Not executed"
            : FormattableString.Invariant($"{tool.ExecutionTimeMs:F2} ms");

    internal static string DescribeSecurityMeasurement(ValidationResult result)
    {
        var coverage = ValidationEvidenceSummarizer.Summarize(
            ValidationEvidenceLaneClassifier.BaselineOnly(result.Evidence.Coverage)
                .Where(item => item.LayerId.Contains("security", StringComparison.OrdinalIgnoreCase)));
        var security = result.Assurance.Assessments.SecurityAssurance;
        return FormattableString.Invariant($"Diagnostic score on a 0-100 scale, not a percentage of security controls verified. Recorded security assurance: {security.Status}. Baseline security evidence: {coverage.Covered} covered of {coverage.ApplicableDeclarations} applicable declarations; {coverage.NotApplicable} not applicable. Deterministic control claims: {security.DeterministicControlClaims}. These are separate populations; missing evidence is not a pass. See Coverage and the claims ledger for reasons.");
    }

    internal static string? DescribeSafeInventoryAssurance(ValidationResult result) =>
        result.Assurance.Profile.ProfileId == Mcp.Benchmark.Core.Constants.AssuranceProfileCatalog.Inventory.ProfileId &&
        result.Run.ExecutionMode == ExecutionMode.Safe &&
        result.Assurance.Assessments.CoreConformance.Status == CoreConformanceStatus.Incomplete &&
        result.Assurance.Assessments.SecurityAssurance.Status == SecurityAssuranceStatus.Incomplete &&
        result.Assurance.Assessments.OperationalReadiness.Status == OperationalReadinessStatus.Incomplete
            ? "Discovery and static checks only. Full protocol, security and operational assurance are not established by this Safe inventory."
            : null;

    internal static string FormatClaimOutcome(AssuranceClaimOutcome outcome) => outcome switch
    {
        AssuranceClaimOutcome.ReviewRequired => "Review required",
        AssuranceClaimOutcome.NotApplicable => "Not applicable",
        _ => outcome.ToString()
    };

    internal static string FormatRunTermination(ValidationOutcome? outcome) => outcome switch
    {
        ValidationOutcome.Succeeded => "Execution completed; assurance is assessed separately",
        ValidationOutcome.Cancelled => "Cancelled",
        ValidationOutcome.Error => "Validator error",
        ValidationOutcome.Inconclusive => "Partial execution",
        null => "Not recorded",
        _ => outcome.Value.ToString()
    };

    internal static string FormatMissingEligibilityExplanation(CertificateEligibilityStatus status) =>
        status == CertificateEligibilityStatus.Eligible
            ? "Certificate eligibility requirements for the selected profile are satisfied."
            : "No certificate-eligibility explanation was recorded for this profile.";

    internal static string FormatOperationalMetric(double? value, bool measured, string format, string unit = "") =>
        measured && value is { } number && double.IsFinite(number) && number >= 0
            ? number.ToString(format, CultureInfo.InvariantCulture) + (unit.Length == 0 ? string.Empty : " " + unit)
            : "Unavailable";

    internal static string FormatCatalogBudget(ValidationOperationalMetrics metrics) =>
        !ValidationOperationalMetrics.IsValidCatalogBudget(metrics.CatalogPayloadCharactersReserved, metrics.CatalogPayloadCharacterLimit)
            ? "Native catalog payload budget is invalid"
            : metrics.CatalogPayloadCharacterLimit == null ? "Native catalog payload budget not recorded"
            : FormattableString.Invariant($"{metrics.CatalogPayloadCharactersReserved}/{metrics.CatalogPayloadCharacterLimit} native catalog payload characters reserved; not whole-process memory");

    internal static string FormatMetricWindow(MetricSampleWindow? window) =>
        window is { ObservedCount: >= 0, RetainedCount: >= 0, Capacity: > 0, RejectedCount: >= 0 } &&
        window.RetainedCount <= window.Capacity && window.DiscardedCount >= 0
            ? FormattableString.Invariant($"Most recent {window.RetainedCount} of {window.ObservedCount} observations; {window.DiscardedCount} discarded; {window.RejectedCount} rejected")
            : "Sample window unavailable";

    private const int MaxDisplayValueLength = 180;

    private static readonly string[] PreferredKeyOrder =
    {
        "probeId",
        "method",
        "requestMethod",
        "httpMethod",
        "statusCode",
        "expectedStatusCode",
        "actualStatusCode",
        "contentType",
        "requestedProtocolVersion",
        "serverProtocolVersion",
        "schemaVersion",
        "fallbackApplied",
        "availableProtocolVersions",
        "expected",
        "actual",
        "requestShape",
        "responseShape",
        "uri",
        "endpoint",
        "transport"
    };

    private static readonly Dictionary<string, string> KnownLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["probeId"] = "Probe ID",
        ["method"] = "Method",
        ["requestMethod"] = "Request method",
        ["httpMethod"] = "HTTP method",
        ["statusCode"] = "HTTP status",
        ["expectedStatusCode"] = "Expected status",
        ["actualStatusCode"] = "Actual status",
        ["contentType"] = "Content-Type",
        ["requestedProtocolVersion"] = "Requested protocol",
        ["serverProtocolVersion"] = "Server protocol",
        ["schemaVersion"] = "Schema version",
        ["fallbackApplied"] = "Schema fallback",
        ["availableProtocolVersions"] = "Available protocols",
        ["expected"] = "Expected",
        ["actual"] = "Actual",
        ["requestShape"] = "Request shape",
        ["responseShape"] = "Response shape",
        ["uri"] = "URI",
        ["endpoint"] = "Endpoint",
        ["transport"] = "Transport"
    };

    internal static bool ShouldRenderHumanContext(ComplianceViolation violation)
    {
        return violation.Severity is ViolationSeverity.Critical or ViolationSeverity.High &&
            BuildDisplayItems(violation.Context).Count > 0;
    }

    internal static IReadOnlyList<ReportContextItem> BuildDisplayItems(IReadOnlyDictionary<string, object>? context)
    {
        if (context is null || context.Count == 0)
        {
            return Array.Empty<ReportContextItem>();
        }

        return context
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
            .Select(entry => new
            {
                entry.Key,
                Value = FormatValue(entry.Value)
            })
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Value))
            .OrderBy(entry => GetKeyPriority(entry.Key))
            .ThenBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .Select(entry => new ReportContextItem(ResolveLabel(entry.Key), entry.Value))
            .ToList();
    }

    internal static string FormatMarkdownInline(IReadOnlyDictionary<string, object>? context)
    {
        return string.Join("; ", BuildDisplayItems(context).Select(item => $"**{item.Label}:** `{EscapeMarkdownCode(item.Value)}`"));
    }

    internal static string FormatPlainText(IReadOnlyDictionary<string, object>? context)
    {
        return string.Join("; ", BuildDisplayItems(context).Select(item => $"{item.Label}={item.Value}"));
    }

    private static int GetKeyPriority(string key)
    {
        for (var index = 0; index < PreferredKeyOrder.Length; index++)
        {
            if (string.Equals(PreferredKeyOrder[index], key, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return PreferredKeyOrder.Length;
    }

    private static string ResolveLabel(string key)
    {
        return KnownLabels.TryGetValue(key, out var label) ? label : HumanizeKey(key);
    }

    internal static string HumanizeKey(string key)
    {
        var builder = new StringBuilder(key.Length + 8);
        char previous = '\0';

        foreach (var character in key.Trim())
        {
            if (character is '_' or '-' or '.')
            {
                AppendSpace(builder);
                previous = ' ';
                continue;
            }

            if (char.IsUpper(character) && builder.Length > 0 && previous != ' ' && !char.IsUpper(previous))
            {
                AppendSpace(builder);
            }

            builder.Append(character);
            previous = character;
        }

        var words = builder.ToString().Trim();
        return string.IsNullOrWhiteSpace(words)
            ? key
            : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(words.ToLowerInvariant());
    }

    private static void AppendSpace(StringBuilder builder)
    {
        if (builder.Length > 0 && builder[^1] != ' ')
        {
            builder.Append(' ');
        }
    }

    private static string FormatValue(object? value)
    {
        var formatted = FormatRawValue(value, 0);
        formatted = NormalizeWhitespace(formatted);
        return formatted.Length <= MaxDisplayValueLength
            ? formatted
            : formatted[..MaxDisplayValueLength] + "...";
    }

    private static string FormatRawValue(object? value, int depth)
    {
        if (value is null)
        {
            return string.Empty;
        }

        if (depth > 2)
        {
            return value.ToString() ?? string.Empty;
        }

        return value switch
        {
            string text => text,
            bool flag => flag ? "true" : "false",
            JsonElement element => FormatJsonElement(element),
            IDictionary dictionary => FormatDictionary(dictionary, depth),
            IEnumerable enumerable when value is not string => FormatEnumerable(enumerable, depth),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static string FormatJsonElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => string.Empty,
            _ => element.GetRawText()
        };
    }

    private static string FormatDictionary(IDictionary dictionary, int depth)
    {
        var parts = new List<string>();
        foreach (DictionaryEntry entry in dictionary)
        {
            var key = entry.Key?.ToString();
            var value = FormatRawValue(entry.Value, depth + 1);
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
            {
                parts.Add($"{key}={value}");
            }
        }

        return string.Join(", ", parts);
    }

    private static string FormatEnumerable(IEnumerable enumerable, int depth)
    {
        var parts = new List<string>();
        foreach (var item in enumerable)
        {
            var value = FormatRawValue(item, depth + 1);
            if (!string.IsNullOrWhiteSpace(value))
            {
                parts.Add(value);
            }
        }

        return string.Join(", ", parts);
    }

    private static string NormalizeWhitespace(string value)
    {
        return string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string EscapeMarkdownCode(string value)
    {
        return value.Replace("`", "'");
    }
}

internal sealed record ReportContextItem(string Label, string Value);
