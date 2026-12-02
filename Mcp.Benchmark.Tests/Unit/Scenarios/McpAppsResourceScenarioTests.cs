using FluentAssertions;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Infrastructure.Scenarios;
using Moq;

namespace Mcp.Benchmark.Tests.Unit.Scenarios;

public sealed class McpAppsResourceScenarioTests
{
    [Theory]
    [InlineData("{")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":\"unrelated\",\"result\":{\"contents\":[]}}")]
    public async Task ExecuteAsync_RealHttpProtocolInvalidResponse_ShouldNotBecomeUnavailableContent(string body)
    {
        using var http = new HttpClient(new InvalidResourceResponseHandler(body));
        using var transport = new Mcp.Benchmark.Infrastructure.Http.McpHttpClient(http,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Mcp.Benchmark.Infrastructure.Http.McpHttpClient>.Instance,
            Mock.Of<IMcpClient>());
        var response = await transport.CallAsync("https://example.test/mcp", McpSpecConstants.ResourceMethods.Read,
            new { uri = "ui://weather/dashboard" }, CancellationToken.None);
        response.IsSuccess.Should().BeFalse();
        response.ProbeContext!.ResponseClassification.Should().Be(ProbeResponseClassification.ProtocolError);
        var client = new Mock<IMcpHttpClient>();
        client.Setup(instance => instance.CallAsync(It.IsAny<string>(), McpSpecConstants.ResourceMethods.Read,
                It.IsAny<object>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var execution = await ExecuteAsync(client.Object, ExecutionMode.Standard);
        execution.Scenario.Status.Should().Be(TestStatus.Failed);
        execution.Scenario.Findings.Should().ContainSingle().Which.RuleId.Should().Be(ValidationFindingRuleIds.AppsResourceReadInvalid);
        execution.Coverage.Should().Contain(item => item.ObservedOutcome == ValidationOutcome.Failed);
        execution.Observations.Should().ContainSingle().Which.ProbeContexts.Should().ContainSingle();
    }

    private sealed class InvalidResourceResponseHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_MalformedVersusBoundedContent_ShouldDistinguishObservedFailureFromAnalysisDebt(bool bounded)
    {
        var client = new Mock<IMcpHttpClient>();
        var raw = bounded ? System.Text.Json.JsonSerializer.Serialize(new
        {
            result = new { contents = new[] { new
            {
                uri = "ui://weather/dashboard", mimeType = "text/html;profile=mcp-app",
                text = new string('x', 2 * 1024 * 1024 + 1)
            } } }
        }) : "{";
        client.Setup(instance => instance.CallAsync(It.IsAny<string>(), McpSpecConstants.ResourceMethods.Read,
                It.IsAny<object>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = raw });
        var execution = await ExecuteAsync(client.Object, ExecutionMode.Standard);
        execution.Scenario.Status.Should().Be(bounded ? TestStatus.Inconclusive : TestStatus.Failed);
        if (bounded)
        {
            execution.Scenario.Findings.Should().BeEmpty();
            execution.Coverage.Should().Contain(item => item.Blocker == ValidationEvidenceBlocker.ParserBoundary);
        }
        else execution.Scenario.Findings.Should().ContainSingle().Which.RuleId.Should().Be(ValidationFindingRuleIds.AppsResourceReadInvalid);
    }

    [Fact]
    public async Task ExecuteAsync_UnselectedLinkedResource_ShouldRetainGapWithoutTargetFailure()
    {
        var client = new Mock<IMcpHttpClient>(MockBehavior.Strict);
        var execution = await ExecuteAsync(client.Object, ExecutionMode.Standard, selectedResources: ["ui://other"]);
        execution.Scenario.Status.Should().Be(TestStatus.Inconclusive);
        execution.Scenario.Findings.Should().BeEmpty();
        execution.Coverage.Should().OnlyContain(item => item.ObservedOutcome == ValidationOutcome.Inconclusive || item.ObservedOutcome == ValidationOutcome.Blocked);
        execution.Coverage.Should().Contain(item => item.Reason == "operation-selection" && item.Status == ValidationCoverageStatus.Blocked);
        client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExecuteAsync_DisabledResourceReads_ShouldNotExpandStandardExecution()
    {
        var client = new Mock<IMcpHttpClient>(MockBehavior.Strict);
        var execution = await ExecuteAsync(client.Object, ExecutionMode.Standard, readResources: false);
        execution.Scenario.Status.Should().Be(TestStatus.Skipped);
        execution.Coverage.Should().OnlyContain(item => item.ObservedOutcome == ValidationOutcome.Skipped);
        client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExecuteAsync_SafeMode_ShouldNotReadLinkedResource()
    {
        var client = new Mock<IMcpHttpClient>(MockBehavior.Strict);
        var execution = await ExecuteAsync(client.Object, ExecutionMode.Safe);

        execution.Scenario.Status.Should().Be(TestStatus.Skipped);
        client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExecuteAsync_StandardMode_ShouldReadAndRetainDigestOnly()
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(instance => instance.CallAsync(
                "https://example.test/mcp",
                McpSpecConstants.ResourceMethods.Read,
                It.IsAny<object>(),
                It.IsAny<AuthenticationConfig?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                RawJson = """
                    {"result":{"contents":[{"uri":"ui://weather/dashboard","mimeType":"text/html;profile=mcp-app","text":"<!doctype html><html></html>"}]}}
                    """
            });

        var execution = await ExecuteAsync(client.Object, ExecutionMode.Standard);

        execution.Scenario.Status.Should().Be(TestStatus.Passed);
        execution.Observations.Should().ContainSingle();
        execution.Observations.Single().Metadata["contentSha256"].Should().MatchRegex("^[a-f0-9]{64}$");
        execution.Observations.Single().RedactedPayloadPreview.Should().BeNull();
    }

    [Theory]
    [InlineData(401, TestStatus.AuthRequired, ValidationCoverageStatus.AuthRequired)]
    [InlineData(429, TestStatus.Inconclusive, ValidationCoverageStatus.Unavailable)]
    [InlineData(503, TestStatus.Inconclusive, ValidationCoverageStatus.Unavailable)]
    [InlineData(0, TestStatus.Inconclusive, ValidationCoverageStatus.Unavailable)]
    public async Task ExecuteAsync_UnavailableContent_ShouldNotBecomeAnalyzedContent(int status, TestStatus expected, ValidationCoverageStatus gap)
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(instance => instance.CallAsync(It.IsAny<string>(), McpSpecConstants.ResourceMethods.Read,
                It.IsAny<object>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = status, IsSuccess = false });

        var execution = await ExecuteAsync(client.Object, ExecutionMode.Standard);

        execution.Scenario.Status.Should().Be(expected);
        execution.Scenario.Findings.Should().BeEmpty();
        execution.Scenario.Summary.Should().Contain("analyzed 0").And.Contain("1 read(s) lack content evidence");
        execution.Coverage.Should().Contain(item => item.Status == gap && item.Confidence == EvidenceConfidenceLevel.None);
        execution.Observations.Should().ContainSingle().Which.ObservationKind.Should().Be("extension-content-unobserved");
    }

    [Fact]
    public async Task ExecuteAsync_PartialFailure_ShouldRetainObtainedContentAndUnobservedDebt()
    {
        var client = new Mock<IMcpHttpClient>();
        client.SetupSequence(instance => instance.CallAsync(It.IsAny<string>(), McpSpecConstants.ResourceMethods.Read,
                It.IsAny<object>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200, IsSuccess = true,
                RawJson = """{"result":{"contents":[{"uri":"ui://weather/dashboard","mimeType":"text/html;profile=mcp-app","text":"<!doctype html><html></html>"}]}}"""
            })
            .ThrowsAsync(new HttpRequestException("private-transport-marker"));

        var execution = await ExecuteAsync(client.Object, ExecutionMode.Standard, secondResource: true);

        execution.Scenario.Status.Should().Be(TestStatus.Inconclusive);
        execution.Scenario.Findings.Should().BeEmpty();
        execution.Scenario.Summary.Should().Contain("analyzed 1").And.Contain("1 read(s) lack content evidence");
        execution.Observations.Should().HaveCount(2);
        execution.Observations.Should().Contain(item => item.Metadata.ContainsKey("contentSha256"));
        execution.Coverage.Should().Contain(item => item.Reason == "transport-unavailable");
        System.Text.Json.JsonSerializer.Serialize(execution).Should().NotContain("private-transport-marker");
    }

    [Fact]
    public async Task ExecuteAsync_CancelledRead_ShouldRetainCancelledDebtWithoutFurtherCalls()
    {
        using var cancellation = new CancellationTokenSource();
        var client = new Mock<IMcpHttpClient>();
        client.Setup(instance => instance.CallAsync(It.IsAny<string>(), McpSpecConstants.ResourceMethods.Read,
                It.IsAny<object>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, object? _, AuthenticationConfig? _, CancellationToken token) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<JsonRpcResponse>(token);
            });
        var execution = await ExecuteAsync(client.Object, ExecutionMode.Standard, secondResource: true, token: cancellation.Token);
        execution.Scenario.Status.Should().Be(TestStatus.Cancelled);
        execution.Scenario.Findings.Should().BeEmpty();
        execution.Coverage.Should().OnlyContain(item => item.ObservedOutcome == ValidationOutcome.Cancelled);
        client.Verify(instance => instance.CallAsync(It.IsAny<string>(), McpSpecConstants.ResourceMethods.Read,
            It.IsAny<object>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async Task<ValidationScenarioExecutionResult> ExecuteAsync(
        IMcpHttpClient client,
        ExecutionMode mode, bool readResources = true, List<string>? selectedResources = null, bool secondResource = false,
        CancellationToken token = default)
    {
        var result = new ValidationResult
        {
            ServerConfig = new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http" },
            ToolValidation = new ToolTestResult
            {
                ToolResults =
                [
                    new IndividualToolResult
                    {
                        ToolName = "weather",
                        AppMetadata = new McpAppToolMetadata
                        {
                            IsPresent = true,
                            ResourceUri = "ui://weather/dashboard"
                        }
                    }
                ]
            }
        };
        if (secondResource)
            result.ToolValidation.ToolResults.Add(new IndividualToolResult
            {
                ToolName = "weather-other", AppMetadata = new McpAppToolMetadata { IsPresent = true, ResourceUri = "ui://weather/other" }
            });
        result.ValidationConfig.Execution = new ExecutionPolicy { Mode = mode };
        result.ValidationConfig.Validation.Categories.ResourceTesting.TestResourceReading = readResources;
        result.ValidationConfig.Validation.Categories.ResourceTesting.SpecificResources = selectedResources ?? [];
        var scenario = new McpAppsSecurityScenarioPack(client).GetScenarios()
            .Single(item => item.Descriptor.Key.Value == "apps-linked-resource-security");
        return await scenario.ExecuteAsync(new ValidationScenarioContext
        {
            ServerConfig = result.ServerConfig,
            ApplicabilityContext = new ValidationApplicabilityContext
            {
                NegotiatedProtocolVersion = "2026-07-28",
                SchemaVersion = "2026-07-28",
                Transport = "http",
                AccessMode = "public",
                AdvertisedExtensionIds = [McpExtensionCatalog.Apps.Id]
            },
            ValidationConfiguration = result.ValidationConfig,
            ValidationResult = result
        }, token);
    }
}