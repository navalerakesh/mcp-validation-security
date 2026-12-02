using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.Extensions.Logging;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Exceptions;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Utilities;
using Mcp.Benchmark.Infrastructure.Services;
using Mcp.Compliance.Spec;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ValidatorJsonRpcRequest = Mcp.Benchmark.Core.Models.JsonRpcRequest;
using ValidatorJsonRpcResponse = Mcp.Benchmark.Core.Models.JsonRpcResponse;

namespace Mcp.Benchmark.Infrastructure.Http;

/// <summary>
/// Real HTTP-based MCP client for actual server validation.
/// </summary>
public class McpHttpClient : IMcpHttpClient, IDisposable
{
    private sealed class ResponseBodyLimitException(int maximumBytes)
        : IOException($"Response body exceeds configured limit of {maximumBytes} bytes.");

    private readonly HttpClient _httpClient;
    private readonly ILogger<McpHttpClient> _logger;
    private readonly IMcpClient _mcpClient;
    private readonly RunNetworkPolicyContext? _networkPolicyContext;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly object _concurrencyLock = new();
    private SemaphoreSlim? _requestSemaphore;
    private readonly List<SemaphoreSlim> _retiredSemaphores = new();
    private bool _disposed;
    private int _maxConcurrency;
    private string? _protocolVersion;
    private ModernDiscoveryEvidence? _modernDiscovery;
    private AuthenticationConfig? _defaultAuthentication;
    private OperationPolicySnapshot? _executionPolicy;
    private int _requestCount;
    private int _retryAttempts = ValidationReliability.DefaultRpcMaxAttempts - 1;
    private int _retryDelayMs = 1000;
    private string? _sessionId;
    private const int DefaultRequestTimeoutSeconds = 60;
    private const string ProtocolVersionHeaderName = McpSpecConstants.ProtocolVersionHeader;
    private const string MethodHeaderName = McpSpecConstants.MethodHeader;
    private const string SessionIdHeaderName = McpSpecConstants.SessionIdHeader;

    public bool IsExecutionPolicyConfigured => _executionPolicy != null;

    public McpHttpClient(HttpClient httpClient, ILogger<McpHttpClient> logger, IMcpClient mcpClient)
        : this(httpClient, logger, mcpClient, networkPolicyContext: null)
    {
    }

