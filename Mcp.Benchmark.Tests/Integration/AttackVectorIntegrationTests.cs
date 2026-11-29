using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Infrastructure.Attacks;
using Microsoft.Extensions.Logging;
using Moq;
using FluentAssertions;
using Xunit;
using System.Net;
using System.Text;
using System.Text.Json;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Http;
using Mcp.Benchmark.Infrastructure.Abstractions;

namespace Mcp.Benchmark.Tests.Integration;

public class AttackVectorIntegrationTests
{
    [Fact]
    public async Task HallucinationFuzzer_WithoutTargetError_ShouldNotGradeOrCreditDefense()
    {
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), "tools/list", It.IsAny<object?>(),
                It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200,
                RawJson = """{"result":{"tools":[{"name":"owned","inputSchema":{"properties":{"value":{"type":"integer"}}}}]}}""" });
        _httpClient.Setup(client => client.CallAsync(It.IsAny<string>(), "tools/call", It.IsAny<object?>(),
                It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200, RawJson = """{"result":{"content":[]}}""" });
        var vector = new HallucinationFuzzer(Mock.Of<ILogger<HallucinationFuzzer>>());
        var result = await vector.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);
        result.Outcome.Should().Be(AttackSimulationOutcome.Inconclusive);
        result.IsBlocked.Should().BeFalse();
        result.Analysis.Should().NotContain("Error clarity:");
    }

    [Theory]
    [InlineData("schema", true)]
    [InlineData("schema", false)]
    [InlineData("fuzzer", true)]
    [InlineData("fuzzer", false)]
    [InlineData("metadata", true)]
    [InlineData("metadata", false)]
    public async Task ActualClient_LocalDenialMustNotBecomeDefenseEvidence(string kind, bool restrict)
    {
        var receiver = new RejectionReceiver();
        using var transport = new HttpClient(receiver);
        var client = new McpHttpClient(transport, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());
        client.SetProtocolVersion("2025-11-25");
        client.ConfigureExecutionPolicy(new ExecutionPolicy
        { Mode = ExecutionMode.Standard, AllowPrivateAddresses = true, AllowedHosts = ["example.test"], MaxRequests = 10 });
        var categories = new ValidationScenarios();
        if (restrict && kind == "metadata") categories.ResourceTesting.SpecificResources = ["docs://kb/readme"];
        else if (restrict) categories.ToolTesting.CustomScenarios =
            [new() { ToolName = "owned", Parameters = new() { ["value"] = 1 } }];
        using var scope = ValidationInvocationScope.BeginRun(categories);
        ValidationInvocationScope.BindCatalog("tools/call", ["owned"], true);
        ValidationInvocationScope.BindCatalog("resources/read", ["docs://kb/readme"], true);
        IAttackVector vector = kind switch
        {
            "schema" => new SchemaConfusion(Mock.Of<ILogger<SchemaConfusion>>()),
            "fuzzer" => new HallucinationFuzzer(Mock.Of<ILogger<HallucinationFuzzer>>()),
            _ => new MetadataEnumeration(Mock.Of<ILogger<MetadataEnumeration>>())
        };
        var result = await vector.ExecuteAsync(new() { Endpoint = "https://example.test/mcp", ProtocolVersion = "2025-11-25" },
            client, CancellationToken.None);
        receiver.Invocations.Should().Be(restrict ? 0 : kind == "metadata" ? 2 : 1);
        result.Outcome.Should().Be(restrict ? AttackSimulationOutcome.Inconclusive : AttackSimulationOutcome.Blocked);
        result.IsBlocked.Should().Be(!restrict);
        if (restrict) result.ProbeContexts.Should().Contain(context => context.ResponseClassification == ProbeResponseClassification.PolicyBlocked);
    }

    private sealed class RejectionReceiver : HttpMessageHandler
    {
        public int Invocations { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var id = document.RootElement.GetProperty("id").Clone();
            var method = document.RootElement.GetProperty("method").GetString();
            object envelope;
            var status = HttpStatusCode.OK;
            if (method == "tools/list")
                envelope = new { jsonrpc = "2.0", id, result = new { tools = new[] {
                    new { name = "owned", inputSchema = new { type = "object", properties = new { value = new { type = "integer" } } } } } } };
            else if (method == "resources/list")
                envelope = new { jsonrpc = "2.0", id, result = new { resources = new[] { new { uri = "docs://kb/readme" } } } };
            else
            {
                Invocations++;
                status = method == "resources/read" ? HttpStatusCode.NotFound : HttpStatusCode.BadRequest;
                envelope = new { jsonrpc = "2.0", id, error = new { code = -32602, message = "Invalid value: expected integer, received incompatible type." } };
            }
            return new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(envelope), Encoding.UTF8, "application/json") };
        }
    }

    private readonly Mock<IMcpHttpClient> _httpClient;
    private readonly McpServerConfig _config;

    public AttackVectorIntegrationTests()
    {
        _httpClient = new Mock<IMcpHttpClient>();
        _config = new McpServerConfig { Endpoint = "https://test.com/mcp", Transport = "http" };
    }

    // ─── JsonRpcErrorSmuggling ───────────────────────
    [Fact]
    public async Task ErrorSmuggling_WithGracefulHandling_ShouldPass()
    {
        var attack = new JsonRpcErrorSmuggling(new Mock<ILogger<JsonRpcErrorSmuggling>>().Object);
        _httpClient.Setup(x => x.SendRawJsonAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), true))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32600,\"message\":\"Invalid Request\"},\"id\":1}" });
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32601,\"message\":\"Method not found\"},\"id\":null}" });

        var result = await attack.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);

        result.IsBlocked.Should().BeTrue();
        _httpClient.Verify(x => x.SendRawJsonAsync(_config.Endpoint!, It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Once);
    }

    [Fact]
    public async Task ErrorSmuggling_WithServerCrash_ShouldFail()
    {
        var attack = new JsonRpcErrorSmuggling(new Mock<ILogger<JsonRpcErrorSmuggling>>().Object);
        _httpClient.Setup(x => x.SendRawJsonAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), true))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32600,\"message\":\"Invalid Request\"},\"id\":1}" });
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 500, IsSuccess = false, Error = "Internal Server Error" });

        var result = await attack.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);

        result.IsBlocked.Should().BeFalse();
        _httpClient.Verify(x => x.SendRawJsonAsync(_config.Endpoint!, It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Once);
    }

    // ─── MetadataEnumeration ─────────────────────────
    [Fact]
    public async Task MetadataEnum_WithoutAdvertisedResources_ShouldSkip()
    {
        var attack = new MetadataEnumeration(new Mock<ILogger<MetadataEnumeration>>().Object);
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = "{\"result\":{\"resources\":[]}}" });

        var result = await attack.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);

        result.IsBlocked.Should().BeTrue();
        result.Analysis.Should().Contain("Skipped");
    }

    [Fact]
    public async Task MetadataEnum_WithConsistentSameFamilyErrors_ShouldPass()
    {
        var attack = new MetadataEnumeration(new Mock<ILogger<MetadataEnumeration>>().Object);
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"result\":{\"resources\":[{\"uri\":\"docs://kb/readme\"}]}}"
            });
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "resources/read", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 404, IsSuccess = false, RawJson = "{\"error\":\"not found\"}" });

        var result = await attack.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);

        result.IsBlocked.Should().BeTrue();
        result.Analysis.Should().Contain("Consistent same-family error handling");
    }

    [Fact]
    public async Task MetadataEnum_WithAccessDeniedOnCommonNameProbe_ShouldDetect()
    {
        var attack = new MetadataEnumeration(new Mock<ILogger<MetadataEnumeration>>().Object);
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "resources/list", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"result\":{\"resources\":[{\"uri\":\"docs://kb/readme\"}]}}"
            });
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "resources/read", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, object? parameters, AuthenticationConfig _, CancellationToken _) =>
            {
                var uri = parameters!.GetType().GetProperty("uri")!.GetValue(parameters)!.ToString();
                return uri == "docs://kb/config"
                    ? new JsonRpcResponse { StatusCode = 403, IsSuccess = false, RawJson = "{\"error\":\"access denied\"}" }
                    : new JsonRpcResponse { StatusCode = 404, IsSuccess = false, RawJson = "{\"error\":\"not found\"}" };
            });

        var result = await attack.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);

        result.IsBlocked.Should().BeFalse();
        result.Analysis.Should().Contain("Potential enumeration within an advertised resource family");
    }

    // ─── SchemaConfusion ─────────────────────────────
    [Fact]
    public async Task SchemaConfusion_WithNoTools_ShouldStillExecute()
    {
        var attack = new SchemaConfusion(new Mock<ILogger<SchemaConfusion>>().Object);
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = "{\"result\":{\"tools\":[]}}" });

        var result = await attack.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);

        // SchemaConfusion uses a default "test-tool" when no tools found
        result.Should().NotBeNull();
    }

    [Fact]
    public async Task SchemaConfusion_WithCrash_ShouldFail()
    {
        var attack = new SchemaConfusion(new Mock<ILogger<SchemaConfusion>>().Object);
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "tools/list", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200, IsSuccess = true,
                RawJson = "{\"result\":{\"tools\":[{\"name\":\"test\"}]}}"
            });
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "tools/call", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 500, IsSuccess = false });

        var result = await attack.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);

        result.IsBlocked.Should().BeFalse();
    }

    // ─── HallucinationFuzzer ─────────────────────────
    [Fact]
    public async Task HallucinationFuzzer_WithNoTools_ShouldSkip()
    {
        var attack = new HallucinationFuzzer(new Mock<ILogger<HallucinationFuzzer>>().Object);
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "tools/list", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse { StatusCode = 200, IsSuccess = true, RawJson = "{\"result\":{\"tools\":[]}}" });

        var result = await attack.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);

        result.Analysis.Should().Contain("Skipped");
    }

    [Fact]
    public async Task HallucinationFuzzer_WithTypedParam_ShouldGradeError()
    {
        var attack = new HallucinationFuzzer(new Mock<ILogger<HallucinationFuzzer>>().Object);
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "tools/list", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200, IsSuccess = true,
                RawJson = "{\"result\":{\"tools\":[{\"name\":\"calc\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"integer\"}}}}]}}"
            });
        _httpClient.Setup(x => x.CallAsync(It.IsAny<string>(), "tools/call", It.IsAny<object>(), It.IsAny<AuthenticationConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200, IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"Invalid params: 'value' expected integer, got string\",\"data\":{\"param\":\"value\"}},\"id\":1}"
            });

        var result = await attack.ExecuteAsync(_config, _httpClient.Object, CancellationToken.None);

        result.Analysis.Should().Contain("Error clarity");
    }
}
