using FluentAssertions;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Infrastructure.Validators;
using Mcp.Compliance.Spec;
using Microsoft.Extensions.Logging;
using Moq;

namespace Mcp.Benchmark.Tests.Unit;

public class ResourceValidatorUnitTests
{
    [Theory]
    [InlineData(503)]
    [InlineData(-1)]
    public async Task UnavailableFirstResourcePage_ShouldRetainEnumerationDebt(int status)
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(http => http.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = false, StatusCode = status, Error = "private-unavailable-canary" });
        var validator = new ResourceValidator(Mock.Of<ILogger<ResourceValidator>>(), client.Object,
            new JsonSchemaValidator(), new EmbeddedSchemaRegistry(), Mock.Of<IContentSafetyAnalyzer>());
        var result = await validator.ValidateResourceDiscoveryAsync(new() { Endpoint = "https://owned.invalid/mcp" }, new());
        result.Status.Should().Be(TestStatus.Inconclusive);
        result.CatalogEnumeration.Should().NotBeNull();
        result.CatalogEnumeration!.IsComplete.Should().BeFalse();
        result.CatalogEnumeration.Termination.Should().Be(CatalogEnumerationTermination.TransportFailure);
        result.Issues.Should().NotContain(issue => issue.Contains("NON-COMPLIANT") || issue.Contains("private-unavailable-canary"));
    }

    [Theory]
    [InlineData(false, "auth", TestStatus.AuthRequired, CatalogEnumerationTermination.AuthenticationRequired)]
    [InlineData(true, "auth", TestStatus.AuthRequired, CatalogEnumerationTermination.AuthenticationRequired)]
    [InlineData(false, "unavailable", TestStatus.Inconclusive, CatalogEnumerationTermination.TransportFailure)]
    [InlineData(true, "unavailable", TestStatus.Inconclusive, CatalogEnumerationTermination.TransportFailure)]
    [InlineData(false, "exception", TestStatus.Inconclusive, CatalogEnumerationTermination.TransportFailure)]
    [InlineData(true, "exception", TestStatus.Inconclusive, CatalogEnumerationTermination.TransportFailure)]
    [InlineData(false, "cancel", TestStatus.Cancelled, CatalogEnumerationTermination.Cancelled)]
    [InlineData(true, "cancel", TestStatus.Cancelled, CatalogEnumerationTermination.Cancelled)]
    [InlineData(false, "empty", TestStatus.Passed, CatalogEnumerationTermination.Complete)]
    [InlineData(true, "empty", TestStatus.Passed, CatalogEnumerationTermination.Complete)]
    public async Task TemplateCatalogFailure_ShouldRetainDebtOnEveryPage(bool continuation, string variant,
        TestStatus expected, CatalogEnumerationTermination termination)
    {
        using var cancellation = new CancellationTokenSource();
        var client = new Mock<IMcpHttpClient>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                RawJson = """{"jsonrpc":"2.0","id":"list","result":{"resources":[{"name":"owned","uri":"https://example.invalid/owned"}]}}""" });
        var attempts = 0;
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/templates/list", It.IsAny<object?>(),
            It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                attempts++;
                if (continuation && attempts == 1)
                    return Task.FromResult(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                        RawJson = """{"jsonrpc":"2.0","id":"templates","result":{"resourceTemplates":[{"name":"retained","uriTemplate":"https://example.invalid/{id}"}],"nextCursor":"next"}}""" });
                if (variant == "exception") throw new InvalidOperationException("private-template-canary");
                if (variant == "cancel")
                {
                    cancellation.Cancel();
                    return Task.FromCanceled<JsonRpcResponse>(cancellation.Token);
                }
                return Task.FromResult(new JsonRpcResponse
                {
                    IsSuccess = variant == "empty", StatusCode = variant switch { "auth" => 401, "unavailable" => 503, _ => 200 },
                    RawJson = """{"jsonrpc":"2.0","id":"templates","result":{"resourceTemplates":[]}}"""
                });
            });
        var safety = new Mock<IContentSafetyAnalyzer>();
        safety.Setup(service => service.AnalyzeResource(It.IsAny<string>(), It.IsAny<string>())).Returns([]);
        var validator = new ResourceValidator(Mock.Of<ILogger<ResourceValidator>>(), client.Object,
            new JsonSchemaValidator(), new EmbeddedSchemaRegistry(), safety.Object);
        var result = await validator.ValidateResourceDiscoveryAsync(new() { Endpoint = "https://example.invalid/mcp", ProtocolVersion = "2025-11-25" },
            new() { TestResourceReading = false, TestSubscriptions = false }, cancellation.Token);

        result.Status.Should().Be(expected);
        result.ResourceResults.Should().ContainSingle(resource => resource.ResourceName == "owned" && resource.Status == TestStatus.Passed);
        result.TemplateCatalogEnumeration!.PageAttempts.Should().Be(continuation ? 2 : 1);
        result.TemplateCatalogEnumeration.Termination.Should().Be(termination);
        result.TemplateCatalogEnumeration.IsComplete.Should().Be(variant == "empty");
        result.ResourceTemplatesDiscovered.Should().Be(continuation ? 1 : 0);
        System.Text.Json.JsonSerializer.Serialize(result).Should().NotContain("private-template-canary");
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-32601,"message":"Missing"}}""", true)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-32603,"message":"Failure mentions -32601"}}""", false)]
    [InlineData("""{"error":{"code":-32601,"message":"Missing"}}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-32601}}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":999999999999999999999999,"message":"Missing"}}""", false)]
    public async Task TemplateMethodNotFound_ShouldRequireTypedErrorEnvelope(string raw, bool methodNotFound)
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 200, IsSuccess = true,
                RawJson = """{"jsonrpc":"2.0","id":1,"result":{"resources":[]}}""" });
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/templates/list", It.IsAny<object?>(),
            It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 400, RawJson = raw });
        var validator = new ResourceValidator(Mock.Of<ILogger<ResourceValidator>>(), client.Object,
            new JsonSchemaValidator(), new EmbeddedSchemaRegistry(), Mock.Of<IContentSafetyAnalyzer>());
        var result = await validator.ValidateResourceDiscoveryAsync(new() { Endpoint = "https://example.invalid/mcp", ProtocolVersion = "2025-11-25" },
            new() { TestResourceReading = false, TestSubscriptions = false });

        result.Status.Should().Be(TestStatus.Inconclusive);
        result.TemplateCatalogEnumeration!.IsComplete.Should().BeFalse();
        result.Issues.Any(issue => issue.Contains("Resource templates: MethodNotFound", StringComparison.Ordinal)).Should().Be(methodNotFound);
    }

    [Fact]
    public async Task MissingResourceMethod_ShouldRetainExplicitSelectionWithoutPassCredit()
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 200,
                RawJson = """{"jsonrpc":"2.0","id":"list","error":{"code":-32601,"message":"Method not found"}}""" });
        var validator = new ResourceValidator(Mock.Of<ILogger<ResourceValidator>>(), client.Object,
            new JsonSchemaValidator(), new EmbeddedSchemaRegistry(), Mock.Of<IContentSafetyAnalyzer>());
        var result = await validator.ValidateResourceDiscoveryAsync(new() { Endpoint = "https://example.invalid/mcp" },
            new() { SpecificResources = ["https://example.invalid/owned"] });
        result.Status.Should().Be(TestStatus.Inconclusive);
        result.Score.Should().Be(0);
        result.ResourceResults.Should().ContainSingle(resource => resource.ResourceUri == "https://example.invalid/owned" &&
            resource.Status == TestStatus.Inconclusive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceSelection_ShouldRetainCatalogButReadOnlyResolvedExactUris(bool missing)
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                RawJson = """{"result":{"resources":[{"uri":"https://example.invalid/owned","name":"owned"},{"uri":"https://example.invalid/other","name":"other"}]}}""" });
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/templates/list", It.IsAny<object?>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200, RawJson = """{"result":{"resourceTemplates":[]}}""" });
        var received = new List<string>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/read", It.IsAny<object?>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, object? parameters, AuthenticationConfig? _, CancellationToken _) =>
            {
                var uri = System.Text.Json.JsonSerializer.SerializeToElement(parameters).GetProperty("uri").GetString()!;
                received.Add(uri);
                return Task.FromResult(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                    RawJson = """{"result":{"contents":[{"uri":"https://example.invalid/owned","mimeType":"text/plain","text":"owned"}]}}""" });
            });
        var safety = new Mock<IContentSafetyAnalyzer>();
        safety.Setup(service => service.AnalyzeResource(It.IsAny<string>(), It.IsAny<string>())).Returns([]);
        var validator = new ResourceValidator(Mock.Of<ILogger<ResourceValidator>>(), client.Object,
            Mock.Of<ISchemaValidator>(), Mock.Of<ISchemaRegistry>(), safety.Object);
        var result = await validator.ValidateResourceDiscoveryAsync(new() { Endpoint = "https://example.invalid/mcp" },
            new() { SpecificResources = [missing ? "https://example.invalid/missing" : "https://example.invalid/owned"], TestSubscriptions = false });

        received.Should().Equal(missing ? [] : new[] { "https://example.invalid/owned" });
        result.DiscoveredResourceUris.Should().BeEquivalentTo("https://example.invalid/owned", "https://example.invalid/other");
        result.ResourceResults.Single(resource => resource.ResourceName == "other").Status.Should().Be(missing ? TestStatus.Inconclusive : TestStatus.Skipped);
        result.Status.Should().NotBe(TestStatus.Passed);
    }

    [Fact]
    public async Task ValidateResourceDiscoveryAsync_CancelAfterLastItem_ShouldNotStartTemplateRequest()
    {
        using var cancellation = new CancellationTokenSource();
        var client = new Mock<IMcpHttpClient>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                RawJson = "{\"result\":{\"resources\":[{\"uri\":\"https://example.invalid/retained\",\"name\":\"retained\"}]}}" });
        var safety = new Mock<IContentSafetyAnalyzer>();
        safety.Setup(service => service.AnalyzeResource(It.IsAny<string>(), It.IsAny<string>())).Returns(() =>
        {
            cancellation.Cancel();
            return new List<ContentSafetyFinding>();
        });
        var validator = new ResourceValidator(new Mock<ILogger<ResourceValidator>>().Object, client.Object,
            new Mock<ISchemaValidator>().Object, new Mock<ISchemaRegistry>().Object, safety.Object);

        var result = await validator.ValidateResourceDiscoveryAsync(new McpServerConfig { Endpoint = "https://example.invalid/mcp" },
            new ResourceTestingConfig { TestResourceReading = false, TestSubscriptions = false }, cancellation.Token);

        result.Status.Should().Be(TestStatus.Cancelled);
        result.ResourceResults.Should().ContainSingle(resource => resource.ResourceName == "retained");
        client.Verify(service => service.CallAsync(It.IsAny<string>(), "resources/templates/list", It.IsAny<object?>(),
            It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ValidateResourceDiscoveryAsync_TemplateMissingRequiredName_ShouldBeSpecificationFailure(string? name)
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200, RawJson = "{\"result\":{\"resources\":[]}}" });
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/templates/list", It.IsAny<object?>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                RawJson = "{\"result\":{\"resourceTemplates\":[{\"uriTemplate\":\"file:///{id}\"" +
                    (name is null ? "" : ",\"name\":" + System.Text.Json.JsonSerializer.Serialize(name)) + "}]}}" });
        var validator = new ResourceValidator(new Mock<ILogger<ResourceValidator>>().Object, client.Object,
            new Mock<ISchemaValidator>().Object, new Mock<ISchemaRegistry>().Object, new Mock<IContentSafetyAnalyzer>().Object);

        var result = await validator.ValidateResourceDiscoveryAsync(new McpServerConfig { Endpoint = "https://example.invalid/mcp" },
            new ResourceTestingConfig { TestResourceReading = false, TestSubscriptions = false });

        result.Status.Should().Be(name is null ? TestStatus.Failed : TestStatus.Passed);
        result.Findings.Any(finding => finding.RuleId == ValidationFindingRuleIds.ResourceTemplateRequiredNameMissing && finding.EffectiveSource == ValidationRuleSource.Spec)
            .Should().Be(name is null);
    }

    [Fact]
    public async Task ValidateResourceDiscoveryAsync_MalformedTemplate_ShouldRetainLaterTemplateFindings()
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200, RawJson = "{\"result\":{\"resources\":[]}}" });
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/templates/list", It.IsAny<object?>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                RawJson = "{\"result\":{\"resourceTemplates\":[{\"name\":\"first\",\"uriTemplate\":\"file:///first/{id}\"},null,{\"name\":\"last\"}]}}" });
        var validator = new ResourceValidator(new Mock<ILogger<ResourceValidator>>().Object, client.Object,
            new Mock<ISchemaValidator>().Object, new Mock<ISchemaRegistry>().Object, new Mock<IContentSafetyAnalyzer>().Object);

        var result = await validator.ValidateResourceDiscoveryAsync(new McpServerConfig { Endpoint = "https://example.invalid/mcp" },
            new ResourceTestingConfig { TestResourceReading = false, TestSubscriptions = false });

        result.Status.Should().Be(TestStatus.Failed);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.ResourceTemplateMissingUriTemplate && finding.Component == "last");
    }

    [Fact]
    public async Task ValidateResourceDiscoveryAsync_ShouldRetainResourcesAcrossPages()
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = false, StatusCode = 400, RawJson = "{\"error\":{\"code\":-32601}}" });
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                RawJson = "{\"result\":{\"resources\":[{\"uri\":\"https://example.invalid/first\",\"name\":\"first\"}],\"nextCursor\":\"next\"}}" });
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                RawJson = "{\"result\":{\"resources\":[{\"uri\":\"https://example.invalid/last\",\"name\":\"last\"}]}}" });
        var safety = new Mock<IContentSafetyAnalyzer>();
        safety.Setup(service => service.AnalyzeResource(It.IsAny<string>(), It.IsAny<string>())).Returns([]);
        var validator = new ResourceValidator(new Mock<ILogger<ResourceValidator>>().Object, client.Object,
            new Mock<ISchemaValidator>().Object, new Mock<ISchemaRegistry>().Object, safety.Object);

        var result = await validator.ValidateResourceDiscoveryAsync(new McpServerConfig { Endpoint = "https://example.invalid/mcp" },
            new ResourceTestingConfig { TestResourceReading = false, TestSubscriptions = false });

        result.ResourceResults.Select(resource => resource.ResourceName).Should().Equal("first", "last");
        result.CatalogEnumeration!.RawItemsObserved.Should().Be(2);
        result.CatalogEnumeration.ParsedPages.Should().Be(2);
        result.CatalogEnumeration.IsComplete.Should().BeTrue();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"uri\":42,\"name\":\"invalid\"}")]
    public async Task ValidateResourceDiscoveryAsync_MalformedMiddleItem_ShouldRetainValidNeighbors(string invalid)
    {
        var client = new Mock<IMcpHttpClient>();
        client.Setup(service => service.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = false, StatusCode = 400, RawJson = "{\"error\":{\"code\":-32601}}" });
        client.Setup(service => service.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                IsSuccess = true, StatusCode = 200,
                RawJson = "{\"result\":{\"resources\":[{\"uri\":\"https://example.invalid/first\",\"name\":\"first\"}," + invalid + ",{\"uri\":\"https://example.invalid/last\",\"name\":\"last\"}]}}"
            });
        var safety = new Mock<IContentSafetyAnalyzer>();
        safety.Setup(service => service.AnalyzeResource(It.IsAny<string>(), It.IsAny<string>()))
            .Returns([]);
        var validator = new ResourceValidator(new Mock<ILogger<ResourceValidator>>().Object, client.Object,
            new Mock<ISchemaValidator>().Object, new Mock<ISchemaRegistry>().Object, safety.Object);

        var result = await validator.ValidateResourceDiscoveryAsync(new McpServerConfig { Endpoint = "https://example.invalid/mcp" },
            new ResourceTestingConfig { TestResourceReading = false, TestSubscriptions = false });

        result.ResourceResults.Select(resource => resource.ResourceName).Should().ContainInOrder("first", "last");
        result.Status.Should().Be(TestStatus.Failed);
    }

    [Fact]
    public async Task ValidateResourceDiscoveryAsync_WhenResourcesCapabilityIsNotAdvertised_ShouldSkipResourceProbes()
    {
        var httpClient = new Mock<IMcpHttpClient>();
        var validator = new ResourceValidator(
            new Mock<ILogger<ResourceValidator>>().Object,
            httpClient.Object,
            new Mock<ISchemaValidator>().Object,
            new Mock<ISchemaRegistry>().Object,
            new Mock<IContentSafetyAnalyzer>().Object);

        var result = await validator.ValidateResourceDiscoveryAsync(
            new McpServerConfig { Endpoint = "http://localhost:8080/mcp", Transport = "http" },
            new ResourceTestingConfig
            {
                CapabilitySnapshot = new TransportResult<CapabilitySummary>
                {
                    IsSuccessful = true,
                    Payload = new CapabilitySummary
                    {
                        CapabilityDeclarationsAvailable = true,
                        AdvertisedCapabilities = Array.Empty<string>()
                    }
                }
            },
            CancellationToken.None);

        result.Status.Should().Be(TestStatus.Skipped);
        result.Score.Should().Be(100.0);
        result.Issues.Should().Contain("Resources capability was not advertised during initialize; resources/list, resources/read, templates, and subscription probes were skipped.");

        httpClient.Verify(client => client.CallAsync(
            It.IsAny<string>(),
            "resources/list",
            It.IsAny<object?>(),
            It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ValidateResourceDiscoveryAsync_WithMethodNotFound_ShouldNotInferAbsentCapability()
    {
        var httpClient = new Mock<IMcpHttpClient>();
        httpClient
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                "resources/list",
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 400,
                IsSuccess = false,
                Error = "Method not found",
                RawJson = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32601,\"message\":\"Method not found\"},\"id\":1}"
            });

        var validator = new ResourceValidator(
            new Mock<ILogger<ResourceValidator>>().Object,
            httpClient.Object,
            new JsonSchemaValidator(),
            new EmbeddedSchemaRegistry(),
            new Mock<IContentSafetyAnalyzer>().Object);

        var result = await validator.ValidateResourceDiscoveryAsync(
            new McpServerConfig { Endpoint = "stdio-server", Transport = "stdio" },
            new ResourceTestingConfig { TestResourceReading = false },
            CancellationToken.None);

        result.Status.Should().Be(TestStatus.Inconclusive);
        result.ResourcesDiscovered.Should().Be(0);
        result.Score.Should().Be(0);
        result.Issues.Should().Contain(issue => issue.Contains("without capability declarations", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateResourceDiscoveryAsync_WithSensitivePublicResource_ShouldEmitAccessControlAndContentFindings()
    {
        var httpClient = new Mock<IMcpHttpClient>();
        httpClient
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ResourcesList,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"result\":{\"resources\":[{\"uri\":\"file:///etc/ssh/private_key\",\"name\":\"private key\",\"mimeType\":\"application/octet-stream\",\"annotations\":{\"audience\":[\"assistant\"],\"priority\":0.9}}]},\"id\":1}"
            });

        httpClient
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ResourcesRead,
                It.IsAny<object?>(),
                It.IsAny<AuthenticationConfig?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"result\":{\"contents\":[{\"uri\":\"file:///etc/ssh/other_key\",\"mimeType\":\"application/octet-stream\",\"blob\":\"not-base64\",\"annotations\":{\"audience\":[\"model\"],\"priority\":1.2}}]},\"id\":2}"
            });

        var contentSafety = new Mock<IContentSafetyAnalyzer>();
        contentSafety
            .Setup(analyzer => analyzer.AnalyzeResource(It.IsAny<string?>(), It.IsAny<string>()))
            .Returns(new List<ContentSafetyFinding>());

        var validator = new ResourceValidator(
            new Mock<ILogger<ResourceValidator>>().Object,
            httpClient.Object,
            new JsonSchemaValidator(),
            new EmbeddedSchemaRegistry(),
            contentSafety.Object);

        var result = await validator.ValidateResourceDiscoveryAsync(
            new McpServerConfig
            {
                Endpoint = "https://example.test/mcp",
                Transport = "http",
                Profile = McpServerProfile.Public
            },
            new ResourceTestingConfig { TestResourceReading = true },
            CancellationToken.None);

        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.ResourceAccessControlAdvisory);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.ResourceReadContentUriMismatch);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.ResourceReadBlobInvalidBase64);
        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.ResourceAnnotationInvalid);

        var resourceResult = result.ResourceResults.Single(resource => resource.ResourceName == "private key");
        resourceResult.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.ResourceAccessControlAdvisory);
    }

    [Fact]
    public async Task ValidateResourceDiscoveryAsync_WithBroadTemplateWithoutBoundaryGuidance_ShouldEmitAiSafetyFinding()
    {
        var httpClient = new Mock<IMcpHttpClient>();
        httpClient
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ResourcesList,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"result\":{\"resources\":[]},\"id\":1}"
            });

        httpClient
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ResourcesTemplatesList,
                It.IsAny<object?>(),
                It.IsAny<AuthenticationConfig?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"result\":{\"resourceTemplates\":[{\"uriTemplate\":\"file:///{path}\",\"name\":\"Project Files\",\"description\":\"Read files by path\"}]},\"id\":2}"
            });

        var validator = new ResourceValidator(
            new Mock<ILogger<ResourceValidator>>().Object,
            httpClient.Object,
            new Mock<ISchemaValidator>().Object,
            new Mock<ISchemaRegistry>().Object,
            new Mock<IContentSafetyAnalyzer>().Object);

        var result = await validator.ValidateResourceDiscoveryAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http" },
            new ResourceTestingConfig { TestResourceReading = false },
            CancellationToken.None);

        result.Findings.Should().Contain(finding => finding.RuleId == ValidationFindingRuleIds.ResourceTemplateBoundaryGuidanceMissing);
    }

    [Fact]
    public async Task ValidateResourceDiscoveryAsync_CatalogExceedsConfiguredLimit_ShouldReturnInconclusiveTruncationEvidence()
    {
        var httpClient = new Mock<IMcpHttpClient>();
        httpClient
            .Setup(client => client.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ResourcesList,
                It.IsAny<object?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"resources\":[{\"uri\":\"file:///one\",\"name\":\"one\"},{\"uri\":\"file:///two\",\"name\":\"two\"},{\"uri\":\"file:///three\",\"name\":\"three\"}]}}"
            });
        var contentSafety = new Mock<IContentSafetyAnalyzer>();
        contentSafety
            .Setup(analyzer => analyzer.AnalyzeResource(It.IsAny<string?>(), It.IsAny<string>()))
            .Returns(new List<ContentSafetyFinding>());
        var validator = new ResourceValidator(
            Mock.Of<ILogger<ResourceValidator>>(),
            httpClient.Object,
            Mock.Of<ISchemaValidator>(),
            Mock.Of<ISchemaRegistry>(),
            contentSafety.Object);

        var result = await validator.ValidateResourceDiscoveryAsync(
            new McpServerConfig { Endpoint = "https://example.test/mcp", Transport = "http" },
            new ResourceTestingConfig
            {
                MaxResources = 2,
                TestResourceReading = false,
                TestSubscriptions = false
            },
            CancellationToken.None);

        result.ResourcesDiscovered.Should().Be(3);
        result.ResourceResults.Should().HaveCount(2);
        result.Status.Should().Be(TestStatus.Inconclusive);
        result.Findings.Should().ContainSingle(finding =>
            finding.RuleId == ValidationFindingRuleIds.ResourceCatalogTruncated &&
            finding.Metadata["observedCount"] == "3" &&
            finding.Metadata["processedLimit"] == "2");
    }
}