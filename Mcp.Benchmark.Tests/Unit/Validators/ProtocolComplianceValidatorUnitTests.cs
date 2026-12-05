using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Compliance.Spec;
using Mcp.Benchmark.Infrastructure.Registries;
using Mcp.Benchmark.Infrastructure.Services;
using Mcp.Benchmark.Infrastructure.Validators;
using Mcp.Benchmark.Infrastructure.Rules.Protocol;
using Mcp.Benchmark.Infrastructure.Services.Reporting;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Mcp.Benchmark.Tests.Unit;

public class ProtocolComplianceValidatorUnitTests : IDisposable
{
    [Theory]
    [InlineData(400, false, "transport rejection", TestStatus.Skipped)]
    [InlineData(406, false, "transport rejection", TestStatus.Skipped)]
    [InlineData(202, true, "", TestStatus.Passed)]
    [InlineData(202, true, "unexpected response body", TestStatus.Failed)]
    [InlineData(200, true, "unexpected response body", TestStatus.Failed)]
    public async Task NotificationProbe_ShouldDistinguishTransportRejectionFromAnAcceptedReply(
        int status, bool accepted, string body, TestStatus expected)
    {
        _mcpHttpClientMock.Setup(client => client.SendRawJsonAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>(), true)).ReturnsAsync(new JsonRpcResponse
        {
            StatusCode = status, IsSuccess = accepted, RawJson = body
        });
        var result = await CreateValidator().ValidateNotificationHandlingAsync(
            new() { Endpoint = "https://owned.invalid/mcp", Transport = "http", ProtocolVersion = "2025-11-25" },
            new() { AdmittedExecutionMode = ExecutionMode.Standard });
        result.Status.Should().Be(expected);
        if (expected == TestStatus.Skipped)
        {
            result.Violations.Should().BeEmpty();
            result.Message.Should().Contain("not accepted");
        }
        else if (expected == TestStatus.Failed) result.Violations.Should().ContainSingle();
    }

    [Fact]
    public async Task RestrictedInputScope_ShouldRetainProtocolProbeDebtWithoutAFrameworkError()
    {
        _mcpHttpClientMock.Setup(client => client.ValidateErrorCodesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Mcp.Benchmark.Core.Exceptions.OperationAdmissionException("private-scope-canary"));
        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new() { Endpoint = "https://owned.invalid/mcp", Transport = "http", ProtocolVersion = "2026-07-28" },
            new() { AdmittedExecutionMode = ExecutionMode.Standard });
        result.Status.Should().Be(TestStatus.Inconclusive);
        result.Violations.Should().BeEmpty();
        result.CriticalErrors.Should().BeEmpty();
        result.Findings.Should().ContainSingle().Which.ObservedOutcome.Should().Be(ValidationOutcome.Blocked);
        JsonSerializer.Serialize(result).Should().NotContain("private-scope-canary");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyProbes_ShouldAttributeTheActualRequirementRatherThanSeverity(bool contentType)
    {
        if (contentType)
            _mcpHttpClientMock.Setup(client => client.SendAsync(It.IsAny<string>(), It.IsAny<HttpContent>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        else
            _mcpHttpClientMock.Setup(client => client.SendRawJsonAsync(It.IsAny<string>(),
                    It.Is<string>(raw => raw.Contains("\"JsonRpc\"", StringComparison.Ordinal)),
                    It.IsAny<CancellationToken>(), It.IsAny<bool>()))
                .ReturnsAsync(CreateSuccessResponse("""{"jsonrpc":"2.0","id":1,"result":{}}"""));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = "2025-11-25" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });
        if (contentType)
        {
            result.Violations.Should().NotContain(violation => violation.CheckId == ValidationConstants.CheckIds.HttpContentType);
            result.Findings.Should().ContainSingle(finding =>
                finding.RuleId == BuiltInProtocolRuleMatrix.RuleIds.HttpRequestContentType &&
                finding.Source == ValidationRuleSource.Guideline && finding.Requirement == null);
        }
        else
        {
            var violation = result.Violations.Should().ContainSingle(violation =>
                violation.CheckId == BuiltInProtocolRuleMatrix.RuleIds.JsonRpcCaseSensitive).Subject;
            violation.Requirement.Should().Be(ProtocolRuleRequirement.Must);
            violation.RequirementRevision.Should().Be("2013-01-04");
            violation.Description.Should().Contain("required jsonrpc member");
            AssuranceClaimProjector.Project(new ValidationResult { ProtocolCompliance = result })
                .Should().Contain(claim => claim.Source.Revision == "2013-01-04" &&
                    claim.RequirementLevel == AssuranceRequirementLevel.Must && claim.Outcome == AssuranceClaimOutcome.Violated);
        }
    }

    [Fact]
    public async Task InitializeRequiredFields_ShouldRetainSchemaAttributionAtMediumSeverity()
    {
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("""{"jsonrpc":"2.0","id":"init","result":{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{}}}"""));
        var result = await CreateValidator().ValidateInitializationAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = "2025-11-25" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });
        result.Violations.Should().HaveCount(2).And.OnlyContain(violation =>
            violation.Severity == ViolationSeverity.Medium && violation.Requirement == ProtocolRuleRequirement.Must &&
            violation.RequirementRevision == "2025-11-25");
    }

    [Theory]
    [InlineData("2025-11-25", ValidationConstants.Methods.Ping)]
    [InlineData("2026-07-28", ValidationConstants.Methods.ServerDiscover)]
    public async Task FormatProbes_ShouldUseTheResolvedProtocolEra(string version, string method)
    {
        await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = version },
            new ProtocolComplianceConfig { ProtocolVersion = version, TestJsonRpcCompliance = true, TestMessageFormat = true,
                AdmittedExecutionMode = ExecutionMode.Standard });

        _mcpHttpClientMock.Verify(client => client.CallAsync(It.IsAny<string>(), method, It.IsAny<object?>(), It.IsAny<CancellationToken>()), Times.AtLeast(2));
        if (method == ValidationConstants.Methods.ServerDiscover)
            _mcpHttpClientMock.Verify(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Ping,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, 415, "", true)]
    [InlineData(true, 406, "", true)]
    [InlineData(true, 200, "", false)]
    [InlineData(true, 400, "", false)]
    [InlineData(false, 406, "", true)]
    [InlineData(false, 400, "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32600,\"message\":\"invalid\"},\"id\":null}", true)]
    [InlineData(false, 200, "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":1}", false)]
    [InlineData(false, 400, "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32601,\"message\":\"wrong\"},\"id\":1}", false)]
    [InlineData(false, 400, "<html>rejected</html>", false)]
    [InlineData(false, 200, "{\"error\":\"invalid\"}", false)]
    public async Task LegacyProtocolRule_ObservedResponse_ShouldPreserveVerdict(bool contentType, int status, string body, bool expected)
    {
        IValidationRule<ProtocolValidationContext> rule = contentType ? new ContentTypeRule() : new CaseSensitivityRule();
        _mcpHttpClientMock.Setup(client => client.SendAsync(It.IsAny<string>(), It.IsAny<HttpContent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HttpResponseMessage((System.Net.HttpStatusCode)status));
        _mcpHttpClientMock.Setup(client => client.SendRawJsonAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = status, IsSuccess = status < 300, RawJson = body });

        var result = await rule.EvaluateAsync(new ProtocolValidationContext(_mcpHttpClientMock.Object, "https://example.test/mcp"),
            CancellationToken.None);

        result.IsCompliant.Should().Be(expected);
    }

    [Theory]
    [InlineData(true, 401, ProbeResponseClassification.AuthenticationChallenge)]
    [InlineData(true, 403, ProbeResponseClassification.AuthenticationChallenge)]
    [InlineData(true, 429, ProbeResponseClassification.TransientFailure)]
    [InlineData(true, 503, ProbeResponseClassification.TransientFailure)]
    [InlineData(true, -1, ProbeResponseClassification.PolicyBlocked)]
    [InlineData(true, -1, ProbeResponseClassification.Timeout)]
    [InlineData(true, -1, ProbeResponseClassification.TransportFailure)]
    [InlineData(false, 401, ProbeResponseClassification.AuthenticationChallenge)]
    [InlineData(false, 403, ProbeResponseClassification.AuthenticationChallenge)]
    [InlineData(false, 429, ProbeResponseClassification.TransientFailure)]
    [InlineData(false, 503, ProbeResponseClassification.TransientFailure)]
    [InlineData(false, -1, ProbeResponseClassification.PolicyBlocked)]
    [InlineData(false, -1, ProbeResponseClassification.Timeout)]
    [InlineData(false, -1, ProbeResponseClassification.TransportFailure)]
    public async Task LegacyProtocolRule_Unavailable_ShouldPreserveDebt(bool contentType, int status, ProbeResponseClassification classification)
    {
        if (contentType)
        {
            var setup = _mcpHttpClientMock.Setup(client =>
                client.SendAsync(It.IsAny<string>(), It.IsAny<HttpContent>(), It.IsAny<CancellationToken>()));
            if (status > 0) setup.ReturnsAsync(new HttpResponseMessage((System.Net.HttpStatusCode)status));
            else setup.ThrowsAsync(classification switch
            {
                ProbeResponseClassification.PolicyBlocked => new Mcp.Benchmark.Core.Exceptions.OperationAdmissionException("Owned admission denial"),
                ProbeResponseClassification.Timeout => new TimeoutException("Owned timeout"),
                _ => new HttpRequestException("Owned transport interruption")
            });
        }
        else
        {
            _mcpHttpClientMock.Setup(client => client.SendRawJsonAsync(It.IsAny<string>(),
                    It.Is<string>(raw => raw.Contains("\"JsonRpc\"", StringComparison.Ordinal)),
                    It.IsAny<CancellationToken>(), It.IsAny<bool>()))
                .ReturnsAsync(new JsonRpcResponse
                {
                    StatusCode = status,
                    ProbeContext = new ProbeContext { ResponseClassification = classification }
                });
        }

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = "2025-11-25" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.Status.Should().Be(classification == ProbeResponseClassification.AuthenticationChallenge
            ? TestStatus.AuthRequired : TestStatus.Inconclusive);
        result.Violations.Should().BeEmpty();
        var ruleId = contentType ? new ContentTypeRule().Id : new CaseSensitivityRule().Id;
        result.Findings.Should().ContainSingle(finding => finding.Component == ruleId &&
            finding.Metadata["responseClassification"] == classification.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyProtocolRule_CallerCancellation_ShouldRemainCancelled(bool contentType)
    {
        using var cancellation = new CancellationTokenSource();
        if (contentType)
            _mcpHttpClientMock.Setup(client => client.SendAsync(It.IsAny<string>(), It.IsAny<HttpContent>(), It.IsAny<CancellationToken>()))
                .Callback(() => cancellation.Cancel()).ThrowsAsync(new OperationCanceledException());
        else
            _mcpHttpClientMock.Setup(client => client.SendRawJsonAsync(It.IsAny<string>(),
                    It.Is<string>(raw => raw.Contains("\"JsonRpc\"", StringComparison.Ordinal)),
                    It.IsAny<CancellationToken>(), It.IsAny<bool>()))
                .Callback(() => cancellation.Cancel()).ThrowsAsync(new OperationCanceledException());

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = "2025-11-25" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" }, cancellation.Token);

        result.Status.Should().Be(TestStatus.Cancelled);
        result.Violations.Should().BeEmpty();
    }

    private readonly Mock<ILogger<ProtocolComplianceValidator>> _loggerMock;
    private readonly Mock<IMcpHttpClient> _mcpHttpClientMock;
    private readonly IProtocolRuleRegistry _ruleRegistry;
    private readonly IValidationApplicabilityResolver _applicabilityResolver;
    private readonly IProtocolFeatureResolver _protocolFeatureResolver;

    public ProtocolComplianceValidatorUnitTests()
    {
        _loggerMock = new Mock<ILogger<ProtocolComplianceValidator>>();
        _mcpHttpClientMock = new Mock<IMcpHttpClient>();
        _ruleRegistry = new ProtocolRuleRegistry();
        _applicabilityResolver = new ValidationApplicabilityResolver(new EmbeddedSchemaRegistry());
        _protocolFeatureResolver = new ProtocolFeatureResolver(
            new ValidationPackRegistry<IProtocolFeaturePack>(
                new IProtocolFeaturePack[] { new BuiltInProtocolFeaturePack(new EmbeddedSchemaRegistry()) }));
        SetupHappyPathHttpClient();
    }

    [Fact]
    public void Constructor_WithValidDependencies_ShouldInitializeCorrectly()
    {
        var validator = CreateValidator();

        validator.Should().NotBeNull();
        validator.Should().BeOfType<ProtocolComplianceValidator>();
    }

    [Theory]
    [InlineData(null, "disabled-origin-unknown")]
    [InlineData(ExecutionMode.Safe, "execution-policy-safe")]
    [InlineData(ExecutionMode.Standard, "configuration-disabled")]
    [InlineData(ExecutionMode.Elevated, "configuration-disabled")]
    public async Task ValidateJsonRpcComplianceAsync_PassivePolicy_DoesNotRunActiveProbes(ExecutionMode? mode, string reason)
    {
        var validator = CreateValidator();

        var result = await validator.ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http" },
            new ProtocolComplianceConfig
            {
                TestJsonRpcCompliance = true,
                TestMessageFormat = false,
                TestNotifications = false,
                AdmittedExecutionMode = mode
            });

        result.Status.Should().Be(TestStatus.Inconclusive);
        result.JsonRpcCompliance.Should().NotBeNull();
        result.JsonRpcCompliance!.ErrorHandlingEvaluated.Should().BeFalse();
        var finding = result.Findings.Single(finding => finding.RuleId == ValidationFindingRuleIds.ProtocolActiveProbesNotRun);
        finding.Metadata["nonExecutionReason"].Should().Be(reason);
        finding.Metadata["measurementBasis"].Should().Be("active-probes-not-measured");
        if (mode != ExecutionMode.Safe)
        {
            result.Message.Should().NotContain("Safe execution policy");
            finding.Recommendation.Should().NotContain("Use standard mode");
        }
        var canonical = new ValidationResult { ProtocolCompliance = result }.CloneWithoutSecrets();
        canonical.ProtocolCompliance!.Findings.Single().Metadata["nonExecutionReason"].Should().Be(reason);
        canonical.Assurance = AssuranceAssessmentEngine.Evaluate(canonical, AssuranceProfileCatalog.Inventory);
        canonical.Assurance.Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Incomplete);
        var replay = JsonSerializer.Deserialize<ValidationResult>(JsonSerializer.Serialize(canonical))!;
        new MarkdownReportGenerator().GenerateReport(replay).Should().Contain(finding.Summary).And.Contain(finding.Recommendation);
        new ValidationReportRenderer().GenerateHtmlReport(replay, replay.ValidationConfig.Reporting, true)
            .Should().Contain(finding.Summary).And.Contain(finding.Recommendation);
        result.Findings.Should().ContainSingle(finding =>
            finding.RuleId == ValidationFindingRuleIds.ProtocolActiveProbesNotRun &&
            finding.EffectiveSource == ValidationRuleSource.Guideline);
        _mcpHttpClientMock.Verify(client => client.ValidateErrorCodesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mcpHttpClientMock.Verify(client => client.CallAsync(
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<object?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _mcpHttpClientMock.Verify(client => client.SendRawJsonAsync(
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public void Constructor_WithNullLogger_ShouldThrowArgumentNullException()
    {
        Action act = () => new ProtocolComplianceValidator(null!, _mcpHttpClientMock.Object, _ruleRegistry, _applicabilityResolver, _protocolFeatureResolver);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("logger");
    }

    [Fact]
    public void Constructor_WithNullMcpHttpClient_ShouldThrowArgumentNullException()
    {
        Action act = () => new ProtocolComplianceValidator(_loggerMock.Object, null!, _ruleRegistry, _applicabilityResolver, _protocolFeatureResolver);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("httpClient");
    }

    [Fact]
    public void Constructor_WithNullRuleRegistry_ShouldThrowArgumentNullException()
    {
        Action act = () => new ProtocolComplianceValidator(_loggerMock.Object, _mcpHttpClientMock.Object, null!, _applicabilityResolver, _protocolFeatureResolver);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("ruleRegistry");
    }

    [Fact]
    public void Constructor_WithNullApplicabilityResolver_ShouldThrowArgumentNullException()
    {
        Action act = () => new ProtocolComplianceValidator(_loggerMock.Object, _mcpHttpClientMock.Object, _ruleRegistry, null!, _protocolFeatureResolver);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("applicabilityResolver");
    }

    [Fact]
    public void Constructor_WithNullProtocolFeatureResolver_ShouldThrowArgumentNullException()
    {
        Action act = () => new ProtocolComplianceValidator(_loggerMock.Object, _mcpHttpClientMock.Object, _ruleRegistry, _applicabilityResolver, null!);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("protocolFeatureResolver");
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public async Task ValidateJsonRpcComplianceAsync_WithHttpEndpoint_ShouldExecuteWithoutException(string protocol)
    {
        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Endpoint = $"{protocol}://localhost:8080/mcp",
            Transport = "http"
        };

        var result = await validator.ValidateJsonRpcComplianceAsync(serverConfig, new ProtocolComplianceConfig
        {
            TestJsonRpcCompliance = true,
            ProtocolVersion = "2024-11-05"
        });

        result.Should().NotBeNull();
        result.Status.Should().BeOneOf(TestStatus.Passed, TestStatus.Failed, TestStatus.Error, TestStatus.Inconclusive, TestStatus.AuthRequired);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithStdioTransport_ShouldReturnFailedWithMessage()
    {
        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Transport = "stdio"
        };

        var result = await validator.ValidateJsonRpcComplianceAsync(serverConfig, new ProtocolComplianceConfig());

        result.Should().NotBeNull();
        result.Status.Should().Be(TestStatus.Failed);
        result.CriticalErrors.Should().NotBeEmpty();
        result.CriticalErrors.Should().Contain(error => error.Contains("STDIO"));
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithStdioEndpoint_ShouldNotThrowWhenHttpOnlyRulesAreAbsent()
    {
        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Endpoint = "npx -y mcpval-localmcp",
            Transport = "stdio"
        };

        var result = await validator.ValidateJsonRpcComplianceAsync(serverConfig, new ProtocolComplianceConfig
        {
            TestJsonRpcCompliance = true,
            ProtocolVersion = "2024-11-05"
        });

        result.Should().NotBeNull();
        result.Status.Should().NotBe(TestStatus.Error);
        result.CriticalErrors.Should().BeEmpty();
        result.Message.Should().NotContain("Sequence contains no matching element");
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithStdioTransport_ShouldSkipBatchProbeViolations()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendRawJsonAsync(
                It.IsAny<string>(),
                It.Is<string>(raw => raw.StartsWith("[{\"jsonrpc\"", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 500,
                IsSuccess = false,
                Error = "No batch response"
            });

        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Endpoint = "npx -y mcpval-localmcp",
            Transport = "stdio",
            ProtocolVersion = "2025-11-25"
        };

        var result = await validator.ValidateJsonRpcComplianceAsync(serverConfig, new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.Status.Should().Be(TestStatus.Passed);
        result.Violations.Should().NotContain(v => v.Description.Contains("Batch processing", StringComparison.OrdinalIgnoreCase));
        result.Findings.Should().Contain(f => f.RuleId == "MCP.GUIDELINE.PROTOCOL.BATCH_PROBE_SKIPPED");
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_With2025_06_18Protocol_ShouldSkipBatchProbeViolations()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendRawJsonAsync(
                It.IsAny<string>(),
                It.Is<string>(raw => raw.StartsWith("[{\"jsonrpc\"", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 500,
                IsSuccess = false,
                Error = "Expected StartObject token"
            });

        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Endpoint = "http://localhost:8080/mcp",
            Transport = "http"
        };

        var result = await validator.ValidateJsonRpcComplianceAsync(serverConfig, new ProtocolComplianceConfig
        {
            ProtocolVersion = "2025-06-18"
        });

        result.Status.Should().Be(TestStatus.Passed);
        result.Violations.Should().NotContain(v => v.Description.Contains("Batch processing", StringComparison.OrdinalIgnoreCase));
        result.Findings.Should().Contain(f =>
            f.RuleId == "MCP.GUIDELINE.PROTOCOL.BATCH_PROBE_SKIPPED" &&
            f.Summary.Contains("active embedded schema context", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_CancelledTransportSuite_ShouldRetainEarlierViolation()
    {
        using var cancellation = new CancellationTokenSource();
        _mcpHttpClientMock.Setup(client => client.SendHttpTransportProbeAsync(It.IsAny<HttpTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .Returns((HttpTransportProbeRequest request, CancellationToken token) =>
            {
                if (request.Method == "GET")
                {
                    cancellation.Cancel();
                    return Task.FromCanceled<HttpTransportProbeResponse>(cancellation.Token);
                }
                return Task.FromResult(CreateTransportProbeResponse(request, 200, """{"jsonrpc":"2.0","id":1,"result":{}}"""));
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" }, cancellation.Token);

        result.Status.Should().Be(TestStatus.Cancelled);
        result.StreamableHttpTransport.Should().NotBeNull();
        result.StreamableHttpTransport!.Probes.Should().Contain(probe => probe.CheckId == ValidationConstants.CheckIds.HttpNotificationStatus && probe.Passed == false);
        result.Violations.Should().Contain(violation => violation.CheckId == ValidationConstants.CheckIds.HttpNotificationStatus);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_With2025_11_25TransportFailures_ShouldReportStreamableHttpViolations()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendHttpTransportProbeAsync(It.IsAny<HttpTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpTransportProbeRequest request, CancellationToken _) =>
            {
                if (request.Body?.Contains("transport-invalid-version", StringComparison.Ordinal) == true)
                {
                    return CreateTransportProbeResponse(request, 200, "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"transport-invalid-version\"}");
                }

                if (request.Headers.TryGetValue("Origin", out var _origin))
                {
                    return CreateTransportProbeResponse(request, 200, "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"transport-invalid-origin\"}");
                }

                if (string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    return CreateTransportProbeResponse(request, 200, "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"get\"}", "application/json");
                }

                if (request.Body?.Contains("notifications/initialized", StringComparison.Ordinal) == true)
                {
                    return CreateTransportProbeResponse(request, 200, "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"notification\"}");
                }

                return CreateTransportProbeResponse(request, 200, "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"transport-initialize\"}");
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.StreamableHttpTransport.Should().NotBeNull();
        result.StreamableHttpTransport!.FailedMandatoryProbeCount.Should().BeGreaterThanOrEqualTo(4);
        result.Violations.Should().Contain(v => v.CheckId == ValidationConstants.CheckIds.HttpNotificationStatus);
        result.Violations.Should().Contain(v => v.CheckId == ValidationConstants.CheckIds.HttpGetSseOrMethodNotAllowed);
        result.Violations.Should().Contain(v => v.CheckId == ValidationConstants.CheckIds.HttpInvalidProtocolVersion);
        result.Violations.Should().Contain(v => v.CheckId == ValidationConstants.CheckIds.HttpOriginValidation);
        result.Findings.Should().Contain(finding =>
            finding.RuleId == ValidationFindingRuleIds.ProtocolFeatureDeprecated &&
            finding.Component == "logging/setLevel" &&
            finding.Severity == ValidationFindingSeverity.Info &&
            finding.GateOverride == GateOutcome.Note &&
            finding.Metadata["isFailure"] == "false");
    }

    [Theory]
    [InlineData("2025-03-26", true)]
    [InlineData("2025-06-18", true)]
    [InlineData("2025-11-25", true)]
    [InlineData("2026-07-28", true)]
    [InlineData("2024-11-05", false)]
    public async Task ValidateJsonRpcComplianceAsync_HttpTransportApplicability_ShouldMatchProtocolRevision(
        string protocolVersion,
        bool expectedTransportEvidence)
    {
        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = protocolVersion },
            new ProtocolComplianceConfig { ProtocolVersion = protocolVersion });

        (result.StreamableHttpTransport != null).Should().Be(expectedTransportEvidence);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithModernTransport_ShouldValidateMetadataAndTypedVersionError()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendHttpTransportProbeAsync(It.IsAny<HttpTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpTransportProbeRequest request, CancellationToken _) =>
            {
                using var body = System.Text.Json.JsonDocument.Parse(request.Body ?? "{}");
                if (body.RootElement.TryGetProperty("method", out var method) && method.ValueEquals(ValidationConstants.Methods.Ping))
                    return CreateTransportProbeResponse(request, 404, "{\"jsonrpc\":\"2.0\",\"id\":\"removed-ping\",\"error\":{\"code\":-32601,\"message\":\"Method not found\"}}");
                if (request.Body?.Contains("subscriptions/listen", StringComparison.Ordinal) == true)
                {
                    return CreateSubscriptionProbeResponse(request, "mcpval-subscription-http");
                }
                if (request.Body?.Contains("modern-mismatch", StringComparison.Ordinal) == true)
                {
                    return CreateTransportProbeResponse(request, 400, "");
                }

                if (request.Body?.Contains("modern-unsupported", StringComparison.Ordinal) == true)
                {
                    return CreateTransportProbeResponse(
                        request,
                        400,
                        "{\"jsonrpc\":\"2.0\",\"id\":\"modern-unsupported\",\"error\":{\"code\":-32022,\"message\":\"Unsupported protocol version\",\"data\":{\"requested\":\"2099-01-01\",\"supported\":[\"2026-07-28\"]}}}");
                }

                return CreateTransportProbeResponse(
                    request,
                    200,
                    "{\"jsonrpc\":\"2.0\",\"id\":\"modern-matching\",\"result\":{\"resultType\":\"complete\"}}");
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig
            {
                Endpoint = "https://example.test/mcp",
                Transport = "http",
                ProtocolEra = McpProtocolEraSelection.Modern,
                ProtocolVersion = "2026-07-28"
            },
            new ProtocolComplianceConfig
            {
                ProtocolVersion = "2026-07-28",
                ModernDiscovery = new ModernDiscoveryEvidence
                {
                    IsValid = true,
                    SupportedVersions = ["2026-07-28"],
                    CapabilityNames = ["logging"],
                    ExtensionIds = ["io.modelcontextprotocol/tasks", "com.example/audit"],
                    ResultType = "complete",
                    CacheScope = "public",
                    TtlMs = 60000
                }
            });

        result.StreamableHttpTransport.Should().NotBeNull();
        result.StreamableHttpTransport!.FailedMandatoryProbeCount.Should().Be(0);
        result.StreamableHttpTransport.Probes.Select(probe => probe.CheckId).Should().BeEquivalentTo(
            [
                ValidationConstants.CheckIds.HttpModernRequestMetadata,
                ValidationConstants.CheckIds.HttpModernResultType,
                ValidationConstants.CheckIds.HttpModernInputRequired,
                ValidationConstants.CheckIds.HttpModernMetadataHeaderMismatch,
                ValidationConstants.CheckIds.HttpUnsupportedProtocolVersionError,
                ValidationConstants.CheckIds.ModernSubscriptionAcknowledged
            ]);
        result.StreamableHttpTransport.Probes.Where(probe => probe.Mandatory).Should().OnlyContain(probe => probe.Passed == true);
        result.StreamableHttpTransport.Probes.Should().ContainSingle(probe =>
            probe.CheckId == ValidationConstants.CheckIds.HttpModernInputRequired && probe.Passed == null);
        _mcpHttpClientMock.Verify(client => client.SendHttpTransportProbeAsync(
            It.Is<HttpTransportProbeRequest>(request => request.Body != null && request.Body.Contains("transport-initialize", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Never);
        _mcpHttpClientMock.Verify(client => client.CallAsync(
            It.IsAny<string>(),
            ValidationConstants.Methods.Initialize,
            It.IsAny<object?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _mcpHttpClientMock.Verify(client => client.CallAsync(
            It.IsAny<string>(),
            ValidationConstants.Methods.LoggingSetLevel,
            It.IsAny<object?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        result.Findings.Should().NotContain(finding =>
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingSupported &&
            finding.Component == "io.modelcontextprotocol/logLevel");
        result.OptionalCapabilityObservations.Should().ContainSingle(observation =>
            observation.Capability == McpSpecConstants.Capabilities.Logging &&
            observation.Declared && !observation.Attempted && observation.Supported == null &&
            observation.Classification == ProbeResponseClassification.Unknown);
        result.Findings.Should().Contain(finding =>
            finding.RuleId == ValidationFindingRuleIds.ModernTasksExtensionNegotiated &&
            finding.Component == "io.modelcontextprotocol/tasks");
        result.Findings.Should().Contain(finding =>
            finding.RuleId == ValidationFindingRuleIds.ModernExtensionNegotiated &&
            finding.Component == "com.example/audit");
        result.Findings.Where(finding => finding.RuleId == ValidationFindingRuleIds.ProtocolFeatureRemoved)
            .Should().OnlyContain(finding => finding.GateOverride == GateOutcome.Note && finding.Metadata["isFailure"] == "false" &&
                finding.ObservedOutcome == ValidationOutcome.NotApplicable && finding.RequirementRevision == "2026-07-28" &&
                finding.SpecReference == "https://modelcontextprotocol.io/specification/2026-07-28/changelog");
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_ModernStdio_ShouldAcknowledgeAndCloseSubscription()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendStdioTransportProbeAsync(
                It.Is<StdioTransportProbeRequest>(request => request.RawMessage != null && request.RawMessage.Contains("subscriptions/listen", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StdioTransportProbeResponse
            {
                ProbeId = "modern-stdio-subscription-listen",
                Kind = StdioTransportProbeKind.MessageExchange,
                StatusCode = 200,
                IsSuccess = true,
                Executed = true,
                RawStdout = "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/subscriptions/acknowledged\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/subscriptionId\":\"mcpval-subscription-stdio\"},\"notifications\":{}}}"
            });
        _mcpHttpClientMock
            .Setup(client => client.SendRawJsonAsync(
                It.IsAny<string>(),
                It.Is<string>(message => message.Contains("notifications/cancelled", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"id\":\"mcpval-subscription-stdio\",\"result\":{\"resultType\":\"complete\",\"_meta\":{\"io.modelcontextprotocol/subscriptionId\":\"mcpval-subscription-stdio\"}}}"
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "node modern-server.js", Transport = "stdio", ProtocolVersion = "2026-07-28" },
            new ProtocolComplianceConfig { ProtocolVersion = "2026-07-28" });

        result.StdioTransport.Should().NotBeNull();
        result.StdioTransport!.Probes.Should().ContainSingle(probe =>
            probe.CheckId == ValidationConstants.CheckIds.ModernSubscriptionAcknowledged && probe.Passed == true);
        result.StdioTransport.Probes.Should().ContainSingle(probe =>
            probe.CheckId == ValidationConstants.CheckIds.ModernSubscriptionClosed && probe.Passed == true);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_ModernToolsList_ShouldValidateCacheAndDeterminism()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendHttpTransportProbeAsync(It.IsAny<HttpTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpTransportProbeRequest request, CancellationToken _) =>
            {
                if (request.Body?.Contains("subscriptions/listen", StringComparison.Ordinal) == true)
                {
                    return CreateSubscriptionProbeResponse(request, "mcpval-subscription-http");
                }
                if (request.Body?.Contains("modern-mismatch", StringComparison.Ordinal) == true)
                {
                    return CreateTransportProbeResponse(request, 400, "");
                }
                if (request.Body?.Contains("modern-unsupported", StringComparison.Ordinal) == true)
                {
                    return CreateTransportProbeResponse(request, 400, "{\"jsonrpc\":\"2.0\",\"id\":\"modern-unsupported\",\"error\":{\"code\":-32022,\"data\":{\"requested\":\"2099-01-01\",\"supported\":[\"2026-07-28\"]}}}");
                }
                return CreateTransportProbeResponse(request, 200, "{\"jsonrpc\":\"2.0\",\"id\":\"modern-matching\",\"result\":{\"resultType\":\"complete\"}}");
            });
        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ToolsList,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"id\":\"tools\",\"result\":{\"resultType\":\"complete\",\"cacheScope\":\"public\",\"ttlMs\":60000,\"tools\":[{\"name\":\"search\"}]}}"
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = "2026-07-28" },
            new ProtocolComplianceConfig
            {
                ProtocolVersion = "2026-07-28",
                ModernDiscovery = new ModernDiscoveryEvidence
                {
                    IsValid = true,
                    SupportedVersions = ["2026-07-28"],
                    CapabilityNames = ["tools"],
                    ResultType = "complete",
                    CacheScope = "public",
                    TtlMs = 60000
                }
            });

        result.StreamableHttpTransport!.Probes.Should().ContainSingle(probe =>
            probe.CheckId == ValidationConstants.CheckIds.HttpModernListCacheMetadata && probe.Passed == true);
        result.StreamableHttpTransport.Probes.Should().ContainSingle(probe =>
            probe.CheckId == ValidationConstants.CheckIds.HttpModernListDeterminism && probe.Passed == true);
        _mcpHttpClientMock.Verify(client => client.CallAsync(
            It.IsAny<string>(),
            ValidationConstants.Methods.ToolsList,
            null,
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_ModernSubscriptionPreviewTimeout_ShouldBeInconclusive()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendHttpTransportProbeAsync(It.IsAny<HttpTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpTransportProbeRequest request, CancellationToken _) =>
                request.Body?.Contains("subscriptions/listen", StringComparison.Ordinal) == true
                    ? new HttpTransportProbeResponse
                    {
                        StatusCode = 200,
                        IsSuccess = true,
                        ContentType = "text/event-stream",
                        TimedOut = true,
                        RequestHeaders = BuildRequestHeaders(request)
                    }
                    : CreateDefaultTransportProbeResponse(request));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = "2026-07-28" },
            new ProtocolComplianceConfig { ProtocolVersion = "2026-07-28" });

        result.StreamableHttpTransport!.Probes.Should().ContainSingle(probe =>
            probe.CheckId == ValidationConstants.CheckIds.ModernSubscriptionAcknowledged && probe.Passed == null);
        result.Violations.Should().NotContain(violation => violation.CheckId == ValidationConstants.CheckIds.ModernSubscriptionAcknowledged);
    }

    [Theory]
    [InlineData(false, "complete", true)]
    [InlineData(true, "complete", true)]
    [InlineData(false, "invalid", false)]
    [InlineData(true, "invalid", false)]
    public async Task ModernResult_ShouldAssessCorrelatedJsonAndSseEqually(bool sse, string resultType, bool valid)
    {
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = "modern-matching", result = new { resultType } });
        _mcpHttpClientMock
            .Setup(client => client.SendHttpTransportProbeAsync(It.IsAny<HttpTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpTransportProbeRequest request, CancellationToken _) =>
            {
                if (request.Body?.Contains("modern-matching", StringComparison.Ordinal) != true)
                    return CreateDefaultTransportProbeResponse(request);
                var framed = ": keepalive\n\n" +
                    "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n" +
                    "data: {\"jsonrpc\":\"2.0\",\"id\":\"unrelated\",\"result\":{\"resultType\":\"invalid\"}}\n\n" +
                    "data: " + json.Replace(",\"result\"", ",\ndata: \"result\"", StringComparison.Ordinal) + "\n\n";
                return new HttpTransportProbeResponse
                {
                    StatusCode = 200, IsSuccess = true,
                    ContentType = sse ? "text/event-stream" : "application/json",
                    Body = sse ? framed : json,
                    SseEvents = sse ? SseEventStreamParser.Parse(framed).ToList() : []
                };
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = "2026-07-28" },
            new ProtocolComplianceConfig { ProtocolVersion = "2026-07-28" });

        result.StreamableHttpTransport!.Probes.Should().ContainSingle(probe =>
            probe.CheckId == ValidationConstants.CheckIds.HttpModernResultType && probe.Passed == valid);
    }

    [Theory]
    [InlineData("http", ProbeResponseClassification.PolicyBlocked)]
    [InlineData("stdio", ProbeResponseClassification.PolicyBlocked)]
    [InlineData("http", ProbeResponseClassification.Timeout)]
    [InlineData("stdio", ProbeResponseClassification.TransportFailure)]
    public async Task UnobservedErrorProbes_ShouldNotBecomeTargetViolations(string transport, ProbeResponseClassification classification)
    {
        var unavailable = new JsonRpcResponse
        {
            StatusCode = -1,
            ProbeContext = new ProbeContext { ResponseClassification = classification }
        };
        _mcpHttpClientMock.Setup(client => client.ValidateErrorCodesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcErrorValidationResult
            {
                Tests =
                [
                    new JsonRpcErrorTest { Name = "Parse Error", ExpectedErrorCode = -32700, ActualResponse = unavailable },
                    new JsonRpcErrorTest { Name = "Invalid Params", ExpectedErrorCode = -32602, ActualResponse = unavailable },
                    new JsonRpcErrorTest
                    {
                        Name = "Observed wrong error", ExpectedErrorCode = -32601, IsValid = false,
                        ActualResponse = CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"id\":\"error\",\"error\":{\"code\":-32600,\"message\":\"wrong\"}}")
                    }
                ]
            });
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.ServerDiscover,
            It.IsAny<object?>(), It.IsAny<CancellationToken>())).ReturnsAsync(unavailable);
        _mcpHttpClientMock.Setup(client => client.SendRawJsonAsync(It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync(unavailable);

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = transport == "http" ? "https://example.test/mcp" : "owned-server", Transport = transport, ProtocolVersion = "2026-07-28" },
            new ProtocolComplianceConfig { ProtocolVersion = "2026-07-28" });

        result.Status.Should().Be(TestStatus.Inconclusive);
        result.MessageFormat.RequestFormatValid.Should().BeNull();
        result.MessageFormat.ResponseFormatValid.Should().BeNull();
        result.NotificationHandling.NotificationFormatCorrect.Should().BeNull();
        result.Violations.Should().NotContain(violation =>
            violation.Description.Contains("Parse Error", StringComparison.Ordinal) ||
            violation.Description.Contains("Invalid Params", StringComparison.Ordinal) ||
            violation.Description.Contains("format does not comply", StringComparison.Ordinal));
        result.Violations.Should().Contain(violation => violation.Description.Contains("Observed wrong error", StringComparison.Ordinal));
        result.Findings.Should().Contain(finding => finding.Component == "Parse Error" &&
            finding.Metadata["responseClassification"] == classification.ToString());
    }

    [Fact]
    public async Task LocalRawAdmission_ShouldLeaveErrorHandlingUnverifiedWithoutTargetDispatch()
    {
        var dispatches = 0;
        using var http = new HttpClient(new ProtocolProbeHandler(_ =>
        {
            dispatches++;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }));
        using var realClient = new Mcp.Benchmark.Infrastructure.Http.McpHttpClient(http,
            Mock.Of<ILogger<Mcp.Benchmark.Infrastructure.Http.McpHttpClient>>(), Mock.Of<IMcpClient>());
        var categories = new ValidationScenarios();
        categories.ToolTesting.SpecificTools = ["owned"];
        using var scope = ValidationInvocationScope.BeginRun(categories);
        var parse = await realClient.SendRawJsonAsync("https://127.0.0.1/mcp", "{ invalid json }", CancellationToken.None);
        var parameters = await realClient.SendRawJsonAsync("https://127.0.0.1/mcp",
            "{\"jsonrpc\":\"2.0\",\"id\":\"probe\",\"method\":\"tools/call\",\"params\":\"invalid\"}", CancellationToken.None);
        _mcpHttpClientMock.Setup(client => client.ValidateErrorCodesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcErrorValidationResult
            {
                Tests =
                [
                    new JsonRpcErrorTest { Name = "Parse Error", ExpectedErrorCode = -32700, ActualResponse = parse },
                    new JsonRpcErrorTest { Name = "Invalid Params", ExpectedErrorCode = -32602, ActualResponse = parameters }
                ]
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://127.0.0.1/mcp", Transport = "http", ProtocolVersion = "2026-07-28" },
            new ProtocolComplianceConfig { ProtocolVersion = "2026-07-28" });

        dispatches.Should().Be(0);
        result.Status.Should().Be(TestStatus.Inconclusive);
        result.JsonRpcCompliance.ErrorHandlingEvaluated.Should().BeFalse();
        result.JsonRpcCompliance.ErrorHandlingCompliant.Should().BeFalse();
        result.MessageFormat.ErrorFormatValid.Should().BeNull();
        result.MessageFormat.RequestFormatValid.Should().BeNull();
        result.Violations.Should().NotContain(violation => violation.CheckId == ValidationConstants.CheckIds.ProtocolErrorHandling);
        result.Findings.Count(finding => finding.Metadata.GetValueOrDefault("responseClassification") == "PolicyBlocked").Should().Be(2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, null)]
    public async Task ModernSseWithoutCorrelatedResponse_ShouldDistinguishWrongIdFromIncomplete(bool incomplete, bool? expected)
    {
        _mcpHttpClientMock.Setup(client => client.SendHttpTransportProbeAsync(
                It.Is<HttpTransportProbeRequest>(request => request.Body != null && request.Body.Contains("modern-matching", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HttpTransportProbeResponse
            {
                StatusCode = 200, IsSuccess = true, ContentType = "text/event-stream",
                SseEvents = [new SseEventRecord { Data = "{\"jsonrpc\":\"2.0\",\"id\":\"unrelated\",\"result\":{\"resultType\":\"complete\"}}" }],
                ProbeContext = new ProbeContext { ResponseClassification = incomplete ? ProbeResponseClassification.NoResponse : ProbeResponseClassification.Success }
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = "2026-07-28" },
            new ProtocolComplianceConfig { ProtocolVersion = "2026-07-28" });

        result.StreamableHttpTransport!.Probes.Should().ContainSingle(probe =>
            probe.CheckId == ValidationConstants.CheckIds.HttpModernResultType && probe.Passed == expected);
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("wrong", false)]
    [InlineData("missing", false)]
    [InlineData("json-error", false)]
    [InlineData("auth", null)]
    public async Task SubscriptionProbe_ShouldOfferBothMediaTypesBeforeAssessingAcknowledgment(string scenario, bool? expected)
    {
        var accepts = new List<string>();
        using var http = new HttpClient(new ProtocolProbeHandler(request =>
        {
            var accept = string.Join(", ", request.Headers.Accept);
            accepts.Add(accept);
            if (!accept.Contains("application/json", StringComparison.Ordinal) ||
                !accept.Contains("text/event-stream", StringComparison.Ordinal))
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotAcceptable);
            if (scenario == "auth") return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
            if (scenario == "json-error")
                return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":\"mcpval-subscription-http\",\"error\":{\"code\":-32601,\"message\":\"unsupported\"}}",
                        System.Text.Encoding.UTF8, "application/json")
                };
            var subscriptionId = scenario == "matching" ? "mcpval-subscription-http" : "wrong";
            var data = scenario == "missing" ? "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\",\"params\":{}}" :
                JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", method = "notifications/subscriptions/acknowledged",
                    @params = new
                    {
                        _meta = new Dictionary<string, string> { ["io.modelcontextprotocol/subscriptionId"] = subscriptionId },
                        notifications = new { }
                    }
                });
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(": keepalive\n\nid: metadata-only\n\ndata: " + data + "\n\n",
                    System.Text.Encoding.UTF8, "text/event-stream")
            };
        }));
        using var realClient = new Mcp.Benchmark.Infrastructure.Http.McpHttpClient(http,
            Mock.Of<ILogger<Mcp.Benchmark.Infrastructure.Http.McpHttpClient>>(), Mock.Of<IMcpClient>());
        realClient.SetProtocolVersion("2026-07-28");
        _mcpHttpClientMock.Setup(client => client.SendHttpTransportProbeAsync(
                It.Is<HttpTransportProbeRequest>(request => request.Body != null && request.Body.Contains("subscriptions/listen", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()))
            .Returns((HttpTransportProbeRequest request, CancellationToken token) => realClient.SendHttpTransportProbeAsync(request, token));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http", ProtocolVersion = "2026-07-28" },
            new ProtocolComplianceConfig { ProtocolVersion = "2026-07-28" });

        accepts.Should().ContainSingle().Which.Should().Contain("application/json").And.Contain("text/event-stream");
        result.StreamableHttpTransport!.Probes.Should().ContainSingle(probe =>
            probe.CheckId == ValidationConstants.CheckIds.ModernSubscriptionAcknowledged && probe.Passed == expected);
    }

    private sealed class ProtocolProbeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithNullEndpoint_ShouldReturnFailedStatus()
    {
        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Endpoint = null,
            Transport = "http"
        };

        var result = await validator.ValidateJsonRpcComplianceAsync(serverConfig, new ProtocolComplianceConfig());

        result.Should().NotBeNull();
        result.Status.Should().Be(TestStatus.Failed);
        result.CriticalErrors.Should().NotBeEmpty();
        result.CriticalErrors.Should().Contain(error => error.Contains("endpoint"));
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithValidConfig_ShouldSetCorrectTimestamps()
    {
        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Endpoint = "http://localhost:8080/mcp",
            Transport = "http"
        };

        var result = await validator.ValidateJsonRpcComplianceAsync(serverConfig, new ProtocolComplianceConfig());

        result.Should().NotBeNull();
        result.Duration.Should().BeGreaterThan(TimeSpan.Zero);
        result.Duration.Should().BeLessThan(TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData("2024-11-05")]
    [InlineData("1.0.0")]
    [InlineData("latest")]
    public async Task ValidateJsonRpcComplianceAsync_WithDifferentProtocolVersions_ShouldProcessCorrectly(string protocolVersion)
    {
        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Endpoint = "http://localhost:8080/mcp",
            Transport = "http"
        };

        var result = await validator.ValidateJsonRpcComplianceAsync(serverConfig, new ProtocolComplianceConfig
        {
            TestJsonRpcCompliance = true,
            ProtocolVersion = protocolVersion
        });

        result.Should().NotBeNull();
        result.Status.Should().BeOneOf(TestStatus.Passed, TestStatus.Failed, TestStatus.Error, TestStatus.Inconclusive, TestStatus.AuthRequired);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithLatestAlias_ShouldAdvertiseNewestEmbeddedVersion()
    {
        await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig { ProtocolVersion = "latest" });

        var modernProbe = _mcpHttpClientMock.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IMcpHttpClient.SendHttpTransportProbeAsync))
            .Select(invocation => invocation.Arguments[0] as HttpTransportProbeRequest)
            .Single(request => request?.Body?.Contains("modern-matching", StringComparison.Ordinal) == true)!;
        modernProbe.Headers["MCP-Protocol-Version"].Should().Be(SchemaRegistryProtocolVersions.GetLatestVersion().Value);
        modernProbe.Body.Should().Contain($"\"io.modelcontextprotocol/protocolVersion\":\"{SchemaRegistryProtocolVersions.GetLatestVersion().Value}\"");
        _mcpHttpClientMock.Verify(client => client.CallAsync(
            It.IsAny<string>(),
            ValidationConstants.Methods.Initialize,
            It.IsAny<object?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ValidateInitializationAsync_ShouldUseResolvedFeatureVersion()
    {
        object? initializePayload = null;

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, object?, CancellationToken>((_, _, payload, _) => initializePayload = payload)
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"protocolVersion\":\"2025-11-25\",\"capabilities\":{},\"serverInfo\":{\"name\":\"fixture\",\"version\":\"1.0.0\"}},\"id\":\"init\"}"));

        var protocolFeatureResolver = new Mock<IProtocolFeatureResolver>();
        protocolFeatureResolver
            .Setup(resolver => resolver.Resolve(It.IsAny<ValidationApplicabilityContext>()))
            .Returns(new ProtocolFeatureSet
            {
                NegotiatedProtocolVersion = "2025-11-25",
                SchemaVersion = "2025-11-25",
                OptionalCapabilities = Array.Empty<string>()
            });

        var validator = new ProtocolComplianceValidator(
            _loggerMock.Object,
            _mcpHttpClientMock.Object,
            _ruleRegistry,
            _applicabilityResolver,
            protocolFeatureResolver.Object);

        await validator.ValidateInitializationAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http", ProtocolVersion = "2024-11-05" },
            new ProtocolComplianceConfig { ProtocolVersion = "2024-11-05" });

        var version = initializePayload!.GetType().GetProperty("protocolVersion")?.GetValue(initializePayload) as string;
        version.Should().Be("2025-11-25");
        protocolFeatureResolver.Verify(resolver => resolver.Resolve(It.IsAny<ValidationApplicabilityContext>()), Times.Once);
    }

    [Fact]
    public async Task ValidateInitializationAsync_WithUnsupportedServerProtocolVersion_ShouldReportSchemaFallback()
    {
        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"protocolVersion\":\"2099-01-01\",\"capabilities\":{},\"serverInfo\":{\"name\":\"fixture\",\"version\":\"1.0.0\"}},\"id\":\"init\"}"));

        var result = await CreateValidator().ValidateInitializationAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http", ProtocolVersion = "2025-11-25" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.Initialization.RequestedProtocolVersion.Should().Be("2025-11-25");
        result.Initialization.ServerProtocolVersion.Should().Be("2099-01-01");
        result.Initialization.SchemaVersion.Should().Be(SchemaRegistryProtocolVersions.BackwardCompatibilityDefault.Value);
        result.Initialization.SchemaVersionFallbackApplied.Should().BeTrue();
        result.Initialization.ServerProtocolVersionSupported.Should().BeFalse();
        var violation = result.Violations.Should().ContainSingle(v => v.CheckId == ValidationConstants.CheckIds.ProtocolInitializeUnsupportedProtocolVersion).Subject;
        violation.Context["requestedProtocolVersion"].Should().Be("2025-11-25");
        violation.Context["serverProtocolVersion"].Should().Be("2099-01-01");
        violation.Context["schemaVersion"].Should().Be(SchemaRegistryProtocolVersions.BackwardCompatibilityDefault.Value);
        violation.Context["fallbackApplied"].Should().Be(true);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithDeclaredCapabilitiesWithoutMethods_ShouldEmitMismatchFindings()
    {
        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"logging\":{},\"completions\":{},\"prompts\":{}}},\"id\":\"init\"}"));

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.LoggingSetLevel,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMethodNotFoundResponse(ValidationConstants.Methods.LoggingSetLevel));

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.CompletionComplete,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMethodNotFoundResponse(ValidationConstants.Methods.CompletionComplete));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-03-26" });

        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingDeclaredButUnsupported);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityCompletionsDeclaredButUnsupported);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(503)]
    public async Task ValidateJsonRpcComplianceAsync_UnverifiedOptionalProbe_ShouldNotClaimSupportOrTargetMismatch(int statusCode)
    {
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"logging\":{},\"completions\":{}}},\"id\":\"init\"}"));
        foreach (var method in new[] { ValidationConstants.Methods.LoggingSetLevel, ValidationConstants.Methods.CompletionComplete })
            _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), method, It.IsAny<object?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new JsonRpcResponse { IsSuccess = false, StatusCode = statusCode });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", ProtocolVersion = "2025-03-26" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-03-26" });

        result.Findings.Should().NotContain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingSupported ||
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityCompletionsSupported ||
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingDeclaredButUnsupported ||
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityCompletionsDeclaredButUnsupported);
    }

    [Theory]
    [InlineData("2025-11-25", "logging", "logging/setLevel", "{\"jsonrpc\":\"2.0\",\"result\":{}}")]
    [InlineData("2025-11-25", "logging", "logging/setLevel", "{\"jsonrpc\":\"1.0\",\"jsonrpc\":\"2.0\",\"id\":\"sent\",\"result\":{}}")]
    [InlineData("2025-11-25", "logging", "logging/setLevel", "{\"jsonrpc\":\"2.0\",\"id\":\"other\",\"id\":\"sent\",\"result\":{}}")]
    [InlineData("2025-11-25", "completions", "completion/complete", "{\"jsonrpc\":\"2.0\",\"id\":\"sent\",\"result\":{\"completion\":{\"values\":false,\"values\":[]}}}")]
    [InlineData("2025-11-25", "logging", "logging/setLevel", "{\"jsonrpc\":\"2.0\",\"id\":\"other\",\"result\":{}}")]
    [InlineData("2025-11-25", "logging", "logging/setLevel", "{\"jsonrpc\":\"2.0\",\"id\":\"sent\",\"result\":{},\"error\":{\"code\":-32601,\"message\":\"Missing\"}}")]
    [InlineData("2025-11-25", "logging", "logging/setLevel", "{\"jsonrpc\":\"2.0\",\"id\":\"other\",\"error\":{\"code\":-32601,\"message\":\"Missing\"}}")]
    [InlineData("2025-11-25", "logging", "logging/setLevel", "{\"jsonrpc\":\"2.0\",\"id\":\"sent\",\"error\":{\"code\":-32601}}")]
    [InlineData("2025-11-25", "completions", "completion/complete", "{\"jsonrpc\":\"2.0\",\"id\":\"sent\",\"result\":{\"completion\":{\"values\":false}}}")]
    [InlineData("2026-07-28", "completions", "completion/complete", "{\"jsonrpc\":\"2.0\",\"id\":\"sent\",\"result\":{\"resultType\":\"complete\"}}")]
    public async Task ValidateJsonRpcComplianceAsync_InvalidOptionalResponse_ShouldNotEstablishSupport(
        string version, string capability, string method, string body)
    {
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"id\":\"init\",\"result\":{\"capabilities\":{\"" + capability + "\":{},\"prompts\":{}}}}"));
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), method,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                RawJson = body,
                ProbeContext = new ProbeContext { Method = method, RequestId = "sent", ProtocolVersion = version }
            });
        _mcpHttpClientMock.Setup(client => client.SendHttpTransportProbeAsync(
                It.IsAny<HttpTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpTransportProbeRequest request, CancellationToken _) =>
                CreateTransportProbeResponse(request, 503, string.Empty));
        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http", ProtocolVersion = version },
            new ProtocolComplianceConfig
            {
                ProtocolVersion = version,
                ModernDiscovery = version == "2026-07-28"
                    ? new ModernDiscoveryEvidence { IsValid = true, CapabilityNames = [capability, "prompts"], SupportedVersions = [version] }
                    : null
            });

        result.OptionalCapabilityObservations.Should().ContainSingle(observation =>
            observation.Capability == capability && observation.Attempted && observation.Supported == null,
            "probe evidence must be retained; status {0}, message {1}", result.Status, result.Message);
        result.Findings.Should().NotContain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingSupported ||
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityCompletionsSupported ||
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingDeclaredButUnsupported ||
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityCompletionsDeclaredButUnsupported);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 4095)]
    [InlineData(true, 4096)]
    public async Task ValidateJsonRpcComplianceAsync_CompletionProbe_ShouldRequireObservedReference(bool hasReference, int invalidArguments)
    {
        object? parameters = null;
        var calls = 0;
        var expectedDispatch = hasReference && invalidArguments < CatalogEnumerationLimits.MaximumItems;
        var arguments = Enumerable.Repeat<object?>(null, invalidArguments).Append(new { name = "query" }).ToArray();
        var catalog = System.Text.Json.JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = "catalog",
            result = new { prompts = new object?[] { null, new { name = "observed-prompt", arguments } } }
        });
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"completions\":{},\"prompts\":{}}},\"id\":\"init\"}"));
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.PromptsList,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse(hasReference
                ? catalog
                : "{\"jsonrpc\":\"2.0\",\"id\":\"catalog\",\"result\":{\"prompts\":[null,{\"name\":\"no-arguments\"}]}}"));
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.CompletionComplete,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, object?, CancellationToken>((_, _, value, _) => { parameters = value; calls++; })
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"id\":\"complete\",\"result\":{\"completion\":{\"values\":[]}}}",
                ValidationConstants.Methods.CompletionComplete, "complete"));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", ProtocolVersion = "2025-11-25" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        calls.Should().Be(expectedDispatch ? 1 : 0);
        result.OptionalCapabilityObservations.Should().ContainSingle(observation =>
            observation.Capability == McpSpecConstants.Capabilities.Completions && observation.Attempted == expectedDispatch &&
            observation.Supported == (expectedDispatch ? true : null));
        if (hasReference && !expectedDispatch)
            result.OptionalCapabilityObservations.Should().Contain(observation =>
                observation.Capability == McpSpecConstants.Capabilities.Completions && observation.Classification == ProbeResponseClassification.PolicyBlocked);
        if (expectedDispatch)
        {
            var request = System.Text.Json.JsonSerializer.SerializeToNode(new
                { jsonrpc = "2.0", id = "complete", method = ValidationConstants.Methods.CompletionComplete, @params = parameters });
            request!["params"]!["ref"]!["name"]!.GetValue<string>().Should().Be("observed-prompt");
            request["params"]!["argument"]!["name"]!.GetValue<string>().Should().Be("query");
            SchemaValidationHelpers.ValidateDefinition(new EmbeddedSchemaRegistry(), new JsonSchemaValidator(),
                ProtocolVersions.V2025_11_25, "CompleteRequest", request).IsValid.Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(401, ProbeResponseClassification.AuthenticationChallenge)]
    [InlineData(503, ProbeResponseClassification.NoResponse)]
    [InlineData(200, ProbeResponseClassification.ParserBoundary)]
    [InlineData(-1, ProbeResponseClassification.PolicyBlocked)]
    public async Task ValidateJsonRpcComplianceAsync_CompletionPreparationFailure_ShouldNotDispatch(
        int statusCode, ProbeResponseClassification expected)
    {
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"completions\":{},\"prompts\":{}}},\"id\":\"init\"}"));
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.PromptsList,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = statusCode, IsSuccess = statusCode == 200, RawJson = "{\"result\":{\"prompts\":false}}",
                ProbeContext = statusCode < 0 ? new ProbeContext { ResponseClassification = ProbeResponseClassification.PolicyBlocked } : null
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", ProtocolVersion = "2025-11-25" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.OptionalCapabilityObservations.Should().ContainSingle(observation =>
            observation.Capability == McpSpecConstants.Capabilities.Completions && !observation.Attempted &&
            observation.Supported == null && observation.Classification == expected &&
            observation.PreparationMethod == ValidationConstants.Methods.PromptsList);
        _mcpHttpClientMock.Verify(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.CompletionComplete,
            It.IsAny<object?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_LoggingProbe_ShouldSupplyValidParameters()
    {
        object? parameters = null;
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"logging\":{}}},\"id\":\"init\"}"));
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.LoggingSetLevel,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, object?, CancellationToken>((_, _, value, _) => parameters = value)
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"id\":\"logging\",\"result\":{}}",
                ValidationConstants.Methods.LoggingSetLevel, "logging"));

        await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", ProtocolVersion = "2025-11-25" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        parameters.Should().NotBeNull();
        var request = System.Text.Json.JsonSerializer.SerializeToNode(new
            { jsonrpc = "2.0", id = "logging", method = ValidationConstants.Methods.LoggingSetLevel, @params = parameters });
        SchemaValidationHelpers.ValidateDefinition(new EmbeddedSchemaRegistry(), new JsonSchemaValidator(),
            ProtocolVersions.V2025_11_25, "SetLevelRequest", request!).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("2025-03-26", "logging", "logging/setLevel", "{}", true)]
    [InlineData("2025-11-25", "logging", "logging/setLevel", "{}", true)]
    [InlineData("2025-11-25", "completions", "completion/complete", "{\"completion\":{\"values\":[]}}", true)]
    [InlineData("2026-07-28", "completions", "completion/complete", "{\"resultType\":\"complete\",\"completion\":{\"values\":[]}}", true)]
    [InlineData("2025-03-26", "logging", "logging/setLevel", "{\"code\":-32601,\"message\":\"Method not found\"}", false)]
    [InlineData("2025-11-25", "logging", "logging/setLevel", "{\"code\":-32601,\"message\":\"Method not found\"}", false)]
    public async Task ValidateJsonRpcComplianceAsync_CorrelatedOptionalResponse_ShouldRetainConclusiveEvidence(
        string version, string capability, string method, string payload, bool expectedSupport)
    {
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"id\":\"init\",\"result\":{\"capabilities\":{\"" + capability + "\":{},\"prompts\":{}}}}"));
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), method,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                RawJson = "{\"jsonrpc\":\"2.0\",\"id\":\"sent\",\"" + (expectedSupport ? "result" : "error") + "\":" + payload + "}",
                ProbeContext = new ProbeContext { Method = method, RequestId = "sent", ProtocolVersion = version }
            });
        _mcpHttpClientMock.Setup(client => client.SendHttpTransportProbeAsync(
                It.IsAny<HttpTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpTransportProbeRequest request, CancellationToken _) =>
                CreateTransportProbeResponse(request, 503, string.Empty));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", Transport = "http", ProtocolVersion = version },
            new ProtocolComplianceConfig
            {
                ProtocolVersion = version,
                ModernDiscovery = version == "2026-07-28"
                    ? new ModernDiscoveryEvidence { IsValid = true, CapabilityNames = [capability, "prompts"], SupportedVersions = [version] }
                    : null
            });

        result.OptionalCapabilityObservations.Should().ContainSingle(observation =>
            observation.Capability == capability && observation.Attempted && observation.Supported == expectedSupport);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateJsonRpcComplianceAsync_BlockedOptionalProbe_ShouldRetainPolicyOutcome(bool throws)
    {
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"logging\":{},\"completions\":{},\"prompts\":{}}},\"id\":\"init\"}"));
        foreach (var method in new[] { ValidationConstants.Methods.LoggingSetLevel, ValidationConstants.Methods.CompletionComplete })
        {
            var setup = _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), method,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()));
            if (throws) setup.ThrowsAsync(new Mcp.Benchmark.Core.Exceptions.OperationAdmissionException("Synthetic admission denial."));
            else setup.ReturnsAsync(new JsonRpcResponse
            {
                IsSuccess = false,
                StatusCode = -1,
                ProbeContext = new ProbeContext { ResponseClassification = ProbeResponseClassification.PolicyBlocked }
            });
        }

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", ProtocolVersion = "2025-03-26" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-03-26" });

        result.OptionalCapabilityObservations.Should().HaveCount(2).And.OnlyContain(observation =>
            observation.Declared && observation.Supported == null &&
            observation.Classification == ProbeResponseClassification.PolicyBlocked);
        result.Findings.Should().NotContain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingSupported ||
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityCompletionsSupported ||
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingDeclaredButUnsupported ||
            finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityCompletionsDeclaredButUnsupported);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_ResultTextContainingErrorCode_ShouldNotBeMethodNotFound()
    {
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"logging\":{}}},\"id\":\"init\"}"));
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.LoggingSetLevel,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"id\":\"logging\",\"result\":{\"text\":\"Documented code -32601\"}}",
                ValidationConstants.Methods.LoggingSetLevel, "logging"));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", ProtocolVersion = "2025-03-26" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-03-26" });

        result.Findings.Should().NotContain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingDeclaredButUnsupported);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingSupported);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateJsonRpcComplianceAsync_OptionalProbeCancellation_ShouldRetainCompletedObservation(bool cancelDuringPreparation)
    {
        using var cancellation = new CancellationTokenSource();
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"logging\":{},\"completions\":{},\"prompts\":{}}},\"id\":\"init\"}"));
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.LoggingSetLevel,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"id\":\"logging\",\"result\":{}}",
                ValidationConstants.Methods.LoggingSetLevel, "logging"));
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.CompletionComplete,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<JsonRpcResponse>(cancellation.Token);
            });
        if (cancelDuringPreparation)
            _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.PromptsList,
                    It.IsAny<object?>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    cancellation.Cancel();
                    return Task.FromCanceled<JsonRpcResponse>(cancellation.Token);
                });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "https://example.invalid/mcp", ProtocolVersion = "2025-03-26" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-03-26" }, cancellation.Token);

        result.Status.Should().Be(TestStatus.Cancelled);
        result.OptionalCapabilityObservations.Should().Contain(observation => observation.Method == ValidationConstants.Methods.LoggingSetLevel && observation.Supported == true);
        _mcpHttpClientMock.Verify(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.CompletionComplete,
            It.IsAny<object?>(), It.IsAny<CancellationToken>()), cancelDuringPreparation ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithSupportedOptionalMethods_ShouldRespectRequestDirection()
    {
        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"roots\":{},\"logging\":{},\"sampling\":{},\"completions\":{},\"prompts\":{}}},\"id\":\"init\"}"));

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.RootsList,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"roots\":[]},\"id\":\"roots\"}"));

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.LoggingSetLevel,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"logging\"}",
                ValidationConstants.Methods.LoggingSetLevel, "logging"));

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.SamplingCreateMessage,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"sampling\"}"));

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.CompletionComplete,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"completion\":{\"values\":[]}},\"id\":\"complete\"}",
                ValidationConstants.Methods.CompletionComplete, "complete"));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-03-26" });

        result.Findings.Should().NotContain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityRootsSupported);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingSupported);
        result.Findings.Should().NotContain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilitySamplingSupported);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityCompletionsSupported);
        result.Findings.Should().NotContain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityLoggingSupportedButUndeclared);
        result.Findings.Should().NotContain(finding => finding.RuleId == ValidationFindingRuleIds.OptionalCapabilityCompletionsSupportedButUndeclared);
        _mcpHttpClientMock.Verify(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.RootsList,
            It.IsAny<object?>(), It.IsAny<CancellationToken>()), Times.Never);
        _mcpHttpClientMock.Verify(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.SamplingCreateMessage,
            It.IsAny<object?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithClientSideCapabilities_ShouldEmitAiSafetyAdvisories()
    {
        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"roots\":{},\"sampling\":{\"tools\":{}},\"elicitation\":{\"url\":{}},\"tasks\":{\"list\":{},\"requests\":{\"tools\":{\"call\":{}},\"sampling\":{\"createMessage\":{}},\"elicitation\":{\"create\":{}}}}}},\"id\":\"init\"}"));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.Findings.Should().Contain(finding =>
            finding.RuleId == ValidationFindingRuleIds.AiClientCapabilityAdvertisedByServer &&
            finding.Metadata["capability"] == McpSpecConstants.Capabilities.Roots);
        result.Findings.Should().Contain(finding =>
            finding.RuleId == ValidationFindingRuleIds.AiClientCapabilityAdvertisedByServer &&
            finding.Metadata["capability"] == McpSpecConstants.Capabilities.Sampling);
        result.Findings.Should().Contain(finding =>
            finding.RuleId == ValidationFindingRuleIds.AiClientCapabilityAdvertisedByServer &&
            finding.Metadata["capability"] == McpSpecConstants.Capabilities.Elicitation);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.AiRootsBoundaryAdvisory);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.AiSamplingHumanReviewAdvisory);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.AiElicitationConsentAdvisory);

        var taskFinding = result.Findings.Should().ContainSingle(finding => finding.RuleId == ValidationFindingRuleIds.AiTasksIsolationAdvisory).Subject;
        taskFinding.Metadata["taskCapabilities"].Should().Contain(McpSpecConstants.Capabilities.TasksRequestsToolsCall);
        taskFinding.Metadata["taskCapabilities"].Should().Contain(McpSpecConstants.Capabilities.TasksList);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithoutAiCapabilities_ShouldNotEmitAiSafetyAdvisories()
    {
        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"tools\":{}}},\"id\":\"init\"}"));

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.Findings.Should().NotContain(finding => finding.Category == "AiSafety");
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_ShouldPopulateProtocolDetailSnapshots()
    {
        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig());

        result.NotificationHandling.NotificationFormatCorrect.Should().BeTrue();
        result.NotificationHandling.SubscriptionMechanismWorking.Should().BeNull();
        result.NotificationHandling.UnsubscriptionWorking.Should().BeNull();
        result.NotificationHandling.NotificationsReceived.Should().BeNull();
        result.MessageFormat.RequestFormatValid.Should().BeTrue();
        result.MessageFormat.ResponseFormatValid.Should().BeTrue();
        result.MessageFormat.ErrorFormatValid.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithPlainText400ForUnknownMethod_ShouldFailErrorCodeCompliance()
    {
        _mcpHttpClientMock
            .Setup(client => client.ValidateErrorCodesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcErrorValidationResult
            {
                Tests =
                [
                    new JsonRpcErrorTest
                    {
                        Name = "Parse Error",
                        ExpectedErrorCode = -32700,
                        IsValid = true,
                        ActualResponse = CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32700},\"id\":null}")
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Invalid Request - Missing jsonrpc",
                        ExpectedErrorCode = -32600,
                        IsValid = true,
                        ActualResponse = CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32600},\"id\":1}")
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Method Not Found",
                        ExpectedErrorCode = -32601,
                        IsValid = false,
                        ActualResponse = new JsonRpcResponse
                        {
                            StatusCode = 400,
                            IsSuccess = false,
                            RawJson = "JSON RPC not handled: \"nonexistent_method\" unsupported"
                        }
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Invalid Params",
                        ExpectedErrorCode = -32602,
                        IsValid = true,
                        ActualResponse = CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602},\"id\":1}")
                    }
                ],
                OverallScore = 75,
                IsCompliant = false
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig());

        result.JsonRpcCompliance.ErrorHandlingCompliant.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Description == "Error codes do not comply with JSON-RPC 2.0 standard error codes");
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithPlainText500ForMalformedJson_ShouldFailRequestFormat()
    {
        _mcpHttpClientMock
            .Setup(client => client.ValidateErrorCodesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcErrorValidationResult
            {
                Tests =
                [
                    new JsonRpcErrorTest
                    {
                        Name = "Parse Error",
                        ExpectedErrorCode = -32700,
                        IsValid = false,
                        ActualResponse = new JsonRpcResponse
                        {
                            StatusCode = 500,
                            IsSuccess = false,
                            RawJson = "Internal server error while parsing request"
                        }
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Invalid Request - Missing jsonrpc",
                        ExpectedErrorCode = -32600,
                        IsValid = true,
                        ActualResponse = CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32600},\"id\":1}")
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Method Not Found",
                        ExpectedErrorCode = -32601,
                        IsValid = true,
                        ActualResponse = CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32601},\"id\":1}")
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Invalid Params",
                        ExpectedErrorCode = -32602,
                        IsValid = true,
                        ActualResponse = CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602},\"id\":1}")
                    }
                ],
                OverallScore = 75,
                IsCompliant = false
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig());

        result.MessageFormat.RequestFormatValid.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Description == "Request format does not comply with JSON-RPC 2.0 specification");
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithStdioRawProbeDrops_ShouldSkipUnobservableMalformedRequestFailures()
    {
        _mcpHttpClientMock
            .Setup(client => client.ValidateErrorCodesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcErrorValidationResult
            {
                Tests =
                [
                    new JsonRpcErrorTest
                    {
                        Name = "Parse Error",
                        ExpectedErrorCode = -32700,
                        IsValid = false,
                        ActualResponse = new JsonRpcResponse
                        {
                            StatusCode = 500,
                            IsSuccess = false,
                            Error = "No response"
                        }
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Invalid Request - Missing jsonrpc",
                        ExpectedErrorCode = -32600,
                        IsValid = false,
                        ActualResponse = new JsonRpcResponse
                        {
                            StatusCode = 500,
                            IsSuccess = false,
                            Error = "No response"
                        }
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Method Not Found",
                        ExpectedErrorCode = -32601,
                        IsValid = true,
                        ActualResponse = CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32601},\"id\":1}")
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Invalid Params",
                        ExpectedErrorCode = -32602,
                        IsValid = false,
                        ActualResponse = new JsonRpcResponse
                        {
                            StatusCode = 500,
                            IsSuccess = false,
                            Error = "No response"
                        }
                    }
                ],
                OverallScore = 25,
                IsCompliant = false
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "npx -y mcpval-localmcp", Transport = "stdio", ProtocolVersion = "2025-11-25" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.MessageFormat.RequestFormatValid.Should().BeNull();
        result.JsonRpcCompliance.ErrorHandlingCompliant.Should().BeTrue();
        result.Violations.Should().NotContain(v => v.Description.Contains("Parse Error", StringComparison.Ordinal));
        result.Violations.Should().NotContain(v => v.Description.Contains("Invalid Request - Missing jsonrpc", StringComparison.Ordinal));
        result.Violations.Should().NotContain(v => v.Description.Contains("Invalid Params", StringComparison.Ordinal));
        result.Violations.Should().NotContain(v => v.Description == "Request format does not comply with JSON-RPC 2.0 specification");
        result.Findings.Should().Contain(f => f.RuleId == "MCP.GUIDELINE.PROTOCOL.STDIO_RAW_ERROR_PROBE_SKIPPED");
        result.StdioTransport.Should().NotBeNull();
        result.StdioTransport!.Probes.Should().Contain(probe =>
            probe.CheckId == ValidationConstants.CheckIds.StdioParserBoundary &&
            probe.Mandatory == false &&
            probe.Passed == null);
        result.Findings.Should().Contain(f => f.RuleId == "MCP.GUIDELINE.STDIO.PARSER_BOUNDARY_PROBE_SKIPPED");
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithStdioTransportFailures_ShouldReportTransportViolations()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendStdioTransportProbeAsync(
                It.Is<StdioTransportProbeRequest>(request => request.Kind == StdioTransportProbeKind.MessageExchange),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((StdioTransportProbeRequest request, CancellationToken _) => new StdioTransportProbeResponse
            {
                ProbeId = request.ProbeId,
                Kind = request.Kind,
                StatusCode = 200,
                IsSuccess = true,
                Executed = true,
                RawStdout = "debug: starting server"
            });

        _mcpHttpClientMock
            .Setup(client => client.SendStdioTransportProbeAsync(
                It.Is<StdioTransportProbeRequest>(request => request.Kind == StdioTransportProbeKind.ShutdownLifecycle),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((StdioTransportProbeRequest request, CancellationToken _) => new StdioTransportProbeResponse
            {
                ProbeId = request.ProbeId,
                Kind = request.Kind,
                StatusCode = 500,
                IsSuccess = false,
                Executed = true,
                ProcessExited = false,
                Restarted = false,
                ShutdownMode = "kill"
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "npx -y mcpval-localmcp", Transport = "stdio" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.StdioTransport.Should().NotBeNull();
        result.StdioTransport!.FailedMandatoryProbeCount.Should().Be(2);
        result.Violations.Should().Contain(violation => violation.CheckId == ValidationConstants.CheckIds.StdioStdoutJsonRpcOnly);
        result.Violations.Should().Contain(violation => violation.CheckId == ValidationConstants.CheckIds.StdioLifecycleShutdown);
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_WithUnobservableStdioTransportProbe_ShouldMarkInconclusive()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendStdioTransportProbeAsync(
                It.Is<StdioTransportProbeRequest>(request => request.Kind == StdioTransportProbeKind.MessageExchange),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((StdioTransportProbeRequest request, CancellationToken _) => new StdioTransportProbeResponse
            {
                ProbeId = request.ProbeId,
                Kind = request.Kind,
                StatusCode = -1,
                IsSuccess = false,
                Executed = false,
                Error = "No response from STDIO stdout."
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "npx -y mcpval-localmcp", Transport = "stdio" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-11-25" });

        result.Status.Should().Be(TestStatus.Inconclusive);
        result.StdioTransport.Should().NotBeNull();
        result.StdioTransport!.Probes.Should().Contain(probe => probe.Mandatory && probe.Passed == null);
        result.Violations.Should().NotContain(violation => violation.CheckId == ValidationConstants.CheckIds.StdioStdoutJsonRpcOnly);
        result.Findings.Should().Contain(f => f.RuleId == "MCP.GUIDELINE.STDIO.TRANSPORT_PROBE_INCONCLUSIVE");
    }

    [Fact]
    public async Task ValidateJsonRpcComplianceAsync_ShouldUseDeclaredListMethodForBatchProbe()
    {
        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{\"tools\":{}}},\"id\":\"init\"}"));

        _mcpHttpClientMock
            .Setup(client => client.SendRawJsonAsync(
                It.IsAny<string>(),
                It.Is<string>(raw => raw.Contains("\"method\": \"tools/list\"", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "[{\"jsonrpc\":\"2.0\",\"result\":{\"tools\":[]},\"id\":1},{\"jsonrpc\":\"2.0\",\"result\":{\"tools\":[]},\"id\":2}]"
            });

        var result = await CreateValidator().ValidateJsonRpcComplianceAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ProtocolComplianceConfig { ProtocolVersion = "2025-03-26" });

        result.Violations.Should().NotContain(v => v.Description.Contains("Batch processing", StringComparison.OrdinalIgnoreCase));
        _mcpHttpClientMock.Verify(client => client.SendRawJsonAsync(
            It.IsAny<string>(),
            It.Is<string>(raw => raw.Contains("\"method\": \"tools/list\"", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>(),
            It.IsAny<bool>()), Times.AtLeastOnce);
    }

    private ProtocolComplianceValidator CreateValidator() =>
        new(_loggerMock.Object, _mcpHttpClientMock.Object, _ruleRegistry, _applicabilityResolver, _protocolFeatureResolver);

    private void SetupHappyPathHttpClient()
    {
        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.PromptsList,
            It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"id\":\"catalog\",\"result\":{\"prompts\":[{\"name\":\"observed-prompt\",\"arguments\":[{\"name\":\"query\"}]}]}}"));
        _mcpHttpClientMock
            .Setup(client => client.ValidateErrorCodesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcErrorValidationResult
            {
                IsCompliant = true,
                OverallScore = 100,
                Tests =
                [
                    new JsonRpcErrorTest
                    {
                        Name = "Parse Error",
                        ExpectedErrorCode = -32700,
                        IsValid = true,
                        ActualResponse = CreateParseErrorResponse()
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Invalid Request - Missing jsonrpc",
                        ExpectedErrorCode = -32600,
                        IsValid = true,
                        ActualResponse = CreateInvalidRequestResponse()
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Method Not Found",
                        ExpectedErrorCode = -32601,
                        IsValid = true,
                        ActualResponse = CreateMethodNotFoundResponse()
                    },
                    new JsonRpcErrorTest
                    {
                        Name = "Invalid Params",
                        ExpectedErrorCode = -32602,
                        IsValid = true,
                        ActualResponse = CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"Invalid params\"},\"id\":1}")
                    }
                ]
            });

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.Ping,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"ping\"}"));

        _mcpHttpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), ValidationConstants.Methods.ServerDiscover,
                It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"resultType\":\"complete\"},\"id\":\"discovery\"}"));

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                "non_existent_method",
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMethodNotFoundResponse());

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.RootsList,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMethodNotFoundResponse());

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.LoggingSetLevel,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMethodNotFoundResponse());

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.SamplingCreateMessage,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMethodNotFoundResponse());

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.CompletionComplete,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMethodNotFoundResponse());

        _mcpHttpClientMock
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.Initialize,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResponse("{\"jsonrpc\":\"2.0\",\"result\":{\"capabilities\":{}},\"id\":\"init\"}"));

        _mcpHttpClientMock
            .Setup(client => client.SendRawJsonAsync(
                It.IsAny<string>(),
                It.Is<string>(raw => raw == "{ invalid json }"),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(CreateParseErrorResponse());

        _mcpHttpClientMock
            .Setup(client => client.SendRawJsonAsync(
                It.IsAny<string>(),
                It.Is<string>(raw => raw.StartsWith("[{\"jsonrpc\"", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "[{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":1},{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":2}]"
            });

        _mcpHttpClientMock
            .Setup(client => client.SendRawJsonAsync(
                It.IsAny<string>(),
                It.Is<string>(raw => raw == "{\"jsonrpc\": \"2.0\", \"method\": \"notifications/initialized\"}"),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 204,
                IsSuccess = true,
                RawJson = string.Empty
            });

        _mcpHttpClientMock
            .Setup(client => client.SendRawJsonAsync(
                It.IsAny<string>(),
                It.Is<string>(raw => raw == "{\"JsonRpc\": \"2.0\", \"method\": \"ping\", \"id\": 1}"),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(CreateInvalidRequestResponse());

        _mcpHttpClientMock
            .Setup(client => client.SendAsync(It.IsAny<string>(), It.IsAny<HttpContent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.UnsupportedMediaType));

        _mcpHttpClientMock
            .Setup(client => client.SendHttpTransportProbeAsync(It.IsAny<HttpTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpTransportProbeRequest request, CancellationToken _) => CreateDefaultTransportProbeResponse(request));

        _mcpHttpClientMock
            .Setup(client => client.SendStdioTransportProbeAsync(It.IsAny<StdioTransportProbeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StdioTransportProbeRequest request, CancellationToken _) => CreateDefaultStdioTransportProbeResponse(request));
    }

    private static JsonRpcResponse CreateSuccessResponse(string rawJson, string? method = null, string? requestId = null) => new()
    {
        StatusCode = 200,
        IsSuccess = true,
        RawJson = rawJson,
        ProbeContext = requestId is null ? null : new ProbeContext { Method = method, RequestId = requestId }
    };

    private static JsonRpcResponse CreateMethodNotFoundResponse(string? method = null) => new()
    {
        StatusCode = 200,
        IsSuccess = true,
        RawJson = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32601,\"message\":\"Method not found\"},\"id\":\"missing\"}",
        ProbeContext = method is null ? null : new ProbeContext { Method = method, RequestId = "missing" }
    };

    private static JsonRpcResponse CreateParseErrorResponse() => new()
    {
        StatusCode = 200,
        IsSuccess = true,
        RawJson = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32700,\"message\":\"Parse error\"},\"id\":null}"
    };

    private static JsonRpcResponse CreateInvalidRequestResponse() => new()
    {
        StatusCode = 200,
        IsSuccess = true,
        RawJson = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32600,\"message\":\"Invalid Request\"},\"id\":1}"
    };

    private static HttpTransportProbeResponse CreateDefaultTransportProbeResponse(HttpTransportProbeRequest request)
    {
        if (request.Body?.Contains("transport-invalid-version", StringComparison.Ordinal) == true)
        {
            return CreateTransportProbeResponse(request, 400, string.Empty);
        }

        if (request.Body?.Contains("subscriptions/listen", StringComparison.Ordinal) == true)
        {
            return CreateSubscriptionProbeResponse(request, "mcpval-subscription-http");
        }

        if (request.Headers.ContainsKey("Origin"))
        {
            return CreateTransportProbeResponse(request, 403, string.Empty);
        }

        if (string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return CreateTransportProbeResponse(request, 405, string.Empty);
        }

        if (request.Body?.Contains("notifications/initialized", StringComparison.Ordinal) == true)
        {
            return CreateTransportProbeResponse(request, 202, string.Empty);
        }

        return CreateTransportProbeResponse(request, 200, "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"transport-initialize\"}");
    }

    private static HttpTransportProbeResponse CreateTransportProbeResponse(
        HttpTransportProbeRequest request,
        int statusCode,
        string body,
        string contentType = "application/json") => new()
    {
        StatusCode = statusCode,
        IsSuccess = statusCode is >= 200 and < 300,
        Body = body,
        ContentType = contentType,
        RequestHeaders = BuildRequestHeaders(request),
        Headers = string.IsNullOrWhiteSpace(contentType)
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = contentType }
    };

    private static HttpTransportProbeResponse CreateSubscriptionProbeResponse(
        HttpTransportProbeRequest request,
        string subscriptionId) => new()
    {
        StatusCode = 200,
        IsSuccess = true,
        ContentType = "text/event-stream",
        RequestHeaders = BuildRequestHeaders(request),
        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "text/event-stream" },
        SseEvents =
        [
            new SseEventRecord
            {
                Data = $"{{\"jsonrpc\":\"2.0\",\"method\":\"notifications/subscriptions/acknowledged\",\"params\":{{\"_meta\":{{\"io.modelcontextprotocol/subscriptionId\":\"{subscriptionId}\"}},\"notifications\":{{}}}}}}"
            }
        ]
    };

    private static StdioTransportProbeResponse CreateDefaultStdioTransportProbeResponse(StdioTransportProbeRequest request)
    {
        if (request.Kind == StdioTransportProbeKind.ShutdownLifecycle)
        {
            return new StdioTransportProbeResponse
            {
                ProbeId = request.ProbeId,
                Kind = request.Kind,
                StatusCode = 200,
                IsSuccess = true,
                Executed = true,
                ProcessExited = true,
                Restarted = true,
                ShutdownMode = "stdin-close"
            };
        }

        return new StdioTransportProbeResponse
        {
            ProbeId = request.ProbeId,
            Kind = request.Kind,
            StatusCode = 200,
            IsSuccess = true,
            Executed = true,
            RawStdout = "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"stdio-transport-ping\"}"
        };
    }

    private static Dictionary<string, string> BuildRequestHeaders(HttpTransportProbeRequest request)
    {
        var headers = new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(request.ContentType))
        {
            headers["Content-Type"] = request.ContentType!;
        }

        return headers;
    }

    [Fact]
    public async Task ValidateNotificationHandlingAsync_WithInitializedNotificationAccepted_ShouldPass()
    {
        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Endpoint = "http://localhost:8080/mcp",
            Transport = "http"
        };

        var result = await validator.ValidateNotificationHandlingAsync(serverConfig, new ProtocolComplianceConfig());

        result.Status.Should().Be(TestStatus.Passed);
        result.Violations.Should().BeEmpty();

        _mcpHttpClientMock.Verify(client => client.SendRawJsonAsync(
            It.IsAny<string>(),
            It.Is<string>(raw => raw == "{\"jsonrpc\": \"2.0\", \"method\": \"notifications/initialized\"}"),
            It.IsAny<CancellationToken>(),
            It.IsAny<bool>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task ValidateNotificationHandlingAsync_WithTransientRateLimit_ShouldSkip()
    {
        _mcpHttpClientMock
            .Setup(client => client.SendRawJsonAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 429,
                IsSuccess = false,
                Error = "HTTP 429 Too Many Requests",
                RawJson = "too many requests"
            });

        var validator = CreateValidator();
        var serverConfig = new McpServerConfig
        {
            Endpoint = "http://localhost:8080/mcp",
            Transport = "http"
        };

        var result = await validator.ValidateNotificationHandlingAsync(serverConfig, new ProtocolComplianceConfig());

        result.Status.Should().Be(TestStatus.Skipped);
        result.Violations.Should().BeEmpty();
        result.Message.Should().Contain("transient transport pressure");
    }

    public void Dispose()
    {
        _loggerMock.Reset();
        _mcpHttpClientMock.Reset();
    }
}