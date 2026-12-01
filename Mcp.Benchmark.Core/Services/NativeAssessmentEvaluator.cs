using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Utilities;

namespace Mcp.Benchmark.Core.Services;

public static class NativeAssessmentEvaluator
{
    public static NativeAssessment Evaluate(ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var required = new List<NativeScopeEvidence>();
        var observed = new List<NativeScopeEvidence>();
        var missing = new List<NativeScopeEvidence>();
        var excluded = new List<NativeScopeEvidence>();
        if (!HasBootstrapEvidence(result))
        {
            var bootstrap = new NativeScopeEvidence
            {
                LayerId = "native-assessment", Scope = "bootstrap-evidence", Outcome = ValidationOutcome.Unavailable,
                Reason = "A successful version-bound initialization or modern discovery record is required."
            };
            required.Add(bootstrap);
            missing.Add(bootstrap);
        }
        var baseline = result.Evidence.Coverage.Where(ValidationEvidenceLaneClassifier.IsBaseline).ToArray();
        var byScope = baseline.ToLookup(item => (item.LayerId, item.Scope));
        var categories = ValidationCategoryCoverageCatalog.Get(result.ValidationConfig.Validation.Categories, result);
        foreach (var category in categories)
        {
            foreach (var check in category.DisabledChecks.Where(check => check != category.MandatoryCheck))
                excluded.Add(new NativeScopeEvidence
                {
                    LayerId = category.LayerId, Scope = $"{category.Scope}/configuration/{check}",
                    Outcome = ValidationOutcome.Skipped,
                    Reason = category.MandatoryForNative && !category.Enabled
                        ? "Disabled configuration flag; the mandatory category remains required and receives no pass credit."
                        : "Optional check explicitly disabled by effective configuration; no pass credit."
                });
            EvaluateScope(category.LayerId, category.Scope, category);
        }
        if (result.Run.NativeScopeInventory == null)
        {
            var inventory = new NativeScopeEvidence
            {
                LayerId = "native-assessment", Scope = "scenario-inventory", Outcome = ValidationOutcome.Unavailable,
                Reason = "The native baseline scenario inventory was not recorded; missing inventory cannot earn pass credit."
            };
            required.Add(inventory);
            missing.Add(inventory);
        }
        foreach (var identity in baseline.Select(item => (item.LayerId, item.Scope))
            .Concat((result.Run.NativeScopeInventory ?? []).Select(item => (item.LayerId, item.Scope))).Distinct()
            .Where(identity => !categories.Any(category => category.LayerId == identity.LayerId && category.Scope == identity.Scope))
            .OrderBy(identity => identity.LayerId, StringComparer.Ordinal).ThenBy(identity => identity.Scope, StringComparer.Ordinal))
            EvaluateScope(identity.LayerId, identity.Scope, null);

        var requiredIdentities = required.Select(scope => (scope.LayerId, scope.Scope)).ToHashSet();
        var failed = required.Concat(observed.Where(scope => requiredIdentities.Contains((scope.LayerId, scope.Scope))))
            .Any(scope => scope.Outcome is ValidationOutcome.Failed or ValidationOutcome.Error);
        var admitted = Enum.IsDefined(result.Run.ExecutionMode) && result.Run.ExecutionMode >= ExecutionMode.Standard;
        var status = failed ? NativeAssessmentStatus.IssuesFound
            : !admitted || required.Count == 0 || missing.Count > 0 ? NativeAssessmentStatus.Incomplete
            : NativeAssessmentStatus.Satisfied;
        return new NativeAssessment
        {
            Status = status, RequiredScopes = required, ObservedScopes = observed, MissingScopes = missing, ExcludedScopes = excluded,
            Reason = !admitted ? "Native assessment requires explicit Standard or Elevated admission."
                : failed ? "Observed native checks found issues in the selected scope."
                : missing.Count > 0 ? "Required native scope has missing, conflicting, or incomplete evidence."
                : "All required native selected-scope diagnostics completed without observed failures; exclusions receive no pass credit."
        };

        void EvaluateScope(string layer, string scope, ValidationCategoryCoverage? category)
        {
            var matches = byScope[(layer, scope)].OrderBy(ValidationEvidenceIdBuilder.ForCoverage, StringComparer.Ordinal).ToArray();
            var evidence = matches.Select(item =>
            {
                var outcome = Outcome(item, out var invalidReason);
                return new NativeScopeEvidence
                {
                    LayerId = layer, Scope = scope, Outcome = outcome,
                    Reason = invalidReason ?? item.Reason ?? "Recorded native coverage outcome.",
                    ConfiguredChecks = category?.ConfiguredChecks ?? [],
                    EvidenceIds = [ValidationEvidenceIdBuilder.ForCoverage(item)]
                };
            }).ToArray();
            observed.AddRange(evidence);
            var outcome = matches.Length == 1 ? evidence[0].Outcome : ValidationOutcome.Inconclusive;
            var reason = matches.Length == 0 ? "Required native scope has no baseline evidence."
                : matches.Length > 1 ? "Duplicate coverage identity cannot establish native satisfaction."
                : evidence[0].Reason;
            if (category is { Enabled: false })
            {
                outcome = ValidationOutcome.Skipped;
                reason = "Category explicitly disabled by effective configuration.";
            }
            var capabilityCategory = category ?? categories.FirstOrDefault(item => item.LayerId == layer && item.Capability != null);
            if (matches.Length == 1 && capabilityCategory is { Enabled: true, Capability: not null } &&
                outcome is ValidationOutcome.Skipped or ValidationOutcome.NotApplicable &&
                result.CapabilitySnapshot?.Payload is { CapabilityDeclarationsAvailable: true } capabilities &&
                !capabilities.AdvertisedCapabilities.Contains(capabilityCategory.Capability, StringComparer.Ordinal))
            {
                outcome = ValidationOutcome.NotApplicable;
                reason = "Recorded authoritative capability declarations explicitly omit this catalog capability.";
            }
            else if (category is { MandatoryForNative: true } && outcome == ValidationOutcome.NotApplicable)
            {
                outcome = ValidationOutcome.Inconclusive;
                reason = "Mandatory scope cannot be not-applicable without recorded authoritative capability absence.";
            }
            if (category is { Enabled: true, Result: null } && outcome == ValidationOutcome.Succeeded)
            {
                outcome = ValidationOutcome.Unavailable;
                reason = "Coverage has no supporting native category result.";
            }
            if (category?.Result is { } categoryResult)
            {
                var categoryOutcome = ValidationOutcomeTaxonomy.From(categoryResult.Status);
                if (categoryOutcome is ValidationOutcome.Failed or ValidationOutcome.Error ||
                    outcome == ValidationOutcome.Succeeded && categoryOutcome != ValidationOutcome.Succeeded)
                {
                    outcome = categoryOutcome;
                    reason = "Supporting native category result retains a non-success outcome.";
                }
            }
            if (category?.Capability != null && outcome == ValidationOutcome.Succeeded)
            {
                var enumeration = category.Result switch
                {
                    ToolTestResult tool => tool.CatalogEnumeration,
                    ResourceTestResult resource => resource.CatalogEnumeration,
                    PromptTestResult prompt => prompt.CatalogEnumeration,
                    _ => null
                };
                if (enumeration is not { IsComplete: true, Termination: CatalogEnumerationTermination.Complete, RejectedItems: 0, RejectedPages: 0 })
                {
                    outcome = enumeration == null ? ValidationOutcome.Unavailable : ValidationOutcome.Inconclusive;
                    reason = "Complete catalog enumeration evidence was not recorded; a category pass alone is insufficient.";
                }
            }
            if (outcome == ValidationOutcome.Succeeded && category?.Result is PerformanceTestResult performance &&
                (performance.MeasurementDisposition != PerformanceMeasurementDisposition.Captured || performance.LoadTesting.TotalRequests <= 0))
            {
                outcome = ValidationOutcome.Unavailable;
                reason = "Performance measurement was not captured; an unmeasured category pass cannot satisfy native scope.";
            }
            var entry = new NativeScopeEvidence
            {
                LayerId = layer, Scope = scope, Outcome = outcome, Reason = reason,
                ConfiguredChecks = category?.ConfiguredChecks ?? [],
                EvidenceIds = evidence.SelectMany(item => item.EvidenceIds).Distinct(StringComparer.Ordinal).ToArray()
            };
            if (category is { Enabled: false, MandatoryForNative: false } ||
                category == null && matches.Length == 1 && matches[0].Status == ValidationCoverageStatus.Skipped &&
                matches[0].Blocker == ValidationEvidenceBlocker.ConfigDisabled)
                excluded.Add(entry);
            else
            {
                required.Add(entry);
                if (outcome is not (ValidationOutcome.Succeeded or ValidationOutcome.Failed or ValidationOutcome.Error or ValidationOutcome.NotApplicable))
                    missing.Add(entry);
            }

        }
    }

    public static bool HasBootstrapEvidence(ValidationResult result) =>
        !string.IsNullOrWhiteSpace(result.ProtocolVersion) &&
        (result.InitializationHandshake is { IsSuccessful: true, Payload: not null } legacy &&
            legacy.Payload.ProtocolVersion == result.ProtocolVersion ||
         result.ModernDiscovery is { IsSuccessful: true, Payload: { IsValid: true } } modern &&
            modern.Payload.SupportedVersions.Contains(result.ProtocolVersion, StringComparer.Ordinal));

    public static bool HasCompleteContract(NativeAssessment assessment) =>
        assessment.Name == NativeAssessment.ContractName &&
        assessment.Revision == NativeAssessment.ContractRevision &&
        assessment.MissingScopes.Count == 0 &&
        assessment.RequiredScopes.Select(scope => (scope.LayerId, scope.Scope)).Distinct().Count() == assessment.RequiredScopes.Count &&
        assessment.RequiredScopes.Any(scope => scope.LayerId == ValidationCategoryCoverageCatalog.ProtocolScope.LayerId &&
            scope.Scope == ValidationCategoryCoverageCatalog.ProtocolScope.Scope && scope.Outcome == ValidationOutcome.Succeeded) &&
        ValidationCategoryCoverageCatalog.MandatoryNativeScopes.All(identity =>
            assessment.RequiredScopes.Count(scope => scope.LayerId == identity.LayerId && scope.Scope == identity.Scope) == 1) &&
        assessment.RequiredScopes.All(scope => scope.Outcome is ValidationOutcome.Succeeded or ValidationOutcome.NotApplicable &&
            scope.EvidenceIds.Count > 0);

    private static ValidationOutcome Outcome(ValidationCoverageDeclaration coverage, out string? invalidReason)
    {
        invalidReason = null;
        try { return coverage.Outcome; }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentOutOfRangeException)
        {
            invalidReason = "Coverage has an invalid or missing observed outcome; no native credit.";
            return ValidationOutcome.Inconclusive;
        }
    }
}
