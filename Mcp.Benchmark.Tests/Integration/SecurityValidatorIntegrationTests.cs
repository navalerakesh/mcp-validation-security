using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Infrastructure.Services;
using Mcp.Benchmark.Infrastructure.Validators;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Http;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Moq;
using FluentAssertions;
using Xunit;

namespace Mcp.Benchmark.Tests.Integration;

/// <summary>
/// Integration tests for security validation functionality.
/// Tests actual security assessment methods and validation against MCP servers.
/// </summary>
public class SecurityValidatorIntegrationTests
{
    [Theory]
    [InlineData("complete", true)]
    [InlineData("missing", false)]
    [InlineData("duplicate", false)]
    [InlineData("pagination", false)]
    [InlineData("unselected", false)]
    [InlineData("explicit-input", false)]
    public async Task RestrictedSanitization_ShouldRequireBoundCatalogAndNeverCreditLocalDenial(string variant, bool admitted)
    {
        var receiver = new SelectionAuditHandler(variant);
        using var transport = new HttpClient(receiver);
        var client = new McpHttpClient(transport, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());
        client.SetProtocolVersion("2025-11-25");
        client.ConfigureExecutionPolicy(new ExecutionPolicy
        { Mode = ExecutionMode.Standard, AllowedHosts = ["example.test"], AllowPrivateAddresses = true, MaxRequests = 10 });
        var categories = new ValidationScenarios();
        if (variant == "explicit-input")
            categories.ToolTesting.CustomScenarios = [new() { ToolName = "owned", Parameters = new() { ["value"] = "approved" } }];
        else
            categories.ToolTesting.SpecificTools = variant == "missing" ? ["owned", "missing"]
                : variant == "unselected" ? ["different"] : ["owned"];
        using var scope = ValidationInvocationScope.BeginRun(categories);
        var validator = new SecurityValidator(Mock.Of<ILogger<SecurityValidator>>(), _loggerFactory.Object,
            client, new McpCompliantAuthValidator(Mock.Of<ILogger<McpCompliantAuthValidator>>(), client));
        var result = await validator.ValidateInputSanitizationAsync(new() { Endpoint = "https://example.test/mcp", ProtocolVersion = "2025-11-25" },
            [new() { Name = "bounded-input", Payload = "probe", Target = "owned" }]);

        receiver.ToolCalls.Should().Be(admitted ? 1 : 0);
        result.Status.Should().Be(admitted ? TestStatus.Passed : TestStatus.Inconclusive);
        result.InputValidationResults.Should().ContainSingle().Which.ValidationPassed.Should().Be(admitted);
        result.InputValidationResults.Single().PropertySanitized.Should().Be(admitted);
        result.InputValidationResults.Single().SecurityConcerns.Should().BeEmpty();
    }

    private sealed class SelectionAuditHandler(string variant) : HttpMessageHandler
    {
        public int ToolCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var method = document.RootElement.GetProperty("method").GetString();
            object result;
            if (method == "tools/list")
            {
                var tool = new { name = "owned", inputSchema = new { type = "object", properties = new { value = new { type = "string" } } } };
                result = new { tools = variant == "duplicate" ? new[] { tool, tool } : new[] { tool },
                    nextCursor = variant == "pagination" ? "repeat" : null };
            }
            else
            {
                ToolCalls++;
                result = new { content = new[] { new { type = "text", text = "clean" } } };
            }
            var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = document.RootElement.GetProperty("id").Clone(), result },
                new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private readonly SecurityValidator _securityValidator;
    private readonly Mock<ILogger<SecurityValidator>> _logger;
    private readonly Mock<ILoggerFactory> _loggerFactory;
    private readonly Mock<IMcpHttpClient> _httpClientMock;

    public SecurityValidatorIntegrationTests()
    {
        _logger = new Mock<ILogger<SecurityValidator>>();
        _loggerFactory = new Mock<ILoggerFactory>();
        _httpClientMock = new Mock<IMcpHttpClient>();
        
        var authLogger = new Mock<ILogger<McpCompliantAuthValidator>>();
        var authValidator = new McpCompliantAuthValidator(authLogger.Object, _httpClientMock.Object);
        
        _securityValidator = new SecurityValidator(_logger.Object, _loggerFactory.Object, _httpClientMock.Object, authValidator);
    }

