using System.Text.Json;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Registries;
using Mcp.Benchmark.Infrastructure.Services;
using Mcp.Benchmark.Infrastructure.Utilities;

namespace Mcp.Benchmark.Infrastructure.Validators;

public partial class ToolValidator
{
    private async Task<ToolTestResult> ExecuteAssessmentPlanAsync(McpServerConfig server, ToolTestingConfig config,
        List<ToolInfo> tools, ToolTestResult result, bool selectionResolved, CancellationToken token, CancellationToken runToken)
    {
        var cases = SavedAssessmentPlans.Capture(config);
        using var localJournal = SavedAssessmentJournal.Current == null ? SavedAssessmentJournal.Begin(config, server) : null;
        var journal = SavedAssessmentJournal.Current!;
        result.AssessmentCases = journal.Evidence;
        var outputs = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        var verifiedOwners = new HashSet<string>(StringComparer.Ordinal);
        var quarantinedOwners = new HashSet<string>(StringComparer.Ordinal);
        var canRetainBinding = Http.McpAuthenticationHelper.CreatePrivateValueRetentionGuard(server);
        var catalog = new List<IndividualToolResult>();
        foreach (var tool in tools)
        {
            if (token.IsCancellationRequested)
            {
                catalog.Add(new()
                {
                    ToolName = tool.Name, DiscoveredCorrectly = true, MetadataInspected = false,
                    Status = runToken.IsCancellationRequested ? TestStatus.Cancelled : TestStatus.Inconclusive,
                    Issues = ["Tool was discovered; metadata inspection was interrupted and invocation was not attempted."]
                });
                continue;
            }
            var metadata = await ValidateIndividualToolAsync(server, tool, config,
                new Dictionary<string, CapturedToolScenario>(StringComparer.Ordinal), token, invocationSelected: false);
            metadata.MetadataInspected = true;
            ApplyGuidelineFindings(result, tool, metadata, config.CapabilitySnapshot);
            catalog.Add(metadata);
        }
        var uniqueMetadata = catalog.GroupBy(item => item.ToolName, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var recordedCalls = cases.Select(item => item.ToolName).Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, _ => new ToolCallObservationCounts(), StringComparer.Ordinal);
        var observations = cases.ToDictionary(item => item.Id, item => new IndividualToolResult
        {
            ToolName = item.ToolName, Status = TestStatus.Inconclusive,
            DiscoveredCorrectly = tools.Count(tool => tool.Name == item.ToolName) == 1
        }, StringComparer.Ordinal);
        var failed = !selectionResolved;
        var shape = BuiltInProtocolFeaturePack.GetToolStructuredOutputShape(
            Mcp.Compliance.Spec.SchemaRegistryProtocolVersions.NormalizeRequestedVersion(server.ProtocolVersion, _schemaRegistry));
        foreach (var item in cases)
        {
            var evidence = result.AssessmentCases.Single(value => value.CaseId == item.Id);
            var observation = observations[item.Id];
            var cleanup = item.Operation is AssessmentOperation.Cleanup or AssessmentOperation.VerifyCleanup;
            if (journal.PersistenceFailed)
            {
                evidence.Summary = "Private journal persistence failed permanently; no further target dispatch is admitted.";
                continue;
            }
            if (token.IsCancellationRequested)
            {
                evidence.Outcome = runToken.IsCancellationRequested ? ValidationOutcome.Cancelled : ValidationOutcome.Inconclusive;
                evidence.Summary = runToken.IsCancellationRequested
                    ? "Cancelled: no new verification, dependent or cleanup calls were dispatched."
                    : "The operation deadline expired: no further verification, dependent or cleanup calls were admitted.";
                continue;
            }
            if (!selectionResolved || failed && !cleanup || item.DependsOn.Any(id => !outputs.ContainsKey(id)))
            {
                evidence.Summary = "Blocked by an unavailable completed dependency or unbound catalog; no call was dispatched.";
                continue;
            }
            if (item.Operation is AssessmentOperation.Update or AssessmentOperation.Cleanup &&
                (!verifiedOwners.Contains(item.OwnedBy!) || quarantinedOwners.Contains(item.OwnedBy!)))
            {
                evidence.Summary = "Run-owned identity is unverified or quarantined after an uncertain mutation; separate recovery approval and fresh identity/state verification are required.";
                failed = true;
                continue;
            }
            var tool = tools.Single(value => value.Name == item.ToolName);
            var metadata = uniqueMetadata.GetValueOrDefault(item.ToolName);
            observation.MetadataValid = metadata?.MetadataValid == true;
            observation.ReadOnlyHint = tool.ReadOnlyHint;
            observation.DestructiveHint = tool.DestructiveHint;
            observation.Description = tool.Description;
            observation.DisplayTitle = tool.DisplayTitle;
            observation.OpenWorldHint = tool.OpenWorldHint;
            observation.IdempotentHint = tool.IdempotentHint;
            observation.InputParameterNames = GetInputParameterNames(tool);
            if (!observation.MetadataValid ||
                item.Operation is AssessmentOperation.Read or AssessmentOperation.VerifyCleanup &&
                (tool.ReadOnlyHint != true || tool.DestructiveHint == true))
            {
                evidence.Summary = "The catalog did not establish the admitted metadata/read-only contract; no call was dispatched.";
                if (!observation.MetadataValid)
                {
                    observation.Status = metadata?.Status ?? TestStatus.Inconclusive;
                    evidence.Outcome = observation.Status == TestStatus.Failed ? ValidationOutcome.Failed : ValidationOutcome.Inconclusive;
                }
                failed = true;
                continue;
            }
            var arguments = item.Arguments.EnumerateObject().ToDictionary(property => property.Name, property => (object)property.Value.Clone(), StringComparer.Ordinal);
            var bindingsValid = true;
            foreach (var (name, binding) in item.Bindings)
            {
                if (!outputs.TryGetValue(binding.CaseId, out var output) || !output.TryGetValue(SavedAssessmentPlans.BindingIdentity(binding), out var value))
                { bindingsValid = false; break; }
                arguments.Add(name, value.Clone());
            }
            if (item.RunOwnerArgument != null) arguments.Add(item.RunOwnerArgument, journal.RunOwner);
            IReadOnlyDictionary<string, CapturedToolScenario> explicitInputs;
            ToolCallParameters? parameters;
            try
            {
                explicitInputs = ToolScenarioInputs.CaptureScenarios(new()
                {
                    CustomScenarios = [new() { ToolName = item.ToolName, Parameters = arguments }]
                });
                if (!bindingsValid || !TryCreateToolCallParams(tool, server, explicitInputs, out parameters))
                {
                    evidence.Summary = "Private bound arguments did not satisfy the bounded type/schema contract; no call was dispatched.";
                    failed = true;
                    continue;
                }
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
            {
                evidence.Summary = "Private bound arguments did not satisfy the bounded type/schema contract; no call was dispatched.";
                failed = true;
                continue;
            }
            var writes = item.Operation is AssessmentOperation.Create or AssessmentOperation.Update or AssessmentOperation.Cleanup;
            var dispatched = false;
            using var caseScope = ValidationInvocationScope.BeginAssessmentCase(item.Id, item.ToolName, explicitInputs[item.ToolName].Arguments);
            using var dispatchObservation = ValidationDispatchBoundary.ObserveDispatch(() =>
            {
                if (dispatched) throw new InvalidOperationException("Saved assessment cases do not admit automatic replay.");
                journal.Append(new { kind = "dispatch", caseId = item.Id, effect = writes ? "uncertain" : "read", ownedBy = item.OwnedBy });
                dispatched = true;
                recordedCalls[item.ToolName].Dispatched++;
                evidence.Effect = writes ? "uncertain" : "read-dispatched";
                if (writes)
                    journal.Evidence.Single(value => value.CaseId == (item.OwnedBy ?? item.Id)).OutstandingCleanup = true;
            });
            try
            {
                token.ThrowIfCancellationRequested();
                using var responseWindow = ValidationDispatchBoundary.CreateResponseWindow(token);
                var response = await ExecuteToolCallAsync(server, parameters, explicitInputs, true, responseWindow.Token);
                if (dispatched && response.ElapsedMs is { } elapsed && double.IsFinite(elapsed) && elapsed >= 0)
                {
                    observation.ExecutionTimeMs = elapsed;
                    recordedCalls[item.ToolName].TimingSampleCount++;
                }
                // Unit-test transports may not expose the actual dispatch hook. They cannot establish a write effect.
                var validation = response.RawJson is { Length: > 0 and <= ExecutionPolicyDefaults.DefaultMaxResponseBytes } raw &&
                    System.Text.Encoding.UTF8.GetByteCount(raw) <= ExecutionPolicyDefaults.DefaultMaxResponseBytes
                    ? ContentExecutionEvidence.ValidateCompletedResponse(response, server.ProtocolVersion,
                        "CallToolResult", _schemaRegistry, _schemaValidator) : null;
                JsonElement completed = default;
                if (response.IsSuccess && validation?.IsValid == true)
                {
                    using var document = JsonDocument.Parse(response.RawJson!,
                        new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
                    if (!document.RootElement.TryGetProperty("error", out _) &&
                        document.RootElement.TryGetProperty("result", out var payload))
                        completed = payload.Clone();
                }
                var applicationError = completed.ValueKind == JsonValueKind.Object &&
                    completed.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True;
                var valid = completed.ValueKind == JsonValueKind.Object && response.StatusCode > 0 &&
                    (!Mcp.Compliance.Spec.ProtocolEraVersions.IsModern(server.ProtocolVersion) ||
                     completed.TryGetProperty("resultType", out var resultType) && resultType.ValueKind == JsonValueKind.String &&
                     resultType.ValueEquals("complete"));
                if (valid && !applicationError)
                {
                    ValidatePositiveToolResponse(response, tool, observation, shape, server.ProtocolVersion);
                    valid = observation.ExecutionSuccessful;
                }
                var expected = valid && applicationError == (item.ExpectedOutcome == AssessmentExpectedOutcome.ApplicationError);
                if (valid && dispatched)
                {
                    if (applicationError) recordedCalls[item.ToolName].CompletedWithApplicationError++;
                    else if (observation.ExecutionSuccessful) recordedCalls[item.ToolName].CompletedSuccessfully++;
                }
                if (applicationError && valid) observation.Status = expected ? TestStatus.Passed : TestStatus.Failed;
                evidence.Outcome = !valid ? ValidationOutcome.Inconclusive : expected ? ValidationOutcome.Succeeded : ValidationOutcome.Failed;
                if (AuthenticationChallengeInterpreter.Inspect(response).RequiresAuthentication)
                    evidence.Outcome = ValidationOutcome.AuthRequired;
                if (valid && !applicationError && dispatched && writes) evidence.Effect = "target-reported-completed";
                if (dispatched && writes && evidence.Effect == "uncertain")
                {
                    var owner = item.OwnedBy ?? item.Id;
                    quarantinedOwners.Add(owner);
                    verifiedOwners.Remove(owner);
                }
                var selectedResult = completed;
                if (valid && item.ResultSource == "text-content-json")
                {
                    valid = TryDecodeResultText(completed, out selectedResult);
                    if (!valid) evidence.Outcome = ValidationOutcome.Inconclusive;
                }
                if (expected && item.Assertion != null)
                    evidence.Outcome = valid ? OperatorResultAssertions.EvaluateCompleted(item.ToolName, item.Assertion, selectedResult).Outcome
                        : ValidationOutcome.Inconclusive;
                if (valid && expected && item.VerifyRunOwnerPointer != null)
                {
                    var ownerAssertion = OperatorResultAssertions.Capture(new()
                    { Pointer = item.VerifyRunOwnerPointer, Expected = JsonSerializer.SerializeToElement(journal.RunOwner) });
                    if (OperatorResultAssertions.EvaluateCompleted(item.ToolName, ownerAssertion, selectedResult).Outcome != ValidationOutcome.Succeeded)
                        evidence.Outcome = ValidationOutcome.Failed;
                    else if (evidence.Outcome == ValidationOutcome.Succeeded) verifiedOwners.Add(item.OwnedBy!);
                }
                if (item.Operation == AssessmentOperation.VerifyCleanup && evidence.Outcome == ValidationOutcome.Succeeded &&
                    !quarantinedOwners.Contains(item.OwnedBy!))
                    journal.Evidence.Single(value => value.CaseId == item.OwnedBy).OutstandingCleanup = false;
                evidence.Summary = evidence.Outcome == ValidationOutcome.Succeeded
                    ? "Expected completed outcome observed against operator inputs; target read-back is not independent effect evidence."
                    : "Expected completed outcome was not established; RPC, transport and invalid responses are not expected application errors.";
                var unsafeBinding = false;
                bool Retain(JsonElement value)
                {
                    var permitted = canRetainBinding(value);
                    unsafeBinding |= !permitted;
                    return permitted;
                }
                var captured = cases.SelectMany(next => next.Bindings.Values).Where(binding => binding.CaseId == item.Id)
                    .DistinctBy(SavedAssessmentPlans.BindingIdentity)
                    .Select(binding =>
                    {
                        JsonElement? retained = null;
                        AssessmentBindingFailure? failure = null;
                        if (valid)
                        {
                            if (SavedAssessmentPlans.TrySelect(selectedResult, binding, out var value, out failure, Retain))
                                retained = value;
                            else evidence.BindingFailure ??= failure;
                        }
                        return new { bindingSha256 = SavedAssessmentPlans.BindingIdentity(binding), binding.Pointer, binding.Type,
                            value = retained, failure };
                    }).ToArray();
                if (evidence.BindingFailure is { } bindingFailure)
                {
                    evidence.Outcome = ValidationOutcome.Inconclusive;
                    evidence.Summary = $"Completed response did not establish a required output binding ({bindingFailure}). " +
                        "No substitute identity was used; dependent work remains unexecuted.";
                }
                if (unsafeBinding)
                {
                    evidence.Outcome = ValidationOutcome.Inconclusive;
                    evidence.Summary = "A binding could not be safely retained under the available credential context. No executable replacement was created; separate recovery requires an operator-verified identity.";
                    if (dispatched && writes)
                    {
                        evidence.Effect = "uncertain";
                        var owner = item.OwnedBy ?? item.Id;
                        quarantinedOwners.Add(owner);
                        verifiedOwners.Remove(owner);
                    }
                }
                if (valid && !unsafeBinding)
                    outputs[item.Id] = captured.Where(value => value.value != null)
                        .ToDictionary(value => value.bindingSha256, value => value.value!.Value.Clone(), StringComparer.Ordinal);
                journal.Append(new { kind = "result", caseId = item.Id, evidence.Outcome, evidence.Effect,
                    ownedBy = item.OwnedBy, ownershipVerified = item.OwnedBy != null && verifiedOwners.Contains(item.OwnedBy),
                    captured = item.Operation == AssessmentOperation.Create ? captured : [] });
                failed |= evidence.Outcome != ValidationOutcome.Succeeded;
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or JsonException or
                InvalidOperationException or Mcp.Benchmark.Core.Exceptions.OperationAdmissionException or System.Net.Http.HttpRequestException or TimeoutException)
            {
                evidence.Outcome = runToken.IsCancellationRequested ? ValidationOutcome.Cancelled : ValidationOutcome.Inconclusive;
                evidence.Summary = dispatched && writes
                    ? "Dispatched write has no conclusive completed result; effect is uncertain. Separate recovery approval and identity/state verification required."
                    : "Case interrupted or admission failed; no completed result was established.";
                failed = true;
                observation.Status = evidence.Outcome == ValidationOutcome.Cancelled ? TestStatus.Cancelled : TestStatus.Inconclusive;
                if (dispatched && writes)
                {
                    evidence.Effect = "uncertain";
                    var owner = item.OwnedBy ?? item.Id;
                    quarantinedOwners.Add(owner);
                    verifiedOwners.Remove(owner);
                }
                if (!journal.PersistenceFailed)
                    journal.Append(new { kind = "interrupted", caseId = item.Id, evidence.Outcome, evidence.Effect });
            }
        }
        SavedAssessmentPlans.FinalizeResiduals(journal.Evidence);
        foreach (var group in cases.GroupBy(item => item.ToolName, StringComparer.Ordinal))
        {
            var members = group.Select(item => observations[item.Id]).ToArray();
            var metadata = uniqueMetadata.GetValueOrDefault(group.Key);
            var counts = recordedCalls[group.Key];
            var aggregate = new IndividualToolResult
            {
                ToolName = group.Key, DiscoveredCorrectly = members.All(item => item.DiscoveredCorrectly),
                MetadataValid = metadata?.MetadataValid == true,
                MetadataInspected = metadata?.MetadataInspected,
                ExecutionSuccessful = counts.CompletedSuccessfully > 0,
                RecordedCalls = counts,
                ExecutionTimeMs = members.Sum(item => item.ExecutionTimeMs),
                Status = ContentExecutionEvidence.Aggregate(group.Select(item =>
                    result.AssessmentCases.Single(evidence => evidence.CaseId == item.Id).Outcome switch
                    {
                        ValidationOutcome.Cancelled => TestStatus.Cancelled,
                        ValidationOutcome.AuthRequired => TestStatus.AuthRequired,
                        _ => observations[item.Id].Status
                    })),
                ReadOnlyHint = metadata?.ReadOnlyHint, DestructiveHint = metadata?.DestructiveHint,
                Description = metadata?.Description, DisplayTitle = metadata?.DisplayTitle,
                OpenWorldHint = metadata?.OpenWorldHint, IdempotentHint = metadata?.IdempotentHint,
                InputParameterNames = metadata?.InputParameterNames ?? []
            };
            if (metadata?.Status == TestStatus.Failed) aggregate.Status = TestStatus.Failed;
            aggregate.Findings.AddRange(metadata?.Findings ?? []);
            aggregate.Findings.AddRange(members.SelectMany(item => item.Findings).DistinctBy(item => (item.RuleId, item.Summary)));
            aggregate.Issues.AddRange(members.SelectMany(item => item.Issues).Distinct(StringComparer.Ordinal));
            result.ToolResults.Add(aggregate);
        }
        var selectedNames = recordedCalls.Keys.ToHashSet(StringComparer.Ordinal);
        result.ToolResults.AddRange(catalog.Where(item => !selectedNames.Contains(item.ToolName)));
        if (!journal.PersistenceFailed)
            journal.Append(new { kind = "terminal", cancelled = runToken.IsCancellationRequested, cases = journal.Evidence });
        result.ToolsTestPassed = result.ToolResults.Count(item => item.Status == TestStatus.Passed);
        result.ToolsTestFailed += result.ToolResults.Count(item => item.Status == TestStatus.Failed);
        result.Score = _scoringStrategy.CalculateScore(result);
        result.Status = journal.PersistenceFailed ? TestStatus.Error : runToken.IsCancellationRequested ? TestStatus.Cancelled :
            token.IsCancellationRequested ? TestStatus.Inconclusive :
            DetermineAggregateToolStatus(result.ToolResults, result.ToolsTestFailed);
        if (result.Status == TestStatus.Passed && result.AssessmentCases.Any(item => item.OutstandingCleanup))
            result.Status = TestStatus.Inconclusive;
        result.Issues.Add($"Saved assessment: {result.Status}; outstanding cleanup: {result.AssessmentCases.Count(item => item.OutstandingCleanup)}. Recovery requires separate approval; public reports are not execution authority.");
        return result;
    }

    private static bool TryDecodeResultText(JsonElement completed, out JsonElement selected)
    {
        selected = default;
        if (!completed.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array || content.GetArrayLength() != 1 ||
            !content[0].TryGetProperty("type", out var type) || !type.ValueEquals("text") ||
            !content[0].TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
            text.GetString() is not { Length: <= ToolScenarioInputs.MaximumArgumentBytes } json ||
            System.Text.Encoding.UTF8.GetByteCount(json) > ToolScenarioInputs.MaximumArgumentBytes)
            return false;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = ToolScenarioInputs.MaximumArgumentDepth, AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return false;
            selected = document.RootElement.Clone();
            return true;
        }
        catch (JsonException) { return false; }
    }
}