    internal McpHttpClient(
        HttpClient httpClient,
        ILogger<McpHttpClient> logger,
        IMcpClient mcpClient,
        RunNetworkPolicyContext? networkPolicyContext)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _mcpClient = mcpClient ?? throw new ArgumentNullException(nameof(mcpClient));
        _networkPolicyContext = networkPolicyContext;

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        SetConcurrencyLimit(Environment.ProcessorCount);
    }

    /// <summary>
    /// Sets the authentication configuration for subsequent requests.
    /// </summary>
    public void SetAuthentication(AuthenticationConfig? authentication)
    {
        _defaultAuthentication = CloneAuthentication(authentication);
        _httpClient.DefaultRequestHeaders.Authorization = null;
    }

    public void SetConcurrencyLimit(int maxConcurrency)
    {
        var normalized = Math.Clamp(
            maxConcurrency,
            ExecutionPolicyDefaults.MinimumPositiveValue,
            ExecutionPolicyDefaults.MaximumConcurrency);

        lock (_concurrencyLock)
        {
            if (_requestSemaphore != null && _maxConcurrency == normalized)
            {
                return;
            }

            if (_requestSemaphore != null)
            {
                _retiredSemaphores.Add(_requestSemaphore);
            }
            _requestSemaphore = new SemaphoreSlim(normalized, normalized);
            _maxConcurrency = normalized;
        }

        _logger.LogDebug("HTTP concurrency limit set to {MaxConcurrency}", normalized);
    }

    public void ConfigureHttpDiscoveryRetries(int retryAttempts, int retryDelayMs)
    {
        ValidationReliability.ValidateRetrySettings(retryAttempts, retryDelayMs);
        _retryAttempts = retryAttempts;
        _retryDelayMs = retryDelayMs;
    }

    /// <summary>
    /// Sets the MCP protocol version that should be advertised to the
    /// server for subsequent JSON-RPC requests.
    /// </summary>
    /// <param name="protocolVersion">The protocol version string to advertise, or null to clear.</param>
    public void SetProtocolVersion(string? protocolVersion)
    {
        _protocolVersion = string.IsNullOrWhiteSpace(protocolVersion)
            ? null
            : protocolVersion.Trim();
    }

    public void SetModernDiscovery(ModernDiscoveryEvidence? discovery)
    {
        _modernDiscovery = discovery;
    }

    public void ConfigureExecutionPolicy(ExecutionPolicy? executionPolicy)
    {
        _executionPolicy = executionPolicy == null ? null : OperationPolicySnapshot.From(executionPolicy);
        if (_executionPolicy != null)
        {
            _networkPolicyContext?.Configure(_executionPolicy);
        }
        Interlocked.Exchange(ref _requestCount, 0);

        if (_executionPolicy == null)
        {
            return;
        }

        SetConcurrencyLimit(Math.Max(1, _executionPolicy.MaxConcurrency));
        _httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(1, _executionPolicy.TimeoutSeconds));
    }

    /// <summary>
    /// Performs a GET request to the specified URL and returns the response body as a string.
    /// </summary>
    public async Task<string> GetStringAsync(string url, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var observed = await SendObservedAsync(request, cancellationToken).ConfigureAwait(false);
        using var response = observed.Response;
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException(
                $"OAuth metadata endpoint returned HTTP {(int)response.StatusCode}; exact HTTP 200 is required.",
                null,
                response.StatusCode);
        }

        string body;
        try { body = await ReadRawResponseContentAsync(response.Content, cancellationToken, response.IsSuccessStatusCode).ConfigureAwait(false); }
        catch (ResponseBodyLimitException exception) { throw new InvalidDataException(exception.Message); }
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var isJson = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                     mediaType?.StartsWith("application/", StringComparison.OrdinalIgnoreCase) == true &&
                     mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
        if (body.Length > 0 && !isJson)
        {
            throw new InvalidDataException("OAuth metadata endpoint must return an application/json media type.");
        }

        return body;
    }

    /// <summary>
    /// Makes an actual JSON-RPC 2.0 call to the MCP server.
    /// </summary>
    public async Task<ValidatorJsonRpcResponse> CallAsync(string endpoint, string method, object? parameters = null, CancellationToken cancellationToken = default)
    {
        return await CallAsync(endpoint, method, parameters, null, cancellationToken);
    }

    /// <summary>
    /// Makes an actual JSON-RPC 2.0 call to the MCP server with authentication configuration.
    /// </summary>
    public async Task<ValidatorJsonRpcResponse> CallAsync(string endpoint, string method, object? parameters, AuthenticationConfig? authentication, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requestId = Guid.NewGuid().ToString();
        var identity = new RpcRequestIdentity(_protocolVersion, method, requestId, authentication ?? _defaultAuthentication, _sessionId, ExtractDefaultHeaders());
        var request = new ValidatorJsonRpcRequest
        {
            JsonRpc = "2.0",
            Method = method,
            Params = ModernRequestMetadata.Enrich(parameters, identity.ProtocolVersion, _jsonOptions),
            Id = requestId
        };

        _logger.LogDebug("Making JSON-RPC call to {Endpoint}: {Method} with auth: {HasAuth}", endpoint, method, authentication != null);

        var json = JsonSerializer.Serialize(request, _jsonOptions);
        IReadOnlyDictionary<string, string> parameterHeaders = new Dictionary<string, string>();
        if (ProtocolEraVersions.IsModern(identity.ProtocolVersion) && method == ValidationConstants.Methods.ToolsCall && parameters is ToolCallParameters toolCall)
        {
            if (!new SchemaInspectionContext(toolCall.InputSchema).TryCreateParameterHeaders(toolCall.Arguments, out parameterHeaders))
                throw new ArgumentException("Tool schema cannot produce valid bounded MCP parameter headers.", nameof(parameters));
        }

        return await ExecuteWithRetryAsync(endpoint, json, identity, cancellationToken, parameterHeaders);
    }

    private static readonly HttpRequestOptionsKey<bool> CapturedHeadersKey = new("mcpval.captured-request-headers");
    private static readonly HttpRequestOptionsKey<RpcRequestIdentity> RequestIdentityKey = new("mcpval.rpc-request-identity");

    private enum RequestIntent { Rpc, RawProtocolProbe, TransportProbe, UnclassifiedPost }

    private sealed class RpcRequestIdentity
    {
        internal RpcRequestIdentity(string? protocolVersion, string? method, string? requestId, AuthenticationConfig? authentication,
            string? sessionId, IReadOnlyDictionary<string, string> defaultHeaders, RequestIntent intent = RequestIntent.Rpc)
        {
            ProtocolVersion = protocolVersion;
            Method = method;
            RequestId = requestId;
            SessionId = sessionId;
            Intent = intent;
            AuthorizationHeader = McpAuthenticationHelper.BuildAuthorizationHeaderValue(authentication);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (authentication?.CustomHeaders is not null)
                foreach (var header in authentication.CustomHeaders)
                    if (!headers.TryAdd(header.Key, header.Value))
                        throw new ArgumentException("Duplicate authentication header names are not allowed.");
            HeaderConfiguration = new AuthenticationConfig { CustomHeaders = headers };
            RoutingHeaders = defaultHeaders.Where(header => !McpAuthenticationHelper.IsRuntimeIdentityHeader(header.Key) &&
                !string.Equals(header.Key, "Accept", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);
        }

        public string? ProtocolVersion { get; }
        public string? Method { get; }
        public string? RequestId { get; }
        public RequestIntent Intent { get; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string? AuthorizationHeader { get; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string? SessionId { get; }

        [System.Text.Json.Serialization.JsonIgnore]
        public AuthenticationConfig HeaderConfiguration { get; }

        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyDictionary<string, string> RoutingHeaders { get; }
    }

    private async Task<ValidatorJsonRpcResponse> ExecuteWithRetryAsync(string endpoint, string jsonPayload,
        RpcRequestIdentity identity, CancellationToken cancellationToken, IReadOnlyDictionary<string, string> parameterHeaders)
    {
        var method = identity.Method;
        var requestId = identity.RequestId;
        var maxAttempts = ValidationReliability.CanAutomaticallyRetryRpcMethod(method)
            ? _retryAttempts + 1 : 1;
        var attempt = 0;
        double? lastAttemptElapsedMs = null;
        var authApplied = false;
        string? authScheme = null;

        var throttle = _requestSemaphore ?? throw new InvalidOperationException("HTTP concurrency limiter not initialized.");
        var acquired = false;
        try
        {
            var queueStopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await throttle.WaitAsync(cancellationToken);
            }
            catch
            {
                queueStopwatch.Stop();
                ValidationObservability.RecordQueue(queueStopwatch.Elapsed.TotalMilliseconds);
                throw;
            }
            queueStopwatch.Stop();
            ValidationObservability.RecordQueue(queueStopwatch.Elapsed.TotalMilliseconds);
            acquired = true;

            while (true)
            {
                attempt++;
                var content = CreateJsonContent(jsonPayload);

                // Create a new HttpRequestMessage to set authentication headers
                using var requestMessage = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = content
                };

                // Add Accept header (Best Practice)
                requestMessage.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                requestMessage.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

                foreach (var header in identity.RoutingHeaders)
                    requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value);
                ApplyAuthenticationCustomHeaders(requestMessage, identity.HeaderConfiguration);
                ApplyProtocolVersionHeader(requestMessage, identity.ProtocolVersion);
                ApplyMethodHeader(requestMessage, method, identity.ProtocolVersion);
                ApplyNameHeader(requestMessage, jsonPayload, method, identity.ProtocolVersion);
                foreach (var header in parameterHeaders)
                    requestMessage.Headers.TryAddWithoutValidation(header.Key, EncodeMirroredHeaderValue(header.Value));
                ApplySessionIdHeader(requestMessage, ShouldIncludeSessionHeader(method), identity.SessionId);

                if (!string.IsNullOrEmpty(identity.AuthorizationHeader))
                    McpAuthenticationHelper.ApplyAuthorizationHeader(requestMessage.Headers, identity.AuthorizationHeader);
                requestMessage.Options.Set(CapturedHeadersKey, true);
                requestMessage.Options.Set(RequestIdentityKey, identity);

                // Measure only the actual HTTP request/response cycle for
                // latency metrics. This intentionally excludes validator
                // backoff delays between retries and any external
                // scheduling overhead.
                authApplied = requestMessage.Headers.Authorization is not null;
                authScheme = requestMessage.Headers.Authorization?.Scheme;
                HttpResponseMessage httpResponse;
                try
                {
                    var observed = await SendObservedAsync(requestMessage, cancellationToken).ConfigureAwait(false);
                    httpResponse = observed.Response;
                    lastAttemptElapsedMs = observed.ElapsedMs;
                }
                catch (Exception ex) when (ValidationReliability.ShouldRetryException(ex, cancellationToken) && attempt < maxAttempts)
                {
                    var delay = ValidationReliability.GetRetryDelay(attempt, initialDelayMs: _retryDelayMs);
                    ValidationObservability.RecordRetry(delay);
                    _logger.LogWarning("Transient transport failure ({ExceptionType}). Retrying in {Delay}s (Attempt {Attempt}/{MaxAttempts})...", ex.GetType().Name, delay.TotalSeconds, attempt, maxAttempts);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }
                catch
                {
                    throw;
                }

                if (ValidationReliability.IsRetryableHttpStatusCode((int)httpResponse.StatusCode) && attempt < maxAttempts)
                {
                    var responseHeaders = httpResponse.Headers.ToDictionary(
                        header => header.Key,
                        header => string.Join(",", header.Value),
                        StringComparer.OrdinalIgnoreCase);
                    var delay = httpResponse.Headers.RetryAfter?.Delta ?? ValidationReliability.GetRetryDelay(attempt, responseHeaders, _retryDelayMs);
                    ValidationObservability.RecordRetry(delay);

                    if ((int)httpResponse.StatusCode == (int)HttpStatusCode.TooManyRequests)
                    {
                        _logger.LogWarning("Rate limited (429). Retrying in {Delay}s (Attempt {Attempt}/{MaxAttempts})...", delay.TotalSeconds, attempt, maxAttempts);
                    }
                    else
                    {
                        _logger.LogWarning("Transient HTTP {StatusCode}. Retrying in {Delay}s (Attempt {Attempt}/{MaxAttempts})...", (int)httpResponse.StatusCode, delay.TotalSeconds, attempt, maxAttempts);
                    }

                    httpResponse.Dispose();
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                using var responseToDispose = httpResponse;
                var responseJson = await ReadResponseContentAsync(httpResponse.Content, cancellationToken, httpResponse.IsSuccessStatusCode);

                _logger.LogDebug("Received response: {Status}; body length: {BodyLength}", httpResponse.StatusCode, responseJson?.Length ?? 0);

                // Capture all headers (both response headers and content headers)
                var allHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var header in httpResponse.Headers)
                {
                    allHeaders[header.Key] = string.Join(",", header.Value);
                }
                foreach (var header in httpResponse.Content.Headers)
                {
                    allHeaders[header.Key] = string.Join(",", header.Value);
                }

                string? errorMessage = null;
                var correlated = false;
                if (httpResponse.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(responseJson))
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(responseJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
                        correlated = JsonRpcResponseIdentity.Matches(parsed.RootElement, requestId);
                    }
                    catch (JsonException) { }
                }
                if (!httpResponse.IsSuccessStatusCode)
                {
                    errorMessage = $"HTTP {(int)httpResponse.StatusCode} {httpResponse.ReasonPhrase}. Body: {responseJson}";
                }
                else if (!correlated)
                    errorMessage = "HTTP response did not match the outstanding request identity.";

                if (correlated) CaptureHttpStateFromResponse(method, responseJson, allHeaders);

                var rpcResponse = new ValidatorJsonRpcResponse
                {
                    StatusCode = (int)httpResponse.StatusCode,
                    IsSuccess = httpResponse.IsSuccessStatusCode && correlated,
                    RawJson = responseJson,
                    Headers = allHeaders,
                    Error = errorMessage,
                    ElapsedMs = lastAttemptElapsedMs,
                    ProbeContext = CreateProbeContext(
                        method,
                        requestId,
                        identity.ProtocolVersion,
                        authApplied,
                        authScheme,
                        (int)httpResponse.StatusCode,
                        httpResponse.IsSuccessStatusCode && correlated,
                        errorMessage,
                        allHeaders)
                };
                ModernResultSemantics.Apply(rpcResponse, identity.ProtocolVersion, method);
                if (!correlated) rpcResponse.IsSuccess = false;
                return rpcResponse;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError("JSON-RPC transport failed with {ExceptionType}", ex.GetType().Name);
            var safeError = ex is ResponseBodyLimitException ? ex.Message : ex is TimeoutException or OperationCanceledException
                ? "HTTP JSON-RPC request timed out or was cancelled."
                : "HTTP JSON-RPC request failed; exception details are not retained.";

            return new ValidatorJsonRpcResponse
            {
                StatusCode = -1,
                IsSuccess = false,
                Error = safeError,
                RawJson = null,
                ElapsedMs = null,
                ProbeContext = CreateProbeContext(
                    method,
                    requestId,
                    identity.ProtocolVersion,
                    authApplied,
                    authScheme,
                    -1,
                    false,
                    safeError,
                    null,
                    ValidationReliability.IsPolicyBlockedException(ex) ? ProbeResponseClassification.PolicyBlocked : null)
            };
        }
        finally
        {
            if (acquired)
            {
                throttle.Release();
            }
        }
    }

    /// <summary>
    /// Tests if server returns proper JSON-RPC error codes.
    /// </summary>
    public Task<JsonRpcErrorValidationResult> ValidateErrorCodesAsync(string endpoint, CancellationToken cancellationToken = default)
        => ValidateErrorCodesAsync(endpoint, JsonRpcErrorProbeSelection.All, cancellationToken);

    public async Task<JsonRpcErrorValidationResult> ValidateErrorCodesAsync(string endpoint, JsonRpcErrorProbeSelection selection, CancellationToken cancellationToken = default)
    {
        if ((selection & ~JsonRpcErrorProbeSelection.All) != 0) throw new ArgumentOutOfRangeException(nameof(selection));
        var results = new List<JsonRpcErrorTest>();

        // Test Parse Error (-32700) - Invalid JSON
        ValidatorJsonRpcResponse? parseErrorResponse = null;
        if (selection.HasFlag(JsonRpcErrorProbeSelection.ParseError))
        {
            var headers = new Dictionary<string, string> { ["Accept"] = "application/json, text/event-stream" };
            if (ProtocolEraVersions.IsModern(_protocolVersion)) headers[McpSpecConstants.MethodHeader] = ValidationConstants.Methods.ServerDiscover;
            var probe = await SendHttpTransportProbeAsync(new HttpTransportProbeRequest
            {
                Endpoint = endpoint, Body = "{ invalid json", Headers = headers, IncludeMethodHeader = false,
                IncludeSessionIdHeader = !ProtocolEraVersions.IsModern(_protocolVersion)
            }, cancellationToken);
            parseErrorResponse = new ValidatorJsonRpcResponse
            {
                StatusCode = probe.StatusCode, IsSuccess = probe.IsSuccess, RawJson = probe.Body, Error = probe.Error,
                Headers = probe.Headers, ElapsedMs = probe.ElapsedMs, ProbeContext = probe.ProbeContext
            };
        }
        if (parseErrorResponse is not null) results.Add(new JsonRpcErrorTest
        {
            Name = "Parse Error",
            Payload = "{ invalid json",
            ExpectedErrorCode = -32700,
            ActualResponse = parseErrorResponse,
            IsValid = CheckErrorCode(parseErrorResponse, -32700)
        });

        // Test Invalid Request (-32600) - Missing jsonrpc field
        var invalidRequestResponse = selection.HasFlag(JsonRpcErrorProbeSelection.InvalidRequest) ? await SendRawJsonAsync(endpoint,
            "{\"method\":\"test\",\"id\":1,\"params\":{}}", cancellationToken) : null;
        if (invalidRequestResponse is not null) results.Add(new JsonRpcErrorTest
        {
            Name = "Invalid Request - Missing jsonrpc",
            Payload = "{\"method\":\"test\",\"id\":1,\"params\":{}}",
            ExpectedErrorCode = -32600,
            ActualResponse = invalidRequestResponse,
            IsValid = CheckErrorCode(invalidRequestResponse, -32600)
        });

        // Test Method Not Found (-32601)
        var methodNotFoundResponse = selection.HasFlag(JsonRpcErrorProbeSelection.MethodNotFound)
            ? await CallAsync(endpoint, "nonexistent_method_12345", null, cancellationToken) : null;
        if (methodNotFoundResponse is not null) results.Add(new JsonRpcErrorTest
        {
            Name = "Method Not Found",
            ExpectedErrorCode = -32601,
            ActualResponse = methodNotFoundResponse,
            IsValid = CheckErrorCode(methodNotFoundResponse, -32601)
        });

        // Test Invalid Params (-32602)
        // Sending a string as params is technically an Invalid Request (-32600) per spec because params must be Array/Object.
        // However, some servers might return -32602. We accept either for this test case to be robust.
        var invalidParamsResponse = selection.HasFlag(JsonRpcErrorProbeSelection.InvalidParams) ? await SendRawJsonAsync(
            endpoint,
            "{\"jsonrpc\":\"2.0\",\"id\":\"invalid-params\",\"method\":\"tools/call\",\"params\":\"invalid_params_string\"}",
            cancellationToken) : null;
        if (invalidParamsResponse is not null) results.Add(new JsonRpcErrorTest
        {
            Name = "Invalid Params",
            ExpectedErrorCode = -32602,
            ActualResponse = invalidParamsResponse,
            IsValid = CheckErrorCode(invalidParamsResponse, -32602) || CheckErrorCode(invalidParamsResponse, -32600)
        });

        return new JsonRpcErrorValidationResult
        {
            Tests = results,
            OverallScore = results.Count == 0 ? 0 : results.Count(r => r.IsValid) / (double)results.Count * 100,
            IsCompliant = results.Count > 0 && results.All(r => r.IsValid)
        };
    }

    public async Task<TransportResilienceProbeResult> ProbeTimeoutRecoveryAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var result = new TransportResilienceProbeResult
        {
            ProbeId = ValidationConstants.ProbeIds.TimeoutHandling,
            DisplayName = "Timeout Handling Recovery",
            ExpectedOutcome = "A validator-induced HTTP timeout should abort the request and the endpoint should still respond to a follow-up MCP probe."
        };

        using var timeoutTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutTokenSource.CancelAfter(TimeSpan.FromMilliseconds(25));

        var payload = CreateProbePayload("rpc.timeout.probe");
        result.Executed = true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var requestMessage = CreatePostRequestMessage(
                endpoint,
                new DelayedAbortJsonContent(payload, TimeSpan.FromMilliseconds(250)),
                authentication: null,
                acceptWildcard: true);

            var observed = await SendObservedAsync(requestMessage, timeoutTokenSource.Token).ConfigureAwait(false);
            using var response = observed.Response;
            sw.Stop();

            result.FailureElapsedMs = sw.Elapsed.TotalMilliseconds;
            result.FailureResponse = new ValidatorJsonRpcResponse
            {
                StatusCode = (int)response.StatusCode,
                IsSuccess = response.IsSuccessStatusCode,
                RawJson = await ReadResponseContentAsync(response.Content, cancellationToken, response.IsSuccessStatusCode),
                ElapsedMs = result.FailureElapsedMs
            };
            result.ActualOutcome = "Timeout probe completed before the induced cancellation window elapsed.";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            result.FailureObserved = true;
            result.FailureElapsedMs = sw.Elapsed.TotalMilliseconds;
            result.FailureResponse = CreateSyntheticFailureResponse("HTTP request cancelled by validator-induced timeout.", result.FailureElapsedMs);
            result.ActualOutcome = "Validator cancelled the HTTP request after the induced timeout window elapsed.";
        }
        catch (Exception ex)
        {
            sw.Stop();
            result.FailureElapsedMs = sw.Elapsed.TotalMilliseconds;
            result.ActualOutcome = $"Timeout probe failed unexpectedly: {ex.Message}";
            result.Notes.Add(ex.Message);
        }

        await PopulateRecoveryProbeAsync(endpoint, result, cancellationToken);
        return result;
    }

    public async Task<TransportResilienceProbeResult> ProbeConnectionInterruptionRecoveryAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var result = new TransportResilienceProbeResult
        {
            ProbeId = ValidationConstants.ProbeIds.ConnectionInterruption,
            DisplayName = "Connection Interruption Recovery",
            ExpectedOutcome = "A validator-induced HTTP connection interruption should be observed and the endpoint should still respond to a follow-up MCP probe."
        };

        var payload = CreateProbePayload("rpc.connection.interruption.probe");
        result.Executed = true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var requestMessage = CreatePostRequestMessage(
                endpoint,
                new InterruptingJsonContent(payload),
                authentication: null,
                acceptWildcard: true);

            var observed = await SendObservedAsync(requestMessage, cancellationToken).ConfigureAwait(false);
            using var response = observed.Response;
            sw.Stop();

            result.FailureElapsedMs = sw.Elapsed.TotalMilliseconds;
            result.FailureResponse = new ValidatorJsonRpcResponse
            {
                StatusCode = (int)response.StatusCode,
                IsSuccess = response.IsSuccessStatusCode,
                RawJson = await ReadResponseContentAsync(response.Content, cancellationToken, response.IsSuccessStatusCode),
                ElapsedMs = result.FailureElapsedMs
            };
            result.ActualOutcome = "Connection interruption probe completed without the transport being interrupted.";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException)
        {
            sw.Stop();
            result.FailureObserved = true;
            result.FailureElapsedMs = sw.Elapsed.TotalMilliseconds;
            result.FailureResponse = CreateSyntheticFailureResponse($"HTTP connection interrupted by validator: {ex.Message}", result.FailureElapsedMs);
            result.ActualOutcome = "Validator aborted the HTTP request body mid-stream to simulate a connection interruption.";
        }

        await PopulateRecoveryProbeAsync(endpoint, result, cancellationToken);
        return result;
    }

    /// <summary>
    /// Tests the MCP initialize handshake.
    /// </summary>
    public async Task<TransportResult<InitializeResult>> ValidateInitializeAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Testing MCP initialize handshake for {Endpoint}", endpoint);

        var startTime = DateTime.UtcNow;
        try
        {
            var serverConfig = BuildServerConfig(endpoint);

            try
            {
                var initializeResult = await _mcpClient
                    .InitializeAsync(serverConfig, null, _protocolVersion, cancellationToken)
                    .ConfigureAwait(false);

                return new TransportResult<InitializeResult>
                {
                    IsSuccessful = true,
                    Payload = initializeResult,
                    Transport = CreateTransportMetadata(DateTime.UtcNow - startTime)
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SDK initialize failed for {Endpoint}; falling back to raw JSON-RPC initialize", endpoint);
            }

            var initializeResponse = await CallAsync(endpoint, "initialize", new
            {
                protocolVersion = SchemaRegistryProtocolVersions.NormalizeRequestedVersion(_protocolVersion),
                capabilities = new { },
                clientInfo = new
                {
                    name = "mcp-benchmark",
                    version = "1.0.0"
                }
            }, cancellationToken).ConfigureAwait(false);

            if (!initializeResponse.IsSuccess)
            {
                return new TransportResult<InitializeResult>
                {
                    IsSuccessful = false,
                    Error = initializeResponse.Error ?? $"HTTP {initializeResponse.StatusCode}",
                    Transport = CreateTransportMetadata(
                        DateTime.UtcNow - startTime,
                        initializeResponse.StatusCode,
                        initializeResponse.Headers,
                        initializeResponse.RawJson)
                };
            }

            if (!TryParseInitializeResult(initializeResponse.RawJson, out var parsedInitializeResult))
            {
                return new TransportResult<InitializeResult>
                {
                    IsSuccessful = false,
                    Error = "Initialize response could not be parsed.",
                    Transport = CreateTransportMetadata(
                        DateTime.UtcNow - startTime,
                        initializeResponse.StatusCode,
                        initializeResponse.Headers,
                        initializeResponse.RawJson)
                };
            }

            return new TransportResult<InitializeResult>
            {
                IsSuccessful = true,
                    Payload = parsedInitializeResult,
                Transport = CreateTransportMetadata(
                    DateTime.UtcNow - startTime,
                    initializeResponse.StatusCode,
                    initializeResponse.Headers,
                    initializeResponse.RawJson)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MCP initialize handshake failed for {Endpoint}", endpoint);
            return new TransportResult<InitializeResult>
            {
                IsSuccessful = false,
                Error = ex.Message,
                Transport = CreateTransportMetadata(DateTime.UtcNow - startTime)
            };
        }
    }

    /// <summary>
    /// Validates declared capabilities match actual implementation.
    /// </summary>
    public async Task<TransportResult<CapabilitySummary>> ValidateCapabilitiesAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var startTime = DateTime.UtcNow;
        var isModern = ProtocolEraVersions.IsModern(_protocolVersion) && _modernDiscovery?.IsValid == true;
        var initializeResult = isModern
            ? new TransportResult<InitializeResult> { IsSuccessful = false, Transport = TransportMetadata.Empty }
            : await ValidateInitializeAsync(endpoint, cancellationToken).ConfigureAwait(false);
        var capabilityDeclarationsAvailable = isModern || CapabilitySnapshotUtils.HasCapabilityDeclarations(initializeResult.Payload);
        var advertisedCapabilities = isModern
            ? _modernDiscovery!.CapabilityNames
            : CapabilitySnapshotUtils.ExtractAdvertisedCapabilities(initializeResult.Payload);
        var shouldProbeTools = CapabilitySnapshotUtils.ShouldProbeCapability(
            capabilityDeclarationsAvailable,
            advertisedCapabilities,
            McpSpecConstants.Capabilities.Tools);
        var shouldProbeResources = CapabilitySnapshotUtils.ShouldProbeCapability(
            capabilityDeclarationsAvailable,
            advertisedCapabilities,
            McpSpecConstants.Capabilities.Resources);
        var shouldProbePrompts = CapabilitySnapshotUtils.ShouldProbeCapability(
            capabilityDeclarationsAvailable,
            advertisedCapabilities,
            McpSpecConstants.Capabilities.Prompts);

        IReadOnlyList<McpClientTool> discoveredTools = Array.Empty<McpClientTool>();
        var toolListingSucceeded = false;
        string? firstToolName = null;

        var serverConfig = BuildServerConfig(endpoint);

        if (shouldProbeTools && !isModern)
        {
            try
            {
                discoveredTools = await _mcpClient
                    .ListToolsAsync(serverConfig, null, _protocolVersion, cancellationToken)
                    .ConfigureAwait(false);

                toolListingSucceeded = true;
                firstToolName = discoveredTools.FirstOrDefault()?.Name;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SDK tool discovery failed for {Endpoint}; falling back to raw JSON-RPC probes", endpoint);
            }
        }

        var (toolListResponse, toolListDuration) = shouldProbeTools
            ? await ProbeJsonRpcAsync(endpoint, ValidationConstants.Methods.ToolsList, cancellationToken)
            : (null, 0);
        var (resourceListResponse, resourceListDuration) = shouldProbeResources
            ? await ProbeJsonRpcAsync(endpoint, ValidationConstants.Methods.ResourcesList, cancellationToken)
            : (null, 0);
        var (promptListResponse, promptListDuration) = shouldProbePrompts
            ? await ProbeJsonRpcAsync(endpoint, ValidationConstants.Methods.PromptsList, cancellationToken)
            : (null, 0);

        var rawDiscoveredToolCount = CountCollectionItems(toolListResponse, "tools");
        var resourceListingSucceeded = resourceListResponse?.IsSuccess == true;
        var promptListingSucceeded = promptListResponse?.IsSuccess == true;

        if (!toolListingSucceeded && toolListResponse?.IsSuccess == true)
        {
            toolListingSucceeded = true;
        }

        if (toolListingSucceeded && string.IsNullOrWhiteSpace(firstToolName) && rawDiscoveredToolCount > 0)
        {
            firstToolName = TryGetFirstToolName(toolListResponse?.RawJson);
        }

        var payload = BuildSummary();
        var capabilitySnapshotSucceeded = (initializeResult.IsSuccessful && capabilityDeclarationsAvailable) ||
            toolListingSucceeded ||
            resourceListingSucceeded ||
            promptListingSucceeded;

        return new TransportResult<CapabilitySummary>
        {
            IsSuccessful = capabilitySnapshotSucceeded,
            Error = capabilitySnapshotSucceeded ? null : toolListResponse?.Error ?? initializeResult.Error ?? "Capability discovery failed",
            Payload = payload,
            Transport = CreateTransportMetadata(
                ResolveTransportDuration(),
                toolListResponse?.StatusCode ?? initializeResult.Transport.StatusCode,
                toolListResponse?.Headers ?? initializeResult.Transport.Headers,
                toolListResponse?.RawJson ?? initializeResult.Transport.RawContent)
        };

        CapabilitySummary BuildSummary()
        {
            var discoveredToolCount = discoveredTools.Count > 0
                ? discoveredTools.Count
                : rawDiscoveredToolCount;

            return new CapabilitySummary
            {
                CapabilityDeclarationsAvailable = capabilityDeclarationsAvailable,
                AdvertisedCapabilities = advertisedCapabilities,
                Tools = discoveredTools,
                ToolListingSucceeded = toolListingSucceeded,
                ToolInvocationAttempted = false,
                ToolInvocationSucceeded = false,
                FirstToolName = firstToolName,
                DiscoveredToolsCount = discoveredToolCount,
                Score = CalculateCapabilityScore(
                    capabilityDeclarationsAvailable,
                    advertisedCapabilities,
                    toolListingSucceeded,
                    resourceListingSucceeded,
                    promptListingSucceeded),
                ToolListResponse = toolListResponse,
                ResourceListResponse = resourceListResponse,
                PromptListResponse = promptListResponse,
                ToolListDurationMs = toolListDuration,
                ResourceListDurationMs = resourceListDuration,
                PromptListDurationMs = promptListDuration,
                ResourceListingSucceeded = resourceListingSucceeded,
                PromptListingSucceeded = promptListingSucceeded,
                DiscoveredResourcesCount = CountCollectionItems(resourceListResponse, "resources"),
                DiscoveredPromptsCount = CountCollectionItems(promptListResponse, "prompts")
            };
        }

        TimeSpan ResolveTransportDuration()
        {
            if (toolListDuration > 0)
            {
                return TimeSpan.FromMilliseconds(toolListDuration);
            }

            return DateTime.UtcNow - startTime;
        }

        async Task<(ValidatorJsonRpcResponse? Response, double Duration)> ProbeJsonRpcAsync(string serverEndpoint, string method, CancellationToken token)
        {
            try
            {
                var methodStart = DateTime.UtcNow;
                var response = await CallAsync(serverEndpoint, method, null, token).ConfigureAwait(false);
                var duration = (DateTime.UtcNow - methodStart).TotalMilliseconds;
                return (response, duration);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "JSON-RPC probe {Method} failed for {Endpoint}", method, serverEndpoint);
                return (null, 0);
            }
        }
    }

    private int CountCollectionItems(ValidatorJsonRpcResponse? response, string collectionPropertyName)
    {
        if (string.IsNullOrWhiteSpace(response?.RawJson))
        {
            return 0;
        }

        try
        {
            using var document = JsonDocument.Parse(response.RawJson);
            if (document.RootElement.TryGetProperty("result", out var resultElement) &&
                resultElement.TryGetProperty(collectionPropertyName, out var collectionElement) &&
                collectionElement.ValueKind == JsonValueKind.Array)
            {
                return collectionElement.GetArrayLength();
            }
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Failed to parse {Collection} collection while building capability summary", collectionPropertyName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected error parsing {Collection} collection while building capability summary", collectionPropertyName);
        }

        return 0;
    }

    private bool TryParseInitializeResult(string? rawJson, out InitializeResult? initializeResult)
    {
        initializeResult = null;

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (!document.RootElement.TryGetProperty("result", out var resultElement))
            {
                return false;
            }

            initializeResult = JsonSerializer.Deserialize<InitializeResult>(resultElement.GetRawText(), _jsonOptions);
            return initializeResult != null;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse initialize response payload");
            return false;
        }
    }

    private string? TryGetFirstToolName(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (!document.RootElement.TryGetProperty("result", out var resultElement) ||
                !resultElement.TryGetProperty("tools", out var toolsElement) ||
                toolsElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var toolElement in toolsElement.EnumerateArray())
            {
                if (toolElement.TryGetProperty("name", out var nameElement))
                {
                    var name = nameElement.GetString();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        return name;
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Failed to parse tool list response while extracting first tool name");
        }

        return null;
    }

    public async Task<ValidatorJsonRpcResponse> SendRawJsonAsync(string endpoint, string rawJson, CancellationToken cancellationToken, bool setContentType = true)
    {
        var (method, requestId) = TryReadProbeIdentity(rawJson);
        RpcRequestIdentity? identity = null;
        var authApplied = false;
        string? authScheme = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            identity = new RpcRequestIdentity(_protocolVersion, method, requestId, _defaultAuthentication, _sessionId, ExtractDefaultHeaders(), RequestIntent.RawProtocolProbe);
            HttpContent content;
            if (setContentType)
            {
                content = CreateJsonContent(rawJson);
            }
            else
            {
                content = new StringContent(rawJson, Encoding.UTF8);
                content.Headers.ContentType = null; // Remove Content-Type header
            }

            using var requestMessage = CreatePostRequestMessage(
                endpoint,
                content,
                authentication: null,
                acceptWildcard: true,
                includeSessionId: ShouldIncludeSessionHeader(method),
                identity: identity);

            authApplied = requestMessage.Headers.Authorization is not null;
            authScheme = requestMessage.Headers.Authorization?.Scheme;
            var observed = await SendObservedAsync(requestMessage, cancellationToken).ConfigureAwait(false);
            using var httpResponse = observed.Response;
            var responseJson = await ReadResponseContentAsync(httpResponse.Content, cancellationToken, httpResponse.IsSuccessStatusCode);
            var headers = BuildHeaderDictionary(httpResponse);

            CaptureHttpStateFromResponse(method, responseJson, headers);

            return new ValidatorJsonRpcResponse
            {
                StatusCode = (int)httpResponse.StatusCode,
                IsSuccess = httpResponse.IsSuccessStatusCode,
                RawJson = responseJson,
                Headers = headers,
                ProbeContext = CreateProbeContext(
                    method,
                    requestId,
                    identity.ProtocolVersion,
                    authApplied: authApplied,
                    authScheme: authScheme,
                    statusCode: (int)httpResponse.StatusCode,
                    isSuccess: httpResponse.IsSuccessStatusCode,
                    error: httpResponse.IsSuccessStatusCode ? null : $"HTTP {(int)httpResponse.StatusCode} {httpResponse.ReasonPhrase}",
                    headers: headers)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ValidatorJsonRpcResponse
            {
                StatusCode = -1,
                IsSuccess = false,
                Error = ex.Message,
                RawJson = null,
                ProbeContext = CreateProbeContext(
                    method,
                    requestId,
                    identity?.ProtocolVersion,
                    authApplied: authApplied,
                    authScheme: authScheme,
                    statusCode: -1,
                    isSuccess: false,
                    error: ex.Message,
                    headers: null,
                    classificationOverride: ValidationReliability.IsPolicyBlockedException(ex) ? ProbeResponseClassification.PolicyBlocked : null)
            };
        }
    }

    /// <summary>
    /// Sends a raw HTTP request to the specified endpoint.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(string endpoint, HttpContent content, CancellationToken cancellationToken = default)
    {
        using var requestMessage = CreatePostRequestMessage(endpoint, content, authentication: null);
        return (await SendObservedAsync(requestMessage, cancellationToken).ConfigureAwait(false)).Response;
    }

    public async Task<HttpTransportProbeResponse> SendHttpTransportProbeAsync(HttpTransportProbeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var requestHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        RpcRequestIdentity? identity = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (rpcMethod, rpcRequestId) = request.Body is null ? (null, null) : TryReadProbeIdentity(request.Body);
            identity = new RpcRequestIdentity(_protocolVersion, rpcMethod, rpcRequestId,
                request.Authentication ?? (request.IncludeDefaultAuthentication ? _defaultAuthentication : null), _sessionId, ExtractDefaultHeaders(), RequestIntent.TransportProbe);
            using var requestMessage = new HttpRequestMessage(new HttpMethod(request.Method), request.Endpoint);

            if (request.Body is not null)
            {
                requestMessage.Content = CreateProbeContent(request.Body, request.ContentType);
            }

            foreach (var header in identity.RoutingHeaders)
                requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value);
            ApplyAuthenticationCustomHeaders(requestMessage, identity.HeaderConfiguration);
            foreach (var header in request.Headers)
            {
                if (requestMessage.Headers.Any(existing => string.Equals(existing.Key, header.Key, StringComparison.OrdinalIgnoreCase)))
                    requestMessage.Headers.Remove(header.Key);
                if (!requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value) && requestMessage.Content is not null)
                {
                    requestMessage.Content.Headers.Remove(header.Key);
                    requestMessage.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            if (request.IncludeProtocolVersionHeader)
            {
                ApplyProtocolVersionHeader(requestMessage, identity.ProtocolVersion);
            }

            if (request.IncludeMethodHeader && request.Body is not null)
            {
                ApplyMethodHeader(requestMessage, identity.Method, identity.ProtocolVersion);
            }

            var expectedSessionId = ApplySessionIdHeader(requestMessage, request.IncludeSessionIdHeader, identity.SessionId);

            if (!string.IsNullOrEmpty(identity.AuthorizationHeader))
                McpAuthenticationHelper.ApplyAuthorizationHeader(requestMessage.Headers, identity.AuthorizationHeader);
            requestMessage.Options.Set(CapturedHeadersKey, true);
            requestMessage.Options.Set(RequestIdentityKey, identity);

            requestHeaders = BuildRequestHeaderDictionary(requestMessage);
            var observed = await SendObservedAsync(requestMessage, cancellationToken).ConfigureAwait(false);
            using var httpResponse = observed.Response;
            sw.Stop();

            var responseHeaders = BuildHeaderDictionary(httpResponse);
            var contentType = httpResponse.Content.Headers.ContentType?.MediaType;
            var preview = IsEventStreamContentType(contentType)
                ? await ReadRawResponsePreviewAsync(httpResponse.Content, identity.Method, identity.RequestId, cancellationToken).ConfigureAwait(false)
                : (Body: await ReadRawResponseContentAsync(httpResponse.Content, cancellationToken, httpResponse.IsSuccessStatusCode).ConfigureAwait(false), TimedOut: false, Incomplete: false);
            var body = preview.Body;
            var sseEvents = IsEventStreamContentType(contentType)
                ? SseEventStreamParser.Parse(body[..CompleteSsePrefixLength(body)]).ToList()
                : new List<SseEventRecord>();

            if (request.CaptureSessionId)
            {
                var (method, _) = TryReadProbeIdentity(request.Body ?? string.Empty);
                CaptureHttpStateFromResponse(method, body, responseHeaders);
            }

            return new HttpTransportProbeResponse
            {
                StatusCode = (int)httpResponse.StatusCode,
                IsSuccess = httpResponse.IsSuccessStatusCode,
                Body = body,
                ContentType = contentType,
                Headers = responseHeaders,
                RequestHeaders = requestHeaders,
                RequestSessionIdMatchesSession = string.IsNullOrEmpty(expectedSessionId) ? null :
                    requestMessage.Headers.TryGetValues(SessionIdHeaderName, out var sentSessionIds) &&
                    sentSessionIds.SequenceEqual(new[] { expectedSessionId }, StringComparer.Ordinal),
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                TimedOut = preview.TimedOut,
                SseEvents = sseEvents,
                ProbeContext = CreateProbeContext(
                    identity.Method,
                    identity.RequestId,
                    identity.ProtocolVersion,
                    requestMessage.Headers.Authorization is not null,
                    requestMessage.Headers.Authorization?.Scheme,
                    (int)httpResponse.StatusCode,
                    httpResponse.IsSuccessStatusCode,
                    httpResponse.IsSuccessStatusCode ? null : $"HTTP {(int)httpResponse.StatusCode} {httpResponse.ReasonPhrase}",
                    responseHeaders,
                    preview.TimedOut ? ProbeResponseClassification.Timeout :
                        preview.Incomplete ? ProbeResponseClassification.NoResponse : null)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "HTTP transport probe failed for {Endpoint}", request.Endpoint);
            return new HttpTransportProbeResponse
            {
                StatusCode = -1,
                IsSuccess = false,
                Error = ex.Message,
                RequestHeaders = requestHeaders,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                ProbeContext = CreateProbeContext(identity?.Method, identity?.RequestId, identity?.ProtocolVersion, false, null, -1, false, ex.Message, null,
                    ValidationReliability.IsPolicyBlockedException(ex) ? ProbeResponseClassification.PolicyBlocked : null)
            };
        }
    }

    public Task<StdioTransportProbeResponse> SendStdioTransportProbeAsync(StdioTransportProbeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Task.FromResult(new StdioTransportProbeResponse
        {
            ProbeId = request.ProbeId,
            Kind = request.Kind,
            StatusCode = -1,
            IsSuccess = false,
            Executed = false,
            Error = "Structured STDIO transport probes are not applicable to HTTP transports.",
            ProbeContext = CreateProbeContext(null, null, _protocolVersion, false, null, -1, false, "Structured STDIO transport probes are not applicable to HTTP transports.", null)
        });
    }

    private async Task EnforceExecutionPolicyAsync(string endpoint, CancellationToken cancellationToken)
    {
        if (_executionPolicy == null)
        {
            return;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            throw new OperationAdmissionException($"Execution policy blocked unsupported URI scheme '{uri.Scheme}'.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new OperationAdmissionException("Execution policy blocked a request URI containing user-info.");
        }

        var normalizedHost = NetworkTargetPolicy.NormalizeHost(uri.IdnHost);
        if (_executionPolicy.AllowedHosts.Count > 0 &&
            !_executionPolicy.AllowedHosts.Contains(normalizedHost, StringComparer.OrdinalIgnoreCase))
        {
            throw new OperationAdmissionException($"Execution policy blocked outbound request to host '{normalizedHost}'.");
        }

        var origin = NetworkTargetPolicy.NormalizeOrigin(uri);
        if (_executionPolicy.AllowedOrigins.Count > 0 && !_executionPolicy.AllowedOrigins.Contains(origin))
        {
            throw new OperationAdmissionException($"Execution policy blocked outbound request to origin '{origin}'.");
        }

        if (_executionPolicy.AllowPrivateAddresses)
        {
            return;
        }

        var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, cancellationToken);
        if (addresses.Length == 0)
        {
            throw new InvalidOperationException($"Execution policy blocked host '{uri.Host}' because it did not resolve to an address.");
        }

        if (addresses.Any(NetworkAddressClassifier.IsRestricted))
        {
            throw new OperationAdmissionException($"Execution policy blocked private, local, or reserved address resolution for host '{uri.Host}'.");
        }
    }

    private static ByteArrayContent CreateJsonContent(string jsonPayload)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(jsonPayload));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static HttpContent CreateProbeContent(string body, string? contentType)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        return content;
    }

    private static void ApplyAuthenticationCustomHeaders(HttpRequestMessage requestMessage, AuthenticationConfig? authentication)
    {
        McpAuthenticationHelper.ApplyCustomHeaders(requestMessage.Headers, authentication);
        requestMessage.Headers.Remove(ProtocolVersionHeaderName);
        requestMessage.Headers.Remove(MethodHeaderName);
        requestMessage.Headers.Remove(McpSpecConstants.NameHeader);
        foreach (var header in requestMessage.Headers.Where(header => header.Key.StartsWith(McpSpecConstants.ParameterHeaderPrefix, StringComparison.OrdinalIgnoreCase)).Select(header => header.Key).ToArray())
            requestMessage.Headers.Remove(header);
        requestMessage.Headers.Remove(SessionIdHeaderName);
    }

    private void ApplyProtocolVersionHeader(HttpRequestMessage requestMessage) => ApplyProtocolVersionHeader(requestMessage, _protocolVersion);

    private static void ApplyProtocolVersionHeader(HttpRequestMessage requestMessage, string? protocolVersion)
    {
        if (!string.IsNullOrEmpty(protocolVersion) && !requestMessage.Headers.Contains(ProtocolVersionHeaderName))
        {
            requestMessage.Headers.TryAddWithoutValidation(ProtocolVersionHeaderName, protocolVersion);
        }
    }

    private void ApplyMethodHeader(HttpRequestMessage requestMessage, string? method) => ApplyMethodHeader(requestMessage, method, _protocolVersion);

    private static void ApplyNameHeader(HttpRequestMessage requestMessage, string jsonPayload, string? method, string? protocolVersion)
    {
        requestMessage.Headers.Remove(McpSpecConstants.NameHeader);
        if (!ProtocolEraVersions.IsModern(protocolVersion)) return;
        var parameterName = method switch
        {
            ValidationConstants.Methods.ToolsCall or ValidationConstants.Methods.PromptsGet => "name",
            ValidationConstants.Methods.ResourcesRead => "uri",
            _ => null
        };
        if (parameterName == null) return;
        using var document = JsonDocument.Parse(jsonPayload);
        if (!document.RootElement.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty(parameterName, out var value) || value.ValueKind != JsonValueKind.String) return;
        var name = value.GetString()!;
        requestMessage.Headers.TryAddWithoutValidation(McpSpecConstants.NameHeader, EncodeMirroredHeaderValue(name));
    }

    private static string EncodeMirroredHeaderValue(string name)
    {
        var encode = name.Length != name.Trim().Length || name.Any(character => character > 0x7e || character < 0x20 && character != '\t') ||
            name.StartsWith("=?base64?", StringComparison.Ordinal) && name.EndsWith("?=", StringComparison.Ordinal);
        return encode ? "=?base64?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(name)) + "?=" : name;
    }

    private static void ApplyMethodHeader(HttpRequestMessage requestMessage, string? method, string? protocolVersion)
    {
        if (ProtocolEraVersions.IsModern(protocolVersion) &&
            !string.IsNullOrWhiteSpace(method) &&
            !requestMessage.Headers.Contains(MethodHeaderName))
        {
            requestMessage.Headers.TryAddWithoutValidation(MethodHeaderName, method);
        }
    }

    private string? ApplySessionIdHeader(HttpRequestMessage requestMessage, bool includeSessionId) =>
        ApplySessionIdHeader(requestMessage, includeSessionId, _sessionId);

    private static string? ApplySessionIdHeader(HttpRequestMessage requestMessage, bool includeSessionId, string? sessionId)
    {
        if (includeSessionId && !string.IsNullOrEmpty(sessionId) && !requestMessage.Headers.Contains(SessionIdHeaderName))
        {
            requestMessage.Headers.TryAddWithoutValidation(SessionIdHeaderName, sessionId);
        }
        return sessionId;
    }

    private static bool ShouldIncludeSessionHeader(string? method)
    {
        return !string.Equals(method, "initialize", StringComparison.Ordinal);
    }

    private void CaptureHttpStateFromResponse(string? method, string? body, IReadOnlyDictionary<string, string> headers)
    {
        if (string.Equals(method, "initialize", StringComparison.Ordinal))
        {
            if (TryReadInitializeProtocolVersion(body, out var negotiatedVersion))
            {
                SetProtocolVersion(negotiatedVersion);
            }

            if (headers.TryGetValue(SessionIdHeaderName, out var sessionId) && IsVisibleAscii(sessionId))
            {
                _sessionId = sessionId;
            }
        }
    }

    private static bool TryReadInitializeProtocolVersion(string? body, out string? protocolVersion)
    {
        protocolVersion = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("result", out var result) &&
                result.TryGetProperty("protocolVersion", out var versionElement) &&
                versionElement.ValueKind == JsonValueKind.String)
            {
                protocolVersion = versionElement.GetString();
                return !string.IsNullOrWhiteSpace(protocolVersion);
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static bool IsVisibleAscii(string value)
    {
        return value.Length > 0 && value.All(static ch => ch is >= '!' and <= '~');
    }

    private static bool IsEventStreamContentType(string? mediaType)
    {
        return string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> BuildRequestHeaderDictionary(HttpRequestMessage request)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            if (!string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(header.Key, McpSpecConstants.NameHeader, StringComparison.OrdinalIgnoreCase) &&
                !header.Key.StartsWith(McpSpecConstants.ParameterHeaderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
        }

        return new Dictionary<string, string>(new McpServerConfig { Headers = headers }.CloneWithoutSecrets().Headers,
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Tests basic connectivity to the server endpoint.
    /// </summary>
    public async Task<bool> TestConnectivityAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _httpClient.GetAsync(endpoint, cancellationToken);
            return response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed; // GET may not be allowed, but server is reachable
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Performs a health check on the MCP server.
    /// </summary>
    public async Task<ValidationResult> HealthCheckAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var result = new ValidationResult
        {
            OverallStatus = ValidationStatus.Passed,
            StartTime = DateTime.UtcNow,
            ServerConfig = new McpServerConfig { Endpoint = endpoint }
        };

        try
        {
            // Perform a detailed connectivity check
            var response = await _httpClient.GetAsync(endpoint, cancellationToken);

            if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed)
            {
                // Healthy - standard success or POST-only endpoint
                _logger.LogInformation("Health check passed: {StatusCode}", response.StatusCode);
            }
            else if (ValidationReliability.IsAuthenticationStatusCode((int)response.StatusCode))
            {
                // Healthy but protected - this confirms the server is reachable and responding
                _logger.LogInformation("Health check passed (Protected): {StatusCode}", response.StatusCode);
            }
            else if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                result.OverallStatus = ValidationStatus.Failed;
                result.CriticalErrors.Add($"Endpoint not found (HTTP 404). Please check the URL: {endpoint}");
            }
            else if (ValidationReliability.IsTransientHealthStatusCode((int)response.StatusCode))
            {
                result.OverallStatus = ValidationStatus.Failed;
                result.CriticalErrors.Add($"Health check hit a transient server constraint ({(int)response.StatusCode} {response.StatusCode}). Retry later or continue with advisory validation if appropriate.");
            }
            else
            {
                result.OverallStatus = ValidationStatus.Failed;
                result.CriticalErrors.Add($"Server returned unhealthy status: {response.StatusCode}");
            }
        }
        catch (HttpRequestException ex)
        {
            result.OverallStatus = ValidationStatus.Failed;
            result.CriticalErrors.Add($"Connection failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            result.OverallStatus = ValidationStatus.Failed;
            result.CriticalErrors.Add("Health check timed out after retry attempts");
        }
        catch (Exception ex)
        {
            result.OverallStatus = ValidationStatus.Failed;
            result.CriticalErrors.Add($"Health check error: {ex.Message}");
        }
        finally
        {
            result.EndTime = DateTime.UtcNow;
        }

        return result;
    }

    private async Task<string> ReadResponseContentAsync(HttpContent content, CancellationToken cancellationToken, bool responseWasInitiallySuccessful = true)
    {
        var rawContent = await ReadRawResponseContentAsync(content, cancellationToken, responseWasInitiallySuccessful).ConfigureAwait(false);

        if (IsEventStreamContentType(content.Headers.ContentType?.MediaType) ||
            rawContent.TrimStart().StartsWith("event:", StringComparison.OrdinalIgnoreCase))
        {
            return ParseSseResponse(rawContent);
        }

        return rawContent;
    }

    private async Task<(HttpResponseMessage Response, double ElapsedMs)> SendObservedAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (_networkPolicyContext == null)
            await GovernedRequestPolicyHandler.ValidateInvocationEnvelopeAsync(request, cancellationToken).ConfigureAwait(false);
        if (_httpClient.DefaultRequestHeaders.Any(header => McpAuthenticationHelper.IsRuntimeIdentityHeader(header.Key)))
        {
            throw new InvalidOperationException("Runtime identity headers must use the governed protocol/authentication configuration, not HttpClient defaults.");
        }
        if (request.Options.TryGetValue(CapturedHeadersKey, out var captured) && captured &&
            _httpClient.DefaultRequestHeaders.Any(header => !request.Headers.Contains(header.Key)))
            throw new InvalidOperationException("HttpClient default headers changed after logical request selection; request was not sent.");
        if (_executionPolicy is not null)
        {
            request.Options.TryGetValue(RequestIdentityKey, out var identity);
            if (_executionPolicy.Mode == ExecutionMode.Safe && identity is not null && identity.Intent != RequestIntent.Rpc ||
                (request.Method != HttpMethod.Get || _executionPolicy.Mode != ExecutionMode.Safe) && !McpOperationAdmission.IsAllowed(_executionPolicy, identity?.Method))
                throw new OperationAdmissionException("Execution policy did not admit this operation; request was not sent.");
        }
        var target = request.RequestUri ?? throw new InvalidOperationException("Outbound request has no target URI.");
        if (!target.IsAbsoluteUri)
            target = _httpClient.BaseAddress is { } baseAddress ? new Uri(baseAddress, target)
                : throw new InvalidOperationException("Outbound request requires an absolute target URI.");
        await EnforceExecutionPolicyAsync(target.AbsoluteUri, cancellationToken).ConfigureAwait(false);
        var observeLocally = _networkPolicyContext == null;
        if (observeLocally)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_executionPolicy != null)
            {
                ValidationRequestBudget.Admit(ref _requestCount, _executionPolicy.MaxRequests);
            }
            ValidationObservability.RecordRequestStarted(request.Method.Method);
        }
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            if (observeLocally)
            {
                ValidationObservability.RecordRequestCompleted(
                    request.Method.Method,
                    stopwatch.Elapsed.TotalMilliseconds,
                    response.IsSuccessStatusCode,
                    (int)response.StatusCode);
            }
            return (response, stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            if (observeLocally)
            {
                ValidationObservability.RecordRequestCompleted(
                    request.Method.Method,
                    stopwatch.Elapsed.TotalMilliseconds,
                    success: false,
                    failureKind: exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                        ? RequestFailureKind.RequestCancelled : RequestFailureKind.RequestException);
            }
            throw;
        }
    }

    private async Task<string> ReadRawResponseContentAsync(HttpContent content, CancellationToken cancellationToken, bool responseWasInitiallySuccessful = true)
    {
        try
        {
            var maxResponseBytes = _executionPolicy?.MaxResponseBytes ?? ExecutionPolicyDefaults.DefaultMaxResponseBytes;

            if (content.Headers.ContentLength > maxResponseBytes)
            {
                ValidationObservability.RecordResponseRejected(responseWasInitiallySuccessful);
                throw new ResponseBodyLimitException(maxResponseBytes);
            }

            using var stream = await content.ReadAsStreamAsync(cancellationToken);
            using var body = new MemoryStream(Math.Min(maxResponseBytes, 64 * 1024));
            var buffer = new byte[8192];
            int totalRead = 0;

            while (true)
            {
                var remaining = maxResponseBytes - totalRead;
                var read = await stream.ReadAsync(
                    buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (read > remaining)
                {
                    ValidationObservability.RecordResponseRejected(responseWasInitiallySuccessful);
                    throw new ResponseBodyLimitException(maxResponseBytes);
                }

                await body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                totalRead += read;
            }

            return Encoding.UTF8.GetString(body.GetBuffer(), 0, totalRead);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ResponseBodyLimitException ex)
        {
            _logger.LogWarning("Response body rejected by execution policy ({ExceptionType})", ex.GetType().Name);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError("Response content read failed with {ExceptionType}", ex.GetType().Name);
            return string.Empty;
        }
    }

    private async Task<(string Body, bool TimedOut, bool Incomplete)> ReadRawResponsePreviewAsync(
        HttpContent content, string? method, string? requestId, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var maxBytes = Math.Min(32 * 1024, _executionPolicy?.MaxResponseBytes ?? ExecutionPolicyDefaults.DefaultMaxResponseBytes);
        using var body = new MemoryStream();

        try
        {
            using var stream = await content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[4096];

            while (body.Length < maxBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxBytes - (int)body.Length)), timeout.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    var completedBody = GetBody();
                    return (completedBody, false, CompleteSsePrefixLength(completedBody) < completedBody.Length &&
                        !string.IsNullOrWhiteSpace(completedBody[CompleteSsePrefixLength(completedBody)..]));
                }

                body.Write(buffer, 0, read);
                var preview = GetBody();
                var events = SseEventStreamParser.Parse(preview[..CompleteSsePrefixLength(preview)]);
                if (events.Any(evt => IsPreviewComplete(evt.Data)))
                {
                    return (preview, false, false);
                }
            }

            return (GetBody(), false, true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (GetBody(), true, true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to read SSE response preview");
            return (GetBody(), false, true);
        }

        string GetBody() => Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);

        bool IsPreviewComplete(string data)
        {
            if (string.IsNullOrEmpty(data)) return false;
            if (requestId is null || method == "subscriptions/listen") return true;
            try
            {
                using var document = JsonDocument.Parse(data);
                return JsonRpcResponseIdentity.Matches(document.RootElement, requestId);
            }
            catch (JsonException) { return false; }
        }
    }

    // The shared parser also flushes at EOF; previews must only expose dispatched (blank-line terminated) events.
    private static int CompleteSsePrefixLength(string body)
    {
        var lineStart = 0;
        var completeLength = 0;
        for (var index = 0; index < body.Length; index++)
        {
            if (body[index] is not ('\r' or '\n')) continue;
            var emptyLine = index == lineStart;
            if (body[index] == '\r' && index + 1 < body.Length && body[index + 1] == '\n') index++;
            lineStart = index + 1;
            if (emptyLine) completeLength = lineStart;
        }
        return completeLength;
    }

    private string ParseSseResponse(string sseContent)
    {
        var events = SseEventStreamParser.Parse(sseContent);
        return events.LastOrDefault(static evt => !string.IsNullOrWhiteSpace(evt.Data))?.Data ?? sseContent;
    }

    private bool CheckErrorCode(ValidatorJsonRpcResponse response, int expectedCode)
    {
        // Authentication challenges can legitimately gate protocol checks.
        if (expectedCode == -32700 && (response.StatusCode == 401 || response.StatusCode == 403))
        {
            _logger.LogDebug("Parse error correctly handled with HTTP {Status} (spec-compliant)", response.StatusCode);
            return true;
        }
        if (expectedCode == -32600 && (response.StatusCode == 401 || response.StatusCode == 403))
        {
            _logger.LogDebug("Invalid request correctly handled with HTTP {Status} (spec-compliant)", response.StatusCode);
            return true;
        }
        if (expectedCode == -32601 && (response.StatusCode == 401 || response.StatusCode == 403))
        {
            _logger.LogDebug("Method not found test properly protected by authentication (spec-compliant)");
            return true;
        }
        if (expectedCode == -32602 && (response.StatusCode == 401 || response.StatusCode == 403))
        {
            _logger.LogDebug("Invalid params test properly protected by authentication (spec-compliant)");
            return true;
        }

        // Everything else must surface a structured JSON-RPC error response.
        if (string.IsNullOrEmpty(response.RawJson)) return false;

        try
        {
            // Check if the response looks like JSON (starts with { or [)
            // This prevents trying to parse HTML error pages as JSON
            var trimmed = response.RawJson.Trim();
            if (!trimmed.StartsWith("{") && !trimmed.StartsWith("["))
            {
                _logger.LogWarning("Response does not appear to be JSON; body length: {BodyLength}", trimmed.Length);
                return false;
            }

            var jsonDoc = JsonDocument.Parse(response.RawJson);
            if (jsonDoc.RootElement.ValueKind == JsonValueKind.Object &&
                jsonDoc.RootElement.TryGetProperty("error", out var errorElement) &&
                errorElement.ValueKind == JsonValueKind.Object &&
                errorElement.TryGetProperty("code", out var codeElement) &&
                codeElement.ValueKind == JsonValueKind.Number)
            {
                return codeElement.GetInt32() == expectedCode;
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse JSON response; server may be returning a non-JSON error body of length {BodyLength}",
                response.RawJson?.Length ?? 0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error parsing error code from response");
        }

        return false;
    }

    private static double CalculateCapabilityScore(
        bool capabilityDeclarationsAvailable,
        IReadOnlyCollection<string> advertisedCapabilities,
        bool toolListingSucceeded,
        bool resourceListingSucceeded,
        bool promptListingSucceeded)
    {
        var passed = 0;
        var totalChecks = 0;

        if (CapabilitySnapshotUtils.ShouldProbeCapability(capabilityDeclarationsAvailable, advertisedCapabilities, McpSpecConstants.Capabilities.Tools))
        {
            totalChecks++;
            if (toolListingSucceeded)
            {
                passed++;
            }

        }

        if (CapabilitySnapshotUtils.ShouldProbeCapability(capabilityDeclarationsAvailable, advertisedCapabilities, McpSpecConstants.Capabilities.Resources))
        {
            totalChecks++;
            if (resourceListingSucceeded)
            {
                passed++;
            }
        }

        if (CapabilitySnapshotUtils.ShouldProbeCapability(capabilityDeclarationsAvailable, advertisedCapabilities, McpSpecConstants.Capabilities.Prompts))
        {
            totalChecks++;
            if (promptListingSucceeded)
            {
                passed++;
            }
        }

        if (totalChecks == 0)
        {
            return 100.0;
        }

        return passed / (double)totalChecks * 100;
    }

    private static bool IsAcceptableToolError(McpException ex)
    {
        var message = ex?.Message ?? string.Empty;
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.IndexOf("invalid", StringComparison.OrdinalIgnoreCase) >= 0 ||
               message.Contains("400", StringComparison.OrdinalIgnoreCase);
    }

    private static TransportMetadata CreateTransportMetadata(
        TimeSpan duration,
        int? statusCode = null,
        IReadOnlyDictionary<string, string>? headers = null,
        string? rawContent = null)
    {
        return new TransportMetadata
        {
            Duration = duration,
            StatusCode = statusCode,
            Headers = headers ?? TransportMetadata.Empty.Headers,
            RawContent = rawContent
        };
    }

    private McpServerConfig BuildServerConfig(string endpoint)
    {
        return new McpServerConfig
        {
            Endpoint = endpoint,
            ProtocolVersion = _protocolVersion,
            Authentication = CloneAuthentication(_defaultAuthentication),
            TimeoutMs = GetTimeoutMilliseconds(),
            Headers = ExtractDefaultHeaders()
        };
    }

    private int GetTimeoutMilliseconds()
    {
        if (_httpClient.Timeout == Timeout.InfiniteTimeSpan)
        {
            return 30000;
        }

        if (_httpClient.Timeout <= TimeSpan.Zero)
        {
            return 30000;
        }

        return (int)_httpClient.Timeout.TotalMilliseconds;
    }

    private Dictionary<string, string> ExtractDefaultHeaders()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in _httpClient.DefaultRequestHeaders)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        return headers;
    }

    private static AuthenticationConfig? CloneAuthentication(AuthenticationConfig? authentication)
    {
        if (authentication == null)
        {
            return null;
        }

        return new AuthenticationConfig
        {
            Type = authentication.Type,
            Required = authentication.Required,
            Token = authentication.Token,
            TokenRef = authentication.TokenRef?.Clone(),
            Username = authentication.Username,
            Password = authentication.Password,
            ClientId = authentication.ClientId,
            TenantId = authentication.TenantId,
            Scopes = authentication.Scopes?.ToArray(),
            Authority = authentication.Authority,
            CustomHeaders = new Dictionary<string, string>(authentication.CustomHeaders ?? new Dictionary<string, string>()),
            AllowInteractive = authentication.AllowInteractive
        };
    }

    public void Dispose()
    {
        lock (_concurrencyLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _requestSemaphore?.Dispose();
            _requestSemaphore = null;
            foreach (var semaphore in _retiredSemaphores)
            {
                semaphore.Dispose();
            }
            _retiredSemaphores.Clear();
        }

        GC.SuppressFinalize(this);
    }

    private async Task PopulateRecoveryProbeAsync(string endpoint, TransportResilienceProbeResult result, CancellationToken cancellationToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var recoveryResponse = await CallAsync(endpoint, "rpc.recovery.probe", null, cancellationToken).ConfigureAwait(false);
        sw.Stop();

        result.RecoveryElapsedMs = sw.Elapsed.TotalMilliseconds;
        result.RecoveryResponse = recoveryResponse;
        result.GracefulRecovery = IsResponsiveRecoveryResponse(recoveryResponse);

        if (!result.GracefulRecovery)
        {
            result.Notes.Add("Follow-up recovery probe did not receive a usable MCP response.");
        }
    }

    private bool IsResponsiveRecoveryResponse(ValidatorJsonRpcResponse response)
    {
        if (response.StatusCode <= 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(response.RawJson))
        {
            return true;
        }

        return response.IsSuccess || ValidationReliability.IsAuthenticationStatusCode(response.StatusCode);
    }

    private HttpRequestMessage CreatePostRequestMessage(
        string endpoint,
        HttpContent content,
        AuthenticationConfig? authentication,
        bool acceptWildcard = false,
        bool includeSessionId = true,
        RpcRequestIdentity? identity = null)
    {
        HttpRequestMessage? requestMessage = null;
        try
        {
            identity ??= new RpcRequestIdentity(_protocolVersion, null, null, authentication ?? _defaultAuthentication, _sessionId, ExtractDefaultHeaders(), RequestIntent.UnclassifiedPost);
            requestMessage = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
            if (acceptWildcard)
            {
                requestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            }
            else
            {
                requestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                requestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            }

            foreach (var header in identity.RoutingHeaders)
                requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value);
            ApplyAuthenticationCustomHeaders(requestMessage, identity.HeaderConfiguration);
            ApplyProtocolVersionHeader(requestMessage, identity.ProtocolVersion);
            ApplyMethodHeader(requestMessage, identity.Method, identity.ProtocolVersion);
            ApplySessionIdHeader(requestMessage, includeSessionId, identity.SessionId);
            if (!string.IsNullOrEmpty(identity.AuthorizationHeader))
                McpAuthenticationHelper.ApplyAuthorizationHeader(requestMessage.Headers, identity.AuthorizationHeader);
            requestMessage.Options.Set(CapturedHeadersKey, true);
            requestMessage.Options.Set(RequestIdentityKey, identity);
            return requestMessage;
        }
        catch
        {
            if (requestMessage is null) content.Dispose();
            else requestMessage.Dispose();
            throw;
        }
    }

    private string CreateProbePayload(string method)
    {
        return JsonSerializer.Serialize(new ValidatorJsonRpcRequest
        {
            JsonRpc = "2.0",
            Method = method,
            Id = Guid.NewGuid().ToString()
        }, _jsonOptions);
    }

    private static ValidatorJsonRpcResponse CreateSyntheticFailureResponse(string error, double elapsedMs)
    {
        return new ValidatorJsonRpcResponse
        {
            StatusCode = -1,
            IsSuccess = false,
            Error = error,
            ElapsedMs = elapsedMs,
            ProbeContext = CreateProbeContext(null, null, null, false, null, -1, false, error, null)
        };
    }

    private static Dictionary<string, string> BuildHeaderDictionary(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        foreach (var header in response.Content.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        return headers;
    }

    private static (string? Method, string? RequestId) TryReadProbeIdentity(string rawJson)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            var root = document.RootElement;
            var method = root.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String
                ? methodElement.GetString()
                : null;
            var requestId = root.TryGetProperty("id", out var idElement)
                ? idElement.ValueKind switch
                {
                    JsonValueKind.String => idElement.GetString(),
                    JsonValueKind.Number => idElement.GetRawText(),
                    _ => null
                }
                : null;
            return (method, requestId);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static ProbeContext CreateProbeContext(
        string? method,
        string? requestId,
        string? protocolVersion,
        bool authApplied,
        string? authScheme,
        int statusCode,
        bool isSuccess,
        string? error,
        IReadOnlyDictionary<string, string>? headers,
        ProbeResponseClassification? classificationOverride = null)
    {
        var responseClassification = classificationOverride ?? ClassifyResponse(statusCode, isSuccess, error, headers);
        var authStatus = ClassifyAuthStatus(responseClassification, authApplied);
        var normalizedRequestId = string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId;

        return new ProbeContext
        {
            ProbeId = string.IsNullOrWhiteSpace(method) ? normalizedRequestId! : $"{method}:{normalizedRequestId}",
            RequestId = normalizedRequestId,
            Method = method,
            Transport = "http",
            ProtocolVersion = protocolVersion,
            AuthApplied = authApplied,
            AuthScheme = authScheme,
            AuthStatus = authStatus,
            ResponseClassification = responseClassification,
            Confidence = ClassifyConfidence(responseClassification),
            StatusCode = statusCode > 0 ? statusCode : null,
            Reason = error
        };
    }

    private static ProbeResponseClassification ClassifyResponse(int statusCode, bool isSuccess, string? error, IReadOnlyDictionary<string, string>? headers)
    {
        if (statusCode == (int)HttpStatusCode.Unauthorized)
        {
            return HasHeader(headers, "WWW-Authenticate")
                ? ProbeResponseClassification.AuthenticationChallenge
                : ProbeResponseClassification.AuthorizationFailure;
        }

        if (statusCode == (int)HttpStatusCode.Forbidden)
        {
            return ProbeResponseClassification.AuthorizationFailure;
        }

        if (statusCode == (int)HttpStatusCode.RequestTimeout || error?.Contains("timeout", StringComparison.OrdinalIgnoreCase) == true)
        {
            return ProbeResponseClassification.Timeout;
        }

        if (statusCode < 0)
        {
            return ProbeResponseClassification.TransportFailure;
        }

        if (ValidationReliability.IsRetryableHttpStatusCode(statusCode))
        {
            return ProbeResponseClassification.TransientFailure;
        }

        if (isSuccess)
        {
            return ProbeResponseClassification.Success;
        }

        return ProbeResponseClassification.ProtocolError;
    }

    private static ProbeAuthStatus ClassifyAuthStatus(ProbeResponseClassification responseClassification, bool authApplied)
    {
        return responseClassification switch
        {
            ProbeResponseClassification.AuthenticationChallenge => authApplied ? ProbeAuthStatus.InvalidOrExpired : ProbeAuthStatus.AuthRequired,
            ProbeResponseClassification.AuthorizationFailure => authApplied ? ProbeAuthStatus.InvalidOrExpired : ProbeAuthStatus.AuthRequired,
            ProbeResponseClassification.Success => authApplied ? ProbeAuthStatus.Applied : ProbeAuthStatus.NotRequired,
            _ => authApplied ? ProbeAuthStatus.Applied : ProbeAuthStatus.NotApplied
        };
    }

    private static EvidenceConfidenceLevel ClassifyConfidence(ProbeResponseClassification responseClassification)
    {
        return responseClassification switch
        {
            ProbeResponseClassification.Success or
                ProbeResponseClassification.AuthenticationChallenge or
                ProbeResponseClassification.AuthorizationFailure or
                ProbeResponseClassification.ProtocolError => EvidenceConfidenceLevel.High,
            ProbeResponseClassification.TransientFailure or
                ProbeResponseClassification.Timeout or
                ProbeResponseClassification.TransportFailure => EvidenceConfidenceLevel.Low,
            _ => EvidenceConfidenceLevel.None
        };
    }

    private static bool HasHeader(IReadOnlyDictionary<string, string>? headers, string headerName)
    {
        return headers?.ContainsKey(headerName) == true;
    }

    private sealed class DelayedAbortJsonContent : HttpContent
    {
        private readonly byte[] _firstChunk;
        private readonly byte[] _secondChunk;
        private readonly TimeSpan _delay;

        public DelayedAbortJsonContent(string payload, TimeSpan delay)
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            var splitIndex = Math.Max(1, bytes.Length / 2);
            _firstChunk = bytes[..splitIndex];
            _secondChunk = bytes[splitIndex..];
            _delay = delay;
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _firstChunk.Length + _secondChunk.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return SerializeToStreamCoreAsync(stream, CancellationToken.None);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            return SerializeToStreamCoreAsync(stream, cancellationToken);
        }

        private async Task SerializeToStreamCoreAsync(Stream stream, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(_firstChunk, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            await Task.Delay(_delay, cancellationToken);
            await stream.WriteAsync(_secondChunk, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
    }

    private sealed class InterruptingJsonContent : HttpContent
    {
        private readonly byte[] _firstChunk;

        public InterruptingJsonContent(string payload)
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            var splitIndex = Math.Max(1, bytes.Length / 2);
            _firstChunk = bytes[..splitIndex];
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return SerializeToStreamCoreAsync(stream, CancellationToken.None);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            return SerializeToStreamCoreAsync(stream, cancellationToken);
        }

        private async Task SerializeToStreamCoreAsync(Stream stream, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(_firstChunk, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            throw new IOException("Synthetic connection interruption injected by validator.");
        }
    }
}
