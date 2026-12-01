using FluentAssertions;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Http;
using Microsoft.Extensions.Logging;
using Moq;
using System.Net;
using System.Net.Http;
using System.Threading;
using ProtocolModels = ModelContextProtocol.Protocol;

namespace Mcp.Benchmark.Tests.Unit.Http;

public class McpHttpClientInitializeTests
{
    [Fact]
    public async Task ValidateInitializeAsync_DelegatesToMcpClientAndWrapsResult()
    {
        // Arrange
        const string endpoint = "http://localhost:8080/mcp";

        using var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        var loggerMock = new Mock<ILogger<McpHttpClient>>();
        var mcpClientMock = new Mock<IMcpClient>();

        var initializeResult = new ProtocolModels.InitializeResult
        {
            ProtocolVersion = "2025-03-26",
            Capabilities = default!,
            ServerInfo = default!,
            Instructions = "Welcome"
        };

        mcpClientMock
            .Setup(x => x.InitializeAsync(
                It.Is<McpServerConfig>(cfg => cfg.Endpoint == endpoint),
                null,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(initializeResult);

        var client = new McpHttpClient(httpClient, loggerMock.Object, mcpClientMock.Object);

        // Act
        var result = await client.ValidateInitializeAsync(endpoint, CancellationToken.None);

        // Assert
        result.IsSuccessful.Should().BeTrue();
        result.Payload.Should().BeSameAs(initializeResult);
        result.Transport.Should().NotBeNull();
        result.Transport!.Duration.Should().BeGreaterThan(TimeSpan.Zero);

        mcpClientMock.Verify(x => x.InitializeAsync(
            It.Is<McpServerConfig>(cfg => cfg.Endpoint == endpoint),
            null,
            null,
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CallAsync_ShouldSendStrictApplicationJsonWithoutCharset()
    {
        HttpRequestMessage? capturedRequest = null;
        using var httpClient = new HttpClient(new CapturingHandler(request =>
        {
            capturedRequest = request;
            using var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { jsonrpc = "2.0", result = new { }, id = body.RootElement.GetProperty("id") }))
            };
        }));

        var loggerMock = new Mock<ILogger<McpHttpClient>>();
        var mcpClientMock = new Mock<IMcpClient>();
        var client = new McpHttpClient(httpClient, loggerMock.Object, mcpClientMock.Object);

        var response = await client.CallAsync("https://example.test/mcp", "initialize", new { }, CancellationToken.None);

        response.IsSuccess.Should().BeTrue();
        capturedRequest.Should().NotBeNull();
        capturedRequest!.Content.Should().NotBeNull();
        capturedRequest.Content!.Headers.ContentType.Should().NotBeNull();
        capturedRequest.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        capturedRequest.Content.Headers.ContentType.CharSet.Should().BeNull();
    }

    [Fact]
    public async Task CallAsync_AfterInitializeWithSession_ShouldSendProtocolVersionAndSessionId()
    {
        var requestHeaders = new List<Dictionary<string, string>>();
        var attempt = 0;

        using var httpClient = new HttpClient(new CapturingHandler(request =>
        {
            attempt++;
            requestHeaders.Add(CaptureHeaders(request));
            using var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());

            if (attempt == 1)
            {
                var initializeResponse = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { jsonrpc = "2.0", result = new { protocolVersion = "2025-11-25", capabilities = new { } }, id = body.RootElement.GetProperty("id") }))
                };
                initializeResponse.Headers.TryAddWithoutValidation("MCP-Session-Id", "session-123");
                return initializeResponse;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { jsonrpc = "2.0", result = new { }, id = body.RootElement.GetProperty("id") }))
            };
        }));

        var loggerMock = new Mock<ILogger<McpHttpClient>>();
        var mcpClientMock = new Mock<IMcpClient>();
        var client = new McpHttpClient(httpClient, loggerMock.Object, mcpClientMock.Object);

        await client.CallAsync("https://example.test/mcp", "initialize", new { }, CancellationToken.None);
        await client.CallAsync("https://example.test/mcp", "ping", null, CancellationToken.None);

        requestHeaders.Should().HaveCount(2);
        requestHeaders[0].Should().NotContainKey("MCP-Session-Id");
        requestHeaders[1].Should().Contain("MCP-Protocol-Version", "2025-11-25");
        requestHeaders[1].Should().Contain("MCP-Session-Id", "session-123");
        requestHeaders[1]["Accept"].Should().Contain("application/json");
        requestHeaders[1]["Accept"].Should().Contain("text/event-stream");
    }

    [Fact]
    public async Task SendHttpTransportProbeAsync_WithSseResponse_ShouldParseSseEvents()
    {
        const string ssePayload = "id: event-1\n" +
                                  "event: message\n" +
                                  "data: {\"jsonrpc\":\"2.0\",\n" +
                                  "data: \"result\":{},\"id\":\"1\"}\n\n";

        using var httpClient = new HttpClient(new CapturingHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload)
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return response;
        }));

        var loggerMock = new Mock<ILogger<McpHttpClient>>();
        var mcpClientMock = new Mock<IMcpClient>();
        var client = new McpHttpClient(httpClient, loggerMock.Object, mcpClientMock.Object);

        var response = await client.SendHttpTransportProbeAsync(new HttpTransportProbeRequest
        {
            Endpoint = "https://example.test/mcp",
            Method = "GET",
            ContentType = null,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Accept"] = "text/event-stream"
            }
        }, CancellationToken.None);

        response.ContentType.Should().Be("text/event-stream");
        response.SseEvents.Should().ContainSingle();
        response.SseEvents[0].Id.Should().Be("event-1");
        response.SseEvents[0].Event.Should().Be("message");
        response.SseEvents[0].Data.Should().Be("{\"jsonrpc\":\"2.0\",\n\"result\":{},\"id\":\"1\"}");
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public async Task RawSsePreview_ShouldReadPastCommentsNotificationsAndUnrelatedIds(string newline)
    {
        var frames = new[]
        {
            ": keepalive\n\n",
            "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n",
            "data: {\"jsonrpc\":\"2.0\",\"id\":\"unrelated\",\"result\":{\"resultType\":\"invalid\"}}\n\n",
            "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":\"probe\",\ndata: \"result\":{\"resultType\":\"complete\"}}\n\n"
        }.Select(frame => frame.Replace("\n", newline, StringComparison.Ordinal)).ToArray();
        using var http = CreateStreamingHttpClient(new PreviewStream(frames, interrupt: true));
        using var client = new McpHttpClient(http, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());

        var response = await client.SendHttpTransportProbeAsync(PreviewRequest());

        response.TimedOut.Should().BeFalse();
        response.ProbeContext!.ResponseClassification.Should().Be(ProbeResponseClassification.Success);
        response.ProbeContext.RequestId.Should().Be("probe");
        response.SseEvents.Should().HaveCount(3);
        using var final = System.Text.Json.JsonDocument.Parse(response.SseEvents[^1].Data);
        final.RootElement.GetProperty("id").GetString().Should().Be("probe");
        final.RootElement.GetProperty("result").GetProperty("resultType").GetString().Should().Be("complete");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RawSsePreview_ShouldRetainCompleteEventsWithoutPromotingTruncatedResult(bool interrupt, bool limit)
    {
        const string progress = "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n";
        const string partial = "data: {\"jsonrpc\":\"2.0\",\"id\":\"probe\",\"result\":{\"resultType\":\"complete\"}}";
        using var http = CreateStreamingHttpClient(new PreviewStream([progress, partial], interrupt));
        using var client = new McpHttpClient(http, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());
        if (limit)
            client.ConfigureExecutionPolicy(new ExecutionPolicy
            {
                Mode = ExecutionMode.Standard, AllowedHosts = ["127.0.0.1"], AllowPrivateAddresses = true,
                MaxResponseBytes = System.Text.Encoding.UTF8.GetByteCount(progress + partial) - 5
            });

        var response = await client.SendHttpTransportProbeAsync(PreviewRequest());

        response.ProbeContext!.ResponseClassification.Should().Be(ProbeResponseClassification.NoResponse);
        response.SseEvents.Should().ContainSingle().Which.Data.Should().Contain("notifications/progress");
        response.Body.Should().StartWith(progress);
    }

    [Fact]
    public async Task RawSsePreview_Timeout_ShouldRetainProgressButNotClaimAResponse()
    {
        using var http = CreateStreamingHttpClient(new PreviewStream(
            ["data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n"], wait: true));
        using var client = new McpHttpClient(http, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());

        var response = await client.SendHttpTransportProbeAsync(PreviewRequest());

        response.TimedOut.Should().BeTrue();
        response.ProbeContext!.ResponseClassification.Should().Be(ProbeResponseClassification.Timeout);
        response.SseEvents.Should().ContainSingle();
    }

    [Fact]
    public async Task RawSsePreview_CallerCancellation_ShouldPropagate()
    {
        using var http = CreateStreamingHttpClient(new PreviewStream([": keepalive\n\n"], wait: true));
        using var client = new McpHttpClient(http, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var action = () => client.SendHttpTransportProbeAsync(PreviewRequest(), cancellation.Token);

        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("{ invalid json }")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":\"probe\",\"method\":\"tools/call\",\"params\":\"invalid\"}")]
    public async Task RawProbe_ExactSelection_ShouldPreservePolicyDenialWithoutDispatch(string body)
    {
        var dispatches = 0;
        using var http = new HttpClient(new CapturingHandler(_ =>
        {
            dispatches++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using var client = new McpHttpClient(http, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());
        var categories = new ValidationScenarios();
        categories.ToolTesting.SpecificTools = ["owned"];
        using var scope = ValidationInvocationScope.BeginRun(categories);

        var response = await client.SendRawJsonAsync("https://127.0.0.1/mcp", body, CancellationToken.None);

        dispatches.Should().Be(0);
        response.RawJson.Should().BeNull();
        response.ProbeContext!.ResponseClassification.Should().Be(ProbeResponseClassification.PolicyBlocked);
    }

    private static HttpTransportProbeRequest PreviewRequest() => new()
    {
        Endpoint = "https://127.0.0.1/mcp", Method = "POST",
        Body = "{\"jsonrpc\":\"2.0\",\"id\":\"probe\",\"method\":\"server/discover\"}"
    };

    private static HttpClient CreateStreamingHttpClient(Stream stream) => new(new CapturingHandler(_ =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return response;
    }));

    private sealed class PreviewStream(string[] chunks, bool interrupt = false, bool wait = false)
        : MemoryStream(System.Text.Encoding.UTF8.GetBytes(string.Concat(chunks)))
    {
        private readonly Queue<int> _remainingChunks = new(chunks.Select(System.Text.Encoding.UTF8.GetByteCount));
        private int _remaining;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining == 0 && !_remainingChunks.TryDequeue(out _remaining))
            {
                if (interrupt) throw new IOException("Owned preview interruption.");
                if (wait) await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            var read = await base.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining)], cancellationToken);
            _remaining -= read;
            return read;
        }
    }

    [Fact]
    public async Task CallAsync_ShouldNotReplayInitializeAfter503()
    {
        using var telemetry = ValidationObservability.BeginRun("retry-503", 10);
        var attempts = 0;
        using var httpClient = new HttpClient(new CapturingHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("temporarily unavailable")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"1\"}")
            };
        }));

        var loggerMock = new Mock<ILogger<McpHttpClient>>();
        var mcpClientMock = new Mock<IMcpClient>();
        var client = new McpHttpClient(httpClient, loggerMock.Object, mcpClientMock.Object);

        var response = await client.CallAsync("https://example.test/mcp", "initialize", new { }, CancellationToken.None);

        response.IsSuccess.Should().BeFalse();
        response.StatusCode.Should().Be(503);
        attempts.Should().Be(1);
        var metrics = telemetry.Complete(1000);
        metrics.RequestsStarted.Should().Be(1);
        metrics.RequestsCompleted.Should().Be(1);
        metrics.RequestsFailed.Should().Be(1);
        metrics.RetryCount.Should().Be(0);
        metrics.RetryDelayMs.Should().Be(0);
    }

    [Theory]
    [InlineData("tools/list", 0, 1)]
    [InlineData("tools/list", 2, 3)]
    [InlineData("resources/templates/list", 1, 2)]
    [InlineData("initialize", 2, 1)]
    [InlineData("resources/read", 2, 1)]
    public async Task ConfiguredDiscoveryRetries_ShouldControlAttemptsWithoutReplayingOtherMethods(string method, int retries, int expected)
    {
        var dispatches = 0;
        using var http = new HttpClient(new CapturingHandler(_ =>
        {
            dispatches++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("unavailable") };
        }));
        using var client = new McpHttpClient(http, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());
        client.ConfigureHttpDiscoveryRetries(retries, 0);
        var response = await client.CallAsync("https://example.test/mcp", method, new { uri = "test://resource" }, CancellationToken.None);
        response.StatusCode.Should().Be(503);
        dispatches.Should().Be(expected);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(11, 0)]
    [InlineData(0, -1)]
    [InlineData(0, 60001)]
    public void ConfigureDiscoveryRetries_ShouldRejectInvalidBounds(int retries, int delay)
    {
        using var http = new HttpClient(new CapturingHandler(_ => throw new InvalidOperationException("No contact expected.")));
        using var client = new McpHttpClient(http, Mock.Of<ILogger<McpHttpClient>>(), Mock.Of<IMcpClient>());
        FluentActions.Invoking(() => client.ConfigureHttpDiscoveryRetries(retries, delay))
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(1, 25, 25)]
    [InlineData(2, 25, 50)]
    [InlineData(5, 25, 200)]
    [InlineData(10, 60000, 60000)]
    public void ConfiguredBackoff_ShouldUseInitialDelayAndBoundedExponentialGrowth(int attempt, int initial, int expected)
    {
        ValidationReliability.GetRetryDelay(attempt, initialDelayMs: initial).TotalMilliseconds.Should().Be(expected);
        ValidationReliability.GetRetryDelay(attempt, new Dictionary<string, string> { ["Retry-After"] = "2" }, initial)
            .TotalSeconds.Should().Be(2);
    }

    [Fact]
    public async Task CallAsync_ShouldNotReplayInitializeAfterUncertainTimeout()
    {
        var attempts = 0;
        using var httpClient = new HttpClient(new CapturingHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new TaskCanceledException("request timed out");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":\"1\"}")
            };
        }));

        var loggerMock = new Mock<ILogger<McpHttpClient>>();
        var mcpClientMock = new Mock<IMcpClient>();
        var client = new McpHttpClient(httpClient, loggerMock.Object, mcpClientMock.Object);

        var response = await client.CallAsync("https://example.test/mcp", "initialize", new { }, CancellationToken.None);

        response.IsSuccess.Should().BeFalse();
        response.StatusCode.Should().Be(-1);
        attempts.Should().Be(1);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responseFactory;

        public CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        {
            _responseFactory = responseFactory;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responseFactory(request));
        }
    }

    private static Dictionary<string, string> CaptureHeaders(HttpRequestMessage request)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
        }

        return headers;
    }
}
