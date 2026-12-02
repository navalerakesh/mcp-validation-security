using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Exceptions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Utilities;

namespace Mcp.Benchmark.Infrastructure.Scenarios;

internal sealed class ExtensionResourceReadEvidence(string layer, string scenario, string invalidResponseRule, string specificationUrl)
{
    public List<ValidationCoverageDeclaration> Gaps { get; } = [];
    public List<ValidationObservation> Observations { get; } = [];
    public List<ValidationFinding> Findings { get; } = [];
    public bool Cancelled { get; private set; }

    public void Excluded(string uri) => AddGap(uri, ValidationCoverageStatus.Blocked,
        ValidationOutcome.Blocked, ValidationEvidenceBlocker.ConfigDisabled, "operation-selection");

    public void ParserBoundary(string uri, bool contentObserved) => AddGap(uri, ValidationCoverageStatus.Inconclusive,
        ValidationOutcome.Inconclusive, ValidationEvidenceBlocker.ParserBoundary, "content-analysis-bound", contentObserved);

    public async Task<JsonRpcResponse?> ReadAsync(IMcpHttpClient client, McpServerConfig server, string uri, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var response = await client.CallAsync(server.Endpoint!, McpSpecConstants.ResourceMethods.Read,
                new { uri }, server.Authentication, token);
            if (response.ProbeContext?.ResponseClassification == ProbeResponseClassification.PolicyBlocked)
                AddGap(uri, ValidationCoverageStatus.Blocked, ValidationOutcome.Blocked,
                    ValidationEvidenceBlocker.NoSafeTarget, "admission-blocked");
            else if (AuthenticationChallengeInterpreter.Inspect(response).RequiresAuthentication)
                AddGap(uri, ValidationCoverageStatus.AuthRequired, ValidationOutcome.AuthRequired,
                    ValidationEvidenceBlocker.AuthRequired, "authentication-required");
            else if (response.ResultType == McpResultType.InputRequired ||
                ModernResultSemantics.Assess(response.RawJson, server.ProtocolVersion) is { IsValid: true, ResultType: McpResultType.InputRequired })
                AddGap(uri, ValidationCoverageStatus.Inconclusive, ValidationOutcome.Inconclusive,
                    ValidationEvidenceBlocker.None, "client-input-required");
            else if (response.StatusCode is >= 200 and < 300 && !string.IsNullOrWhiteSpace(response.RawJson) &&
                response.ProbeContext?.ResponseClassification == ProbeResponseClassification.ProtocolError &&
                JsonRpcResponseInspector.Classify(response).Surface != JsonRpcResponseSurface.JsonRpcErrorEnvelope)
            {
                Findings.Add(new()
                {
                    RuleId = invalidResponseRule, Category = layer, Component = uri,
                    Source = ValidationRuleSource.Spec, Severity = ValidationFindingSeverity.High,
                    Summary = "resources/read returned an observed protocol-invalid response; content was not verified.",
                    Recommendation = "Return a valid resources/read response correlated with the requested operation.",
                    SpecReference = specificationUrl, ExcludedFromAggregate = true
                });
                Observations.Add(new()
                {
                    Id = $"{scenario}/invalid-response/{uri}", LayerId = layer, Component = uri, ScenarioId = scenario,
                    ObservationKind = "extension-content-response-invalid", Lane = EvaluationLane.ExtensionReadiness,
                    Origin = EvidenceOrigin.DeterministicObservation, ProbeContexts = [response.ProbeContext],
                    Metadata = new(StringComparer.Ordinal) { ["contentObserved"] = "false", ["outcome"] = ValidationOutcome.Failed.ToString() }
                });
            }
            else if (response.StatusCode <= 0 || !response.IsSuccess || string.IsNullOrWhiteSpace(response.RawJson) ||
                JsonRpcResponseInspector.Classify(response).Surface == JsonRpcResponseSurface.JsonRpcErrorEnvelope ||
                response.ProbeContext?.ResponseClassification is ProbeResponseClassification.Timeout or ProbeResponseClassification.NoResponse)
                AddGap(uri, ValidationCoverageStatus.Unavailable, ValidationOutcome.Unavailable,
                    ValidationReliability.ShouldRetryRpcResponse(response) ? ValidationEvidenceBlocker.TransientFailure : ValidationEvidenceBlocker.TransportError,
                    "content-not-observed");
            else
                return response;
        }
        catch (OperationAdmissionException)
        {
            AddGap(uri, ValidationCoverageStatus.Blocked, ValidationOutcome.Blocked,
                ValidationEvidenceBlocker.NoSafeTarget, "admission-blocked");
        }
        catch (OperationCanceledException)
        {
            Cancelled |= token.IsCancellationRequested;
            AddGap(uri, token.IsCancellationRequested ? ValidationCoverageStatus.Blocked : ValidationCoverageStatus.Inconclusive,
                token.IsCancellationRequested ? ValidationOutcome.Cancelled : ValidationOutcome.Inconclusive,
                ValidationEvidenceBlocker.Timeout, token.IsCancellationRequested ? "cancelled" : "timed-out");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TimeoutException)
        {
            AddGap(uri, ValidationCoverageStatus.Unavailable, ValidationOutcome.Unavailable,
                ValidationEvidenceBlocker.TransportError, "transport-unavailable");
        }
        return null;
    }

    public TestStatus Status(bool observedFailure) => Cancelled ? TestStatus.Cancelled :
        observedFailure ? TestStatus.Failed : Gaps.Count == 0 ? TestStatus.Passed :
        Gaps.All(gap => gap.Status == ValidationCoverageStatus.AuthRequired) ? TestStatus.AuthRequired : TestStatus.Inconclusive;

    public ValidationCoverageDeclaration Aggregate(bool observedFailure) => new()
    {
        LayerId = layer,
        Scope = scenario,
        Status = observedFailure ? ValidationCoverageStatus.Covered :
            Cancelled ? ValidationCoverageStatus.Blocked : Gaps.Count > 0 ? ValidationCoverageStatus.Inconclusive : ValidationCoverageStatus.Covered,
        ObservedOutcome = observedFailure ? ValidationOutcome.Failed :
            Cancelled ? ValidationOutcome.Cancelled : Gaps.Count > 0 ? ValidationOutcome.Inconclusive : ValidationOutcome.Succeeded,
        Lane = EvaluationLane.ExtensionReadiness,
        Origin = EvidenceOrigin.DeterministicObservation,
        Confidence = observedFailure || Gaps.Count == 0 ? EvidenceConfidenceLevel.High : EvidenceConfidenceLevel.None,
        Reason = Gaps.Count > 0 ? "Some admitted extension content was not observed; obtained content findings remain separately recorded." : null
    };

    private void AddGap(string uri, ValidationCoverageStatus status, ValidationOutcome outcome,
        ValidationEvidenceBlocker blocker, string reason, bool contentObserved = false)
    {
        Gaps.Add(new()
        {
            LayerId = layer, Scope = $"{scenario}/{uri}", Status = status, ObservedOutcome = outcome,
            Blocker = blocker, Lane = EvaluationLane.ExtensionReadiness, Origin = EvidenceOrigin.DeterministicObservation,
            Confidence = EvidenceConfidenceLevel.None, Reason = reason
        });
        Observations.Add(new()
        {
            Id = $"{scenario}/unobserved/{uri}", LayerId = layer, Component = uri, ScenarioId = scenario,
            ObservationKind = contentObserved ? "extension-content-analysis-incomplete" : "extension-content-unobserved", Lane = EvaluationLane.ExtensionReadiness,
            Origin = EvidenceOrigin.DeterministicObservation,
            Metadata = new(StringComparer.Ordinal) { ["reason"] = reason, ["outcome"] = outcome.ToString(), ["contentObserved"] = contentObserved ? "true" : "false" }
        });
    }
}
