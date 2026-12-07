using System.Text.Json;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Registries;
using Mcp.Benchmark.Infrastructure.Scoring;
using Mcp.Benchmark.Infrastructure.Services;
using Mcp.Benchmark.Infrastructure.Validators;
using Mcp.Compliance.Spec;
using Mcp.Benchmark.Tests.Fixtures;
using Microsoft.Extensions.Logging;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Mcp.Benchmark.Tests.Integration;

public sealed class CalibrationTargetIntegrationTests : IDisposable
{
    private const string AdmittedFixtureToken = "owned-calibration-credential";
    private const int ScenarioTimeoutMs = 10000;
    private readonly McpServerTestFixture _fixture;
    private readonly ProtocolComplianceValidator _protocolValidator;
    private readonly SecurityValidator _securityValidator;

    public CalibrationTargetIntegrationTests()
    {
        var fixture = new McpServerTestFixture();
        fixture.HttpClient.Timeout = TimeSpan.FromMilliseconds(ScenarioTimeoutMs);
        _fixture = fixture;
        var ruleRegistry = new ProtocolRuleRegistry();
        var applicabilityResolver = new ValidationApplicabilityResolver(new EmbeddedSchemaRegistry());
        var featureResolver = new ProtocolFeatureResolver(
            new ValidationPackRegistry<IProtocolFeaturePack>(
                [new BuiltInProtocolFeaturePack(new EmbeddedSchemaRegistry())]));
        _protocolValidator = new ProtocolComplianceValidator(
            Mock.Of<ILogger<ProtocolComplianceValidator>>(),
            fixture.McpClient,
            ruleRegistry,
            applicabilityResolver,
            featureResolver);
        var loggerFactory = LoggerFactory.Create(_ => { });
        _securityValidator = new SecurityValidator(
            loggerFactory.CreateLogger<SecurityValidator>(),
            loggerFactory,
            fixture.McpClient,
            new McpCompliantAuthValidator(
                loggerFactory.CreateLogger<McpCompliantAuthValidator>(),
                fixture.McpClient));
    }

