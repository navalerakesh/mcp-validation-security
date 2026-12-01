using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Exceptions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Compliance.Spec;
using Mcp.Benchmark.Infrastructure.Registries;
using Mcp.Benchmark.Infrastructure.Utilities;

namespace Mcp.Benchmark.Infrastructure.Rules.Protocol;

public sealed class CaseSensitivityRule : IVersionedValidationRule<ProtocolValidationContext>
{
    private readonly ProtocolRuleMatrixEntry _matrixEntry;

    public CaseSensitivityRule()
        : this(BuiltInProtocolRuleMatrix.GetRequired(BuiltInProtocolRuleMatrix.RuleIds.JsonRpcCaseSensitive))
    {
    }

    internal CaseSensitivityRule(ProtocolRuleMatrixEntry matrixEntry)
    {
        _matrixEntry = matrixEntry ?? throw new ArgumentNullException(nameof(matrixEntry));
    }

    public string Id => _matrixEntry.RuleId;
    public string Description => _matrixEntry.Title;
    public string SpecVersion => _matrixEntry.Applicability.ProtocolVersions.FirstOrDefault() ?? SchemaRegistryProtocolVersions.GetLatestVersion().Value;

    public ValidationRuleDescriptor Descriptor => new()
    {
        RuleId = Id,
        Source = _matrixEntry.Source,
        SpecReference = _matrixEntry.SpecReference
    };

    public ValidationApplicability Applicability => _matrixEntry.Applicability;

    public async Task<RuleResult> EvaluateAsync(ProtocolValidationContext context, CancellationToken cancellationToken)
    {
        // This omits the required jsonrpc member (§4); generic case matching in §2 is only recommended.
        var invalidCase = "{\"JsonRpc\": \"2.0\", \"method\": \"ping\", \"id\": 1}";
        var response = await context.Client.SendRawJsonAsync(context.Endpoint, invalidCase, cancellationToken);

        if (response.ProbeContext?.ResponseClassification == ProbeResponseClassification.PolicyBlocked)
            throw new OperationAdmissionException("Case-sensitivity probe was not admitted.");
        if (response.ProbeContext?.ResponseClassification == ProbeResponseClassification.Timeout)
            throw new TimeoutException("Case-sensitivity response was not observed.");
        if (response.StatusCode <= 0 ||
            response.ProbeContext?.ResponseClassification is ProbeResponseClassification.TransportFailure or
                ProbeResponseClassification.NoResponse or ProbeResponseClassification.TransientFailure or ProbeResponseClassification.ParserBoundary ||
            ValidationReliability.IsAuthenticationStatusCode(response.StatusCode) ||
            ValidationReliability.IsRetryableHttpStatusCode(response.StatusCode))
            throw new HttpRequestException("Case-sensitivity enforcement could not be assessed.", null,
                response.StatusCode > 0 ? (System.Net.HttpStatusCode)response.StatusCode : null);

        // Should fail or be treated as invalid request
        // 406 Not Acceptable is a valid rejection
        if (response.StatusCode == 406) 
        {
            return new RuleResult { IsCompliant = true, ScoreImpact = 0 };
        }

        var classification = JsonRpcResponseInspector.Classify(response);
        if (classification is { Surface: JsonRpcResponseSurface.JsonRpcErrorEnvelope, ErrorCode: -32600 })
        {
            return new RuleResult { IsCompliant = true, ScoreImpact = 0 };
        }

        return new RuleResult 
        { 
            IsCompliant = false, 
            FailureReason = "Server did not reject a request missing the required jsonrpc member with an invalid-request response",
            Severity = ViolationSeverity.Low,
            ScoreImpact = 5.0
        };
    }
}