    [Fact]
    public async Task PerformSecurityAssessmentAsync_WithValidConfig_ShouldReturnResults()
    {
        // Arrange
        var serverConfig = new McpServerConfig
        {
            Endpoint = "https://test-server.com/mcp",
            Transport = "http"
        };

        var securityConfig = new SecurityTestingConfig
        {
            TestInputValidation = true,
            TestInjectionAttacks = true,
            TestAuthenticationBypass = true,
            MaxTestDurationSeconds = 60
        };

        // Mock HTTP responses for security tests
                // Mock error response from server for vulnerability testing
        _httpClientMock.Setup(x => x.CallAsync(
                It.IsAny<string>(), 
                It.IsAny<string>(), 
                It.IsAny<object>(), 
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"test\"}"
            });

        // Act
        var result = await _securityValidator.PerformSecurityAssessmentAsync(
            serverConfig, securityConfig, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().BeOneOf(TestStatus.Passed, TestStatus.Failed, TestStatus.Error);
    }

    [Fact]
    public async Task PerformSecurityAssessmentAsync_WhenAuthenticationFails_ShouldFailAggregateAndCapScore()
    {
        const string metadataUrl = "https://test-server.com/.well-known/oauth-protected-resource";
        var serverConfig = new McpServerConfig
        {
            Endpoint = "https://test-server.com/mcp",
            Transport = "http",
            Profile = McpServerProfile.Authenticated
        };
        var response = new JsonRpcResponse
        {
            StatusCode = 401,
            IsSuccess = false,
            Headers = new Dictionary<string, string>
            {
                ["WWW-Authenticate"] = $"Bearer resource_metadata=\"{metadataUrl}\""
            }
        };
        _httpClientMock.Setup(client => client.CallAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<object>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);
        _httpClientMock.Setup(client => client.CallAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<object>(),
                It.IsAny<AuthenticationConfig>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);
        _httpClientMock.Setup(client => client.GetStringAsync(metadataUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                {
                  "resource": "https://test-server.com/mcp",
                  "authorization_servers": [],
                  "bearer_methods_supported": ["header"]
                }
                """);

        var result = await _securityValidator.PerformSecurityAssessmentAsync(
            serverConfig,
            new SecurityTestingConfig { TestInputValidation = false, TestInjectionAttacks = false },
            CancellationToken.None);

        result.AuthenticationTestResult!.Status.Should().Be(TestStatus.Failed);
        result.Status.Should().Be(TestStatus.Failed);
        result.SecurityScore.Should().BeLessThanOrEqualTo(result.AuthenticationTestResult.ComplianceScore);
    }

    [Fact] 
    public async Task ValidateInputSanitizationAsync_WithMaliciousPayloads_ShouldDetectVulnerabilities()
    {
        // Arrange
        var serverConfig = new McpServerConfig
        {
            Endpoint = "https://test-server.com/mcp"
        };

        var maliciousPayloads = new List<SecurityTestPayload>
        {
            new SecurityTestPayload
            {
                Name = "SQL Injection Test",
                Target = "test-method",
                Payload = "'; DROP TABLE users; --",
                ShouldReject = true
            },
            new SecurityTestPayload  
            {
                Name = "XSS Test",
                Target = "test-method",
                Payload = "<script>alert('xss')</script>",
                ShouldReject = true
            },
            new SecurityTestPayload
            {
                Name = "Command Injection Test", 
                Target = "test-method",
                Payload = "test; rm -rf /",
                ShouldReject = true
            }
        };

        _httpClientMock.Setup(x => x.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ToolsList,
                It.IsAny<object>(),
                It.IsAny<AuthenticationConfig?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"result\":{\"tools\":[{\"name\":\"search\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}}}}]}}"
            });

        // Mock HTTP responses that reflect one payload and therefore indicate a potential vulnerability.
        _httpClientMock.Setup(x => x.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ToolsCall,
                It.IsAny<object>(),
                It.IsAny<AuthenticationConfig?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"jsonrpc\":\"2.0\",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"'; DROP TABLE users; --\"}]},\"id\":\"test\"}"
            });

        // Act  
        var result = await _securityValidator.ValidateInputSanitizationAsync(
            serverConfig, maliciousPayloads, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(TestStatus.Failed);
    }

    [Fact]
    public async Task SimulateAttackVectorsAsync_WithCommonAttacks_ShouldTestResilience()
    {
        // Arrange
        var serverConfig = new McpServerConfig
        {
            Endpoint = "https://test-server.com/mcp"
        };

        var attackVectors = new List<string>
        {
            "buffer_overflow",
            "denial_of_service", 
            "authentication_bypass",
            "privilege_escalation",
            "information_disclosure"
        };

        _httpClientMock.Setup(x => x.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ToolsList,
                It.IsAny<object>(),
                It.IsAny<AuthenticationConfig?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = "{\"result\":{\"tools\":[{\"name\":\"search\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}}}}]}}"
            });

        // Mock blocked tool-call responses for each attack vector.
        _httpClientMock.Setup(x => x.CallAsync(
                It.IsAny<string>(),
                ValidationConstants.Methods.ToolsCall,
                It.IsAny<object>(),
                It.IsAny<AuthenticationConfig?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonRpcResponse
            {
                StatusCode = 403,
                IsSuccess = false,
                RawJson = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32600,\"message\":\"Invalid Request\"},\"id\":null}"
            });

        // Act
        var result = await _securityValidator.SimulateAttackVectorsAsync(
            serverConfig, attackVectors, CancellationToken.None);

        // Assert 
        result.Should().NotBeNull();
        result.Status.Should().Be(TestStatus.Passed);
        result.AttackSimulations.Should().HaveCount(attackVectors.Count);
    }

    [Fact]
    public async Task SecurityValidation_WithNetworkError_ShouldHandleGracefully()
    {
        // Arrange
        var serverConfig = new McpServerConfig
        {
            Endpoint = "https://nonexistent-server.com/mcp"
        };

        var securityConfig = new SecurityTestingConfig
        {
            TestInputValidation = true,
            MaxTestDurationSeconds = 30
        };

        // Mock network failure
        var errorResponse = new JsonRpcResponse
        {
            StatusCode = -1,
            IsSuccess = false,
            Error = "Network error: Connection refused"
        };

        _httpClientMock.Setup(x => x.CallAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<object>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(errorResponse);

        _httpClientMock.Setup(x => x.CallAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<object>(),
                It.IsAny<AuthenticationConfig>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(errorResponse);

        // Act
        var result = await _securityValidator.PerformSecurityAssessmentAsync(
            serverConfig, securityConfig, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(TestStatus.Inconclusive);
        result.Vulnerabilities.Should().BeEmpty();
    }
}