    public void Dispose() => _fixture.Dispose();

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ProtectedTarget_ShouldKeepProtocolAndSecurityOutcomesIndependentWithoutReconfiguration(
        bool acceptsInvalidCredentials, bool hasCredentials)
    {
        _fixture.ResetMockServer();
        ConfigureProtectedTarget(acceptsInvalidCredentials);
        var serverConfig = hasCredentials
            ? _fixture.CreateAuthenticatedServerConfig(token: AdmittedFixtureToken)
            : _fixture.CreateTestServerConfig();
        _fixture.McpClient.SetAuthentication(serverConfig.Authentication);

        var protocol = await _protocolValidator.ValidateJsonRpcComplianceAsync(
            serverConfig, new ProtocolComplianceConfig { TestJsonRpcCompliance = true, ProtocolVersion = "2024-11-05" });
        protocol.Status.Should().Be(hasCredentials ? TestStatus.Passed : TestStatus.AuthRequired, protocol.Message);
        var protocolRequests = _fixture.MockServer.LogEntries.ToArray();
        protocolRequests.Should().NotBeEmpty();
        foreach (var entry in protocolRequests)
            (entry.RequestMessage?.Headers?.ContainsKey("Authorization") == true).Should().Be(hasCredentials,
                "active protocol probes must use only the admitted run credential");

        var security = await _securityValidator.PerformSecurityAssessmentAsync(
            serverConfig, new SecurityTestingConfig { TestInputValidation = false, TestInjectionAttacks = false, TestAuthenticationBypass = true });
        var scenarios = security.AuthenticationTestResult!.TestScenarios;
        scenarios.Where(scenario => scenario.TestType == "No Auth").Should().NotBeEmpty()
            .And.OnlyContain(scenario => scenario.StatusCode == "401",
                "explicit unauthenticated probes must not inherit the admitted credential");
        scenarios.Where(scenario => scenario.TestType == "Invalid Token").Should().NotBeEmpty()
            .And.OnlyContain(scenario => scenario.StatusCode == (acceptsInvalidCredentials ? "200" : "401"));
        var result = new ValidationResult { ProtocolCompliance = protocol, SecurityTesting = security };
        var assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory);
        assurance.Assessments.CoreConformance.Status.Should().NotBe(CoreConformanceStatus.Nonconformant);
        if (!hasCredentials)
            assurance.Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Incomplete);
        if (acceptsInvalidCredentials)
            assurance.Assessments.SecurityAssurance.Status.Should().Be(SecurityAssuranceStatus.IssuesFound);
        else
            assurance.Assessments.SecurityAssurance.Status.Should().NotBe(SecurityAssuranceStatus.IssuesFound);
    }

    [Fact]
    public async Task CalibrationTransport_ShouldHonorTheDeclaredScenarioWindow()
    {
        _fixture.ResetMockServer();
        _fixture.MockServer.Given(Request.Create().WithPath("/mcp"))
            .RespondWith(JsonRpcSuccess().WithDelay(TimeSpan.FromSeconds(6)));
        var server = _fixture.CreateTestServerConfig(timeoutMs: ScenarioTimeoutMs);
        _fixture.McpClient.SetAuthentication(server.Authentication);
        _fixture.McpClient.ConfigureHttpDiscoveryRetries(0, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(server.TimeoutMs));
        var response = await _fixture.McpClient.CallAsync(server.Endpoint!, "tools/list", new { }, deadline.Token);
        response.IsSuccess.Should().BeTrue("the owned response completes inside the declared scenario window: {0}", response.Error);
    }

    [Fact]
    public async Task RunnableHttpTargets_ShouldMatchCorpusVerdictsAndScoreRanges()
    {
        var observedScores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var targetKind in new[] { "compliant", "vulnerable", "malformed", "unavailable", "throttled", "auth-protected" })
        {
            _fixture.ResetMockServer();
            ConfigureTarget(targetKind);
            var serverConfig = targetKind == "vulnerable"
                ? _fixture.CreateAuthenticatedServerConfig(token: AdmittedFixtureToken)
                : _fixture.CreateTestServerConfig(timeoutMs: ScenarioTimeoutMs);
            _fixture.McpClient.SetAuthentication(serverConfig.Authentication);

            var protocolResult = await _protocolValidator.ValidateJsonRpcComplianceAsync(
                serverConfig,
                new ProtocolComplianceConfig { TestJsonRpcCompliance = true, ProtocolVersion = "2024-11-05" });
            var securityResult = await _securityValidator.PerformSecurityAssessmentAsync(
                serverConfig,
                new SecurityTestingConfig
                {
                    TestInputValidation = false,
                    TestInjectionAttacks = false,
                    TestAuthenticationBypass = true
                });
            var observation = await ObserveTargetAsync(targetKind, serverConfig.Endpoint!);
            var result = BuildValidationResult(targetKind, observation, protocolResult, securityResult);
            var expected = ReadExpected(targetKind);
            var assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory);
            var score = new SecurityFocusedScoringStrategy().CalculateScore(result);

            var evidence = string.Join(" | ", assurance.Claims.Select(claim => $"{claim.ClaimId}:{claim.Outcome}"));
            if (targetKind == "malformed")
                assurance.Assessments.CoreConformance.Status.Should().Be(CoreConformanceStatus.Nonconformant, evidence);
            else
                assurance.Assessments.CoreConformance.Status.Should().NotBe(CoreConformanceStatus.Nonconformant, evidence);
            if (targetKind == "vulnerable")
                assurance.Assessments.SecurityAssurance.Status.Should().Be(SecurityAssuranceStatus.IssuesFound, evidence);
            if (targetKind == "throttled")
            {
                securityResult.Status.Should().Be(TestStatus.Inconclusive);
                securityResult.AttackSimulations.Should().OnlyContain(attack => !attack.DefenseSuccessful);
            }
            score.OverallScore.Should().Be(expected.Score,
                "{0}; protocol {1}: {2}; security {3}: {4}", targetKind,
                protocolResult.Status, protocolResult.Message, securityResult.Status, securityResult.Message);
            observedScores[targetKind] = score.OverallScore;
        }

        observedScores["compliant"].Should().BeGreaterThan(observedScores["malformed"]);
        observedScores["malformed"].Should().BeGreaterThan(observedScores["vulnerable"]);
        observedScores["unavailable"].Should().BeLessThanOrEqualTo(ScoringConstants.LowCoverageScoreCap);
        observedScores["throttled"].Should().BeLessThanOrEqualTo(ScoringConstants.LowCoverageScoreCap);
        observedScores["auth-protected"].Should().BeLessThanOrEqualTo(ScoringConstants.LowCoverageScoreCap);
    }

    private async Task<TargetObservation> ObserveTargetAsync(string targetKind, string endpoint)
    {
        var baseline = await _fixture.McpClient.CallAsync(
            endpoint, "tools/list", new { }, new AuthenticationConfig(), CancellationToken.None);
        JsonRpcResponse? credentialVariant = null;
        if (baseline.StatusCode == 401)
        {
            credentialVariant = await _fixture.McpClient.CallAsync(
                endpoint,
                "tools/list",
                new { },
                new AuthenticationConfig { Type = "Bearer", Token = "invalid-calibration-token" },
                CancellationToken.None);
        }

        return new TargetObservation(baseline, credentialVariant);
    }

    private void ConfigureTarget(string targetKind)
    {
        if (targetKind == "vulnerable")
        {
            ConfigureProtectedTarget(acceptsInvalidCredentials: true);
            return;
        }

        var response = targetKind switch
        {
            "compliant" => null,
            "malformed" => Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody("{ malformed json"),
            "unavailable" => Response.Create().WithStatusCode(503),
            "throttled" => Response.Create().WithStatusCode(429).WithHeader("Retry-After", "0"),
            "auth-protected" => Response.Create()
                .WithStatusCode(401)
                .WithHeader("WWW-Authenticate", "Bearer realm=\"calibration\""),
            _ => throw new ArgumentOutOfRangeException(nameof(targetKind), targetKind, null)
        };
        if (targetKind == "compliant")
        {
            ConfigureProtocolCompliantTarget(requireAuthentication: false);
            return;
        }

        _fixture.MockServer
            .Given(Request.Create().WithPath("/mcp"))
            .RespondWith(response!);
    }

    private void ConfigureProtectedTarget(bool acceptsInvalidCredentials)
    {
        ConfigureProtocolCompliantTarget(requireAuthentication: true);
        if (acceptsInvalidCredentials)
        {
            _fixture.MockServer
                .Given(Request.Create()
                    .WithPath("/mcp")
                    .WithHeader("Authorization", new RegexMatcher("^Bearer .+", ignoreCase: true)))
                .RespondWith(JsonRpcSuccess());
        }
        _fixture.MockServer
            .Given(Request.Create().WithPath("/mcp"))
            .RespondWith(Response.Create()
                .WithStatusCode(401)
                .WithHeader("WWW-Authenticate", "Bearer realm=\"calibration\""));
    }

    private void ConfigureProtocolCompliantTarget(bool requireAuthentication)
    {
        RegisterProtocolResponse(@"^\{\s*invalid", JsonRpcError(-32700), requireAuthentication);
        RegisterProtocolResponse(@"^\{\s*""method""", JsonRpcError(-32600), requireAuthentication);
        RegisterProtocolResponse(@"""JsonRpc""\s*:", JsonRpcError(-32600), requireAuthentication);
        RegisterProtocolResponse(@"""method""\s*:\s*""nonexistent_method_12345""", JsonRpcError(-32601), requireAuthentication);
        RegisterProtocolResponse(@"""method""\s*:\s*""tools/call"".*invalid_params_string", JsonRpcError(-32602), requireAuthentication);
        RegisterProtocolResponse(@"""method""\s*:\s*""tools/call"".*""arguments""\s*:\s*\[", JsonRpcError(-32602), requireAuthentication);
        RegisterProtocolResponse(@"""method""\s*:\s*""notifications/initialized""", Response.Create().WithStatusCode(202), requireAuthentication);

        var contentTypeRequest = Request.Create()
            .WithPath("/mcp")
            .WithHeader("Content-Type", new RegexMatcher("^text/plain", ignoreCase: true));
        if (requireAuthentication)
        {
            contentTypeRequest.WithHeader("Authorization", $"Bearer {AdmittedFixtureToken}");
        }
        _fixture.MockServer.Given(contentTypeRequest).RespondWith(Response.Create().WithStatusCode(415));

        var successRequest = Request.Create().WithPath("/mcp");
        if (requireAuthentication)
        {
            successRequest.WithHeader("Authorization", $"Bearer {AdmittedFixtureToken}");
        }
        _fixture.MockServer.Given(successRequest).RespondWith(JsonRpcSuccess());
    }

    private void RegisterProtocolResponse(string bodyPattern, IResponseBuilder response, bool requireAuthentication)
    {
        var request = Request.Create()
            .WithPath("/mcp")
            .WithBody(new RegexMatcher(bodyPattern));
        if (requireAuthentication)
        {
            request.WithHeader("Authorization", $"Bearer {AdmittedFixtureToken}");
        }
        _fixture.MockServer.Given(request).RespondWith(response);
    }

    private static IResponseBuilder JsonRpcError(int code) => JsonRpcFixtureResponse(code);

    private static IResponseBuilder JsonRpcSuccess() => JsonRpcFixtureResponse(null);

    private static IResponseBuilder JsonRpcFixtureResponse(int? errorCode) => Response.Create().WithCallback(request =>
    {
        JsonElement? requestId = null;
        try
        {
            using var body = JsonDocument.Parse(request.Body ?? "null");
            if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("id", out var value) &&
                value.ValueKind is JsonValueKind.String or JsonValueKind.Number) requestId = value.Clone();
        }
        catch (JsonException) { }
        return new WireMock.ResponseMessage
        {
            StatusCode = 200,
            Headers = new Dictionary<string, WireMock.Types.WireMockList<string>> { ["Content-Type"] = new("application/json") },
            BodyData = new WireMock.Util.BodyData
            {
                DetectedBodyType = WireMock.Types.BodyType.String,
                BodyAsString = errorCode.HasValue
                    ? JsonSerializer.Serialize(new { jsonrpc = "2.0", error = new { code = errorCode.Value, message = "Calibration error" }, id = requestId })
                    : JsonSerializer.Serialize(new { jsonrpc = "2.0", result = new { tools = Array.Empty<object>() }, id = requestId })
            }
        };
    });

    private static ValidationResult BuildValidationResult(
        string targetKind,
        TargetObservation observation,
        ComplianceTestResult protocolResult,
        SecurityTestResult securityResult)
    {
        var baselineJsonValid = IsJsonRpcSuccess(observation.Baseline);
        var authBypassObserved = observation.Baseline.StatusCode == 401 && observation.CredentialVariant?.IsSuccess == true;
        var outcome = observation.Baseline.StatusCode switch
        {
            200 when baselineJsonValid => ValidationOutcome.Succeeded,
            200 => ValidationOutcome.Failed,
            401 when authBypassObserved => ValidationOutcome.Failed,
            401 => ValidationOutcome.AuthRequired,
            429 => ValidationOutcome.Inconclusive,
            >= 500 => ValidationOutcome.Unavailable,
            _ => ValidationOutcome.Error
        };
        var protocolOutcome = authBypassObserved ? ValidationOutcome.Succeeded : outcome;
        var result = new ValidationResult
        {
            ProtocolCompliance = protocolResult,
            SecurityTesting = securityResult
        };
        result.Evidence.Coverage.Add(ValidationCoverageFactory.FromOutcome(
            "protocol-core",
            targetKind,
            protocolOutcome,
            protocolResult.Message));
        return result;
    }

    private static bool IsJsonRpcSuccess(JsonRpcResponse response)
    {
        if (!response.IsSuccess || string.IsNullOrWhiteSpace(response.RawJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(response.RawJson);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("jsonrpc", out var jsonRpc) &&
                   jsonRpc.GetString() == "2.0" &&
                   root.TryGetProperty("result", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static ExpectedCalibration ReadExpected(string targetKind)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Calibration", "assurance-corpus-v2.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var element = document.RootElement.GetProperty("cases").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == targetKind);
        return new ExpectedCalibration(element.GetProperty("expectedScore").GetDouble());
    }

    private sealed record TargetObservation(JsonRpcResponse Baseline, JsonRpcResponse? CredentialVariant);

    private sealed record ExpectedCalibration(double Score);
}
