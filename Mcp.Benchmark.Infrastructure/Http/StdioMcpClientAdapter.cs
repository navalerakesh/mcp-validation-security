using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Exceptions;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Utilities;
using Mcp.Compliance.Spec;
using ModelContextProtocol.Protocol;
using ValidatorJsonRpcRequest = Mcp.Benchmark.Core.Models.JsonRpcRequest;
using ValidatorJsonRpcResponse = Mcp.Benchmark.Core.Models.JsonRpcResponse;

namespace Mcp.Benchmark.Infrastructure.Http;

/// <summary>
/// MCP client adapter for STDIO transport. Spawns the MCP server as a child process
/// and communicates via stdin/stdout using JSON-RPC 2.0 newline-delimited messages.
/// Implements IMcpHttpClient so all validators can run transparently against local servers.
/// </summary>
public class StdioMcpClientAdapter : IMcpHttpClient, IDisposable, IAsyncDisposable
{
    private const int MaximumInterleavedNotifications = 64;
    private static readonly TimeSpan NotificationObservationWindow = TimeSpan.FromMilliseconds(100);
    private static readonly string[] InheritedEnvironmentAllowlist =
    [
        "PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "TMP", "TEMP", "TMPDIR", "LANG", "LC_ALL"
    ];

    private readonly ILogger<StdioMcpClientAdapter> _logger;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly BoundedByteBuffer _stderrBuffer = new(
        ExecutionPolicyDefaults.DefaultMaxSubprocessOutputBytes,
        BoundedStreamRetention.Last);
    private Process? _serverProcess;
    private Task? _stderrCaptureTask;
    private string? _startupCommand;
    private Dictionary<string, string>? _startupEnvironment;
    private OperationPolicySnapshot? _executionPolicy;
    private int _requestCount;
    private string? _protocolVersion;
    private ModernDiscoveryEvidence? _modernDiscovery;
    private bool _initializeSucceeded;
    private bool _initializedNotificationSent;
    private bool _sessionUncertain;
    private bool _disposed;

    public bool IsExecutionPolicyConfigured => _executionPolicy != null;

    public StdioMcpClientAdapter(ILogger<StdioMcpClientAdapter> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
    }

    public async Task StartProcessAsync(string command, Dictionary<string, string>? environment = null, CancellationToken ct = default)
    {
        _startupCommand = command;
        _startupEnvironment = environment == null
            ? null
            : new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase);

        await StartProcessCoreAsync(command, environment, ct);
    }

    public Task StartSessionAsync(string endpoint, IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default)
    {
        var explicitEnvironment = environment == null
            ? null
            : new Dictionary<string, string>(environment, StringComparer.Ordinal);
        return StartProcessAsync(endpoint, explicitEnvironment, cancellationToken);
    }

    private async Task StartProcessCoreAsync(string command, Dictionary<string, string>? environment, CancellationToken ct)
    {
        var parts = ParseCommand(command);
        if (parts.Length == 0)
        {
            throw new ArgumentException("STDIO endpoint must specify a command to execute.", nameof(command));
        }

        var psi = new ProcessStartInfo
        {
            FileName = parts[0],
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var inheritedEnvironment = InheritedEnvironmentAllowlist
            .Select(name => (Name: name, Value: Environment.GetEnvironmentVariable(name)))
            .Where(variable => !string.IsNullOrEmpty(variable.Value))
            .ToArray();
        psi.Environment.Clear();
        foreach (var variable in inheritedEnvironment)
        {
            psi.Environment[variable.Name] = variable.Value!;
        }

        for (var index = 1; index < parts.Length; index++)
        {
            psi.ArgumentList.Add(parts[index]);
        }

        if (environment != null)
        {
            foreach (var (key, value) in environment)
            {
                psi.Environment[key] = value;
            }
        }

        _logger.LogInformation("Starting configured STDIO MCP server process");
        ClearCapturedStderr();
        _serverProcess = Process.Start(psi);

        if (_serverProcess == null || _serverProcess.HasExited)
        {
            throw new InvalidOperationException("Failed to start configured STDIO server process.");
        }

        try
        {
            StartStderrCapture(_serverProcess);

            await Task.Delay(500, ct);

            if (_serverProcess.HasExited)
            {
                await _serverProcess.WaitForExitAsync(ct);
                if (_stderrCaptureTask != null)
                {
                    await _stderrCaptureTask.ConfigureAwait(false);
                }
                var stderr = SnapshotStderr();
                throw new InvalidOperationException($"STDIO server exited immediately. stderr: {stderr}");
            }

            _logger.LogInformation("STDIO server process started (PID: {Pid})", _serverProcess.Id);
            ResetSessionState();
            _sessionUncertain = false;
        }
        catch
        {
            StopServerProcess();
            throw;
        }
    }

    public Task<ValidatorJsonRpcResponse> CallAsync(string endpoint, string method, object? parameters = null, CancellationToken cancellationToken = default)
    {
        return CallAsync(endpoint, method, parameters, null, cancellationToken);
    }

    public async Task<ValidatorJsonRpcResponse> CallAsync(string endpoint, string method, object? parameters, AuthenticationConfig? authentication, CancellationToken cancellationToken = default)
    {
        var protocolVersion = _protocolVersion;
        EnforceExecutionPolicy(method);
        var isInitializeRequest = string.Equals(method, McpSpecConstants.InitializeMethod, StringComparison.Ordinal);
        var requestId = Guid.NewGuid().ToString();

        var serverProcess = _serverProcess;
        if (serverProcess == null || serverProcess.HasExited)
        {
            return new ValidatorJsonRpcResponse
            {
                StatusCode = -1,
                IsSuccess = false,
                Error = "STDIO server process is not running.",
                ProbeContext = CreateProbeContext(method, requestId, -1, false, "STDIO server process is not running.", protocolVersion)
            };
        }

        var request = new ValidatorJsonRpcRequest
        {
            JsonRpc = "2.0",
            Method = method,
            Params = ModernRequestMetadata.Enrich(parameters, protocolVersion, _jsonOptions),
            Id = requestId
        };

        var json = JsonSerializer.Serialize(request, _jsonOptions);

        await WaitForObservedLockAsync(cancellationToken);
        Stopwatch? requestStopwatch = null;
        var requestRecorded = false;
        try
        {
            if (_sessionUncertain || !ReferenceEquals(serverProcess, _serverProcess))
                return new ValidatorJsonRpcResponse
                {
                    StatusCode = -1, IsSuccess = false,
                    Error = "STDIO session requires an explicit restart after an incomplete or replaced exchange.",
                    ProbeContext = CreateProbeContext(method, requestId, -1, false, "STDIO session is not available for this request.", protocolVersion)
                };
            if (!isInitializeRequest && _initializeSucceeded && !_initializedNotificationSent)
            {
                await SendInitializedNotificationCoreAsync(cancellationToken);
            }

            ValidationInvocationScope.EnsureAllowed(json);
            await ValidationDispatchBoundary.Dispatch(() =>
            {
                AdmitOutboundMessage(method, cancellationToken);
                ValidationDispatchBoundary.NotifyDispatch();
                ValidationObservability.RecordRequestStarted(method);
                requestStopwatch = Stopwatch.StartNew();
                return serverProcess.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken);
            });
            await serverProcess.StandardInput.FlushAsync();

            var responseLine = await ReadResponseLineAsync(serverProcess.StandardOutput, TimeSpan.FromSeconds(30), cancellationToken);
            requestStopwatch!.Stop();

            if (string.IsNullOrEmpty(responseLine))
            {
                _sessionUncertain = true;
                if (isInitializeRequest)
                {
                    ResetSessionState();
                }

                return new ValidatorJsonRpcResponse
                {
                    StatusCode = 500,
                    IsSuccess = false,
                    Error = "Empty response from STDIO server",
                    ElapsedMs = requestStopwatch.Elapsed.TotalMilliseconds,
                    ProbeContext = CreateProbeContext(method, requestId, 500, false, "Empty response from STDIO server", protocolVersion)
                };
            }

            using var doc = JsonDocument.Parse(responseLine);
            if (!HasMatchingResponseId(doc.RootElement, requestId))
            {
                _sessionUncertain = true;
                return new ValidatorJsonRpcResponse
                {
                    StatusCode = 200, IsSuccess = false, RawJson = responseLine,
                    Error = "STDIO response did not match the outstanding request identity.",
                    ElapsedMs = requestStopwatch.Elapsed.TotalMilliseconds,
                    ProbeContext = CreateProbeContext(method, requestId, 200, false,
                        "STDIO response did not match the outstanding request identity.", protocolVersion,
                        ProbeResponseClassification.ParserBoundary)
                };
            }
            var hasError = doc.RootElement.TryGetProperty("error", out _);

            if (isInitializeRequest)
            {
                _initializeSucceeded = !hasError;
                _initializedNotificationSent = false;
            }

            var rpcResponse = new ValidatorJsonRpcResponse
            {
                StatusCode = hasError ? 400 : 200,
                IsSuccess = !hasError,
                RawJson = responseLine,
                Error = hasError ? doc.RootElement.GetProperty("error").GetProperty("message").GetString() : null,
                ElapsedMs = requestStopwatch.Elapsed.TotalMilliseconds,
                ProbeContext = CreateProbeContext(
                    method,
                    requestId,
                    hasError ? 400 : 200,
                    !hasError,
                    hasError ? doc.RootElement.GetProperty("error").GetProperty("message").GetString() : null,
                    protocolVersion)
            };
                ValidationObservability.RecordRequestCompleted(method, requestStopwatch.Elapsed.TotalMilliseconds, success: true);
                requestRecorded = true;
                ModernResultSemantics.Apply(rpcResponse, protocolVersion, method);
                return rpcResponse;
        }
        catch (OperationAdmissionException ex) when (requestStopwatch == null)
        {
            return new ValidatorJsonRpcResponse
            {
                StatusCode = -1, IsSuccess = false, Error = ex.Message,
                ProbeContext = CreateProbeContext(method, requestId, -1, false, ex.Message, protocolVersion,
                    ProbeResponseClassification.PolicyBlocked)
            };
        }
        catch (OperationCanceledException)
        {
            _sessionUncertain = true;
            throw;
        }
        catch (Exception ex)
        {
            _sessionUncertain = true;
            if (isInitializeRequest)
            {
                ResetSessionState();
            }

            _logger.LogError(ex, "STDIO call to {Method} failed", method);
            return new ValidatorJsonRpcResponse
            {
                StatusCode = -1,
                IsSuccess = false,
                Error = $"STDIO transport error: {ex.Message}",
                ProbeContext = CreateProbeContext(method, requestId, -1, false, $"STDIO transport error: {ex.Message}", protocolVersion,
                    ValidationReliability.IsPolicyBlockedException(ex) ? ProbeResponseClassification.PolicyBlocked : null)
            };
        }
        finally
        {
            if (requestStopwatch != null && !requestRecorded)
            {
                requestStopwatch.Stop();
                ValidationObservability.RecordRequestCompleted(method, requestStopwatch.Elapsed.TotalMilliseconds, success: false);
            }
            _lock.Release();
        }
    }

    public Task<HttpResponseMessage> SendAsync(string endpoint, HttpContent content, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotImplemented)
        {
            Content = new StringContent("SendAsync is not supported on STDIO transport.")
        });
    }

    public Task<bool> TestConnectivityAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_serverProcess != null && !_serverProcess.HasExited);
    }

    public async Task<ValidationResult> HealthCheckAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var result = new ValidationResult();
        var response = await CallAsync(endpoint, "ping", null, cancellationToken);
        result.OverallStatus = response.IsSuccess ? ValidationStatus.Passed : ValidationStatus.Failed;
        return result;
    }

    public Task<JsonRpcErrorValidationResult> ValidateErrorCodesAsync(string endpoint, CancellationToken cancellationToken = default)
        => ValidateErrorCodesAsync(endpoint, JsonRpcErrorProbeSelection.All, cancellationToken);

    public async Task<JsonRpcErrorValidationResult> ValidateErrorCodesAsync(string endpoint, JsonRpcErrorProbeSelection selection, CancellationToken cancellationToken = default)
    {
        if ((selection & ~JsonRpcErrorProbeSelection.All) != 0) throw new ArgumentOutOfRangeException(nameof(selection));
        var results = new List<JsonRpcErrorTest>();

        var parseErrorResponse = selection.HasFlag(JsonRpcErrorProbeSelection.ParseError)
            ? await SendRawJsonAsync(endpoint, "{ invalid json", cancellationToken) : null;
        if (parseErrorResponse is not null) results.Add(new JsonRpcErrorTest
        {
            Name = "Parse Error",
            Payload = "{ invalid json",
            ExpectedErrorCode = -32700,
            ActualResponse = parseErrorResponse,
            IsValid = CheckErrorCode(parseErrorResponse, -32700)
        });

        var invalidRequestResponse = selection.HasFlag(JsonRpcErrorProbeSelection.InvalidRequest) ? await SendRawJsonAsync(endpoint,
            "{\"method\":\"test\",\"id\":1,\"params\":{}}",
            cancellationToken) : null;
        if (invalidRequestResponse is not null) results.Add(new JsonRpcErrorTest
        {
            Name = "Invalid Request - Missing jsonrpc",
            Payload = "{\"method\":\"test\",\"id\":1,\"params\":{}}",
            ExpectedErrorCode = -32600,
            ActualResponse = invalidRequestResponse,
            IsValid = CheckErrorCode(invalidRequestResponse, -32600)
        });

        var methodNotFoundResponse = selection.HasFlag(JsonRpcErrorProbeSelection.MethodNotFound)
            ? await CallAsync(endpoint, "rpc.invalid.method", null, cancellationToken) : null;
        if (methodNotFoundResponse is not null) results.Add(new JsonRpcErrorTest
        {
            Name = "Invalid Method",
            ExpectedErrorCode = -32601,
            ActualResponse = methodNotFoundResponse,
            IsValid = CheckErrorCode(methodNotFoundResponse, -32601)
        });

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
            OverallScore = results.Count == 0 ? 0 : results.Count(test => test.IsValid) / (double)results.Count * 100,
            IsCompliant = results.Count > 0 && results.All(test => test.IsValid)
        };
    }

    public async Task<TransportResilienceProbeResult> ProbeTimeoutRecoveryAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        EnforceExecutionPolicy(activeProbe: true);
        var result = new TransportResilienceProbeResult
        {
            ProbeId = ValidationConstants.ProbeIds.TimeoutHandling,
            DisplayName = "Timeout Handling Recovery",
            ExpectedOutcome = "A validator-induced STDIO read timeout should be observed and a follow-up MCP request should still succeed."
        };

        var serverProcess = _serverProcess;
        if (serverProcess == null || serverProcess.HasExited)
        {
            result.ActualOutcome = "STDIO server process is not running.";
            return result;
        }

        var requestId = Guid.NewGuid().ToString();
        var rawRequest = JsonSerializer.Serialize(new ValidatorJsonRpcRequest
        {
            JsonRpc = "2.0",
            Method = "rpc.timeout.probe",
            Id = requestId
        }, _jsonOptions);

        await WaitForObservedLockAsync(cancellationToken);
        var requestStopwatch = Stopwatch.StartNew();
        var requestSucceeded = false;
        try
        {
            if (_sessionUncertain || !ReferenceEquals(serverProcess, _serverProcess))
            {
                result.ActualOutcome = "STDIO session requires an explicit restart after an incomplete or replaced exchange.";
                return result;
            }
            var sw = Stopwatch.StartNew();
            await ValidationDispatchBoundary.Dispatch(() =>
            {
                AdmitOutboundMessage("rpc.timeout.probe", cancellationToken, activeProbe: true);
                ValidationObservability.RecordRequestStarted("timeout-probe");
                result.Executed = true;
                return serverProcess.StandardInput.WriteLineAsync(rawRequest.AsMemory(), cancellationToken);
            });
            await serverProcess.StandardInput.FlushAsync();

            var timedOutRead = await ReadLineWithTimeoutAsync(serverProcess.StandardOutput, TimeSpan.Zero, cancellationToken);
            sw.Stop();

            result.FailureElapsedMs = sw.Elapsed.TotalMilliseconds;
            if (string.IsNullOrEmpty(timedOutRead))
            {
                result.FailureObserved = true;
                result.FailureResponse = CreateSyntheticFailureResponse("STDIO response timed out during validator-induced timeout probe.", result.FailureElapsedMs);
                result.ActualOutcome = "Validator induced a zero-window STDIO read timeout.";
                timedOutRead = await ReadResponseLineAsync(serverProcess.StandardOutput, TimeSpan.FromSeconds(2), cancellationToken);
            }
            else
            {
                requestSucceeded = true;
                result.FailureResponse = CreateResponseFromLine(timedOutRead, result.FailureElapsedMs);
                result.ActualOutcome = "Server responded before the induced STDIO timeout window elapsed.";
            }
            using var drained = JsonDocument.Parse(timedOutRead ?? "null");
            if (!HasMatchingResponseId(drained.RootElement, requestId))
            {
                _sessionUncertain = true;
                result.Notes.Add("Pending STDIO response was absent or uncorrelated; session reuse was not admitted.");
            }
        }
        catch
        {
            if (result.Executed) _sessionUncertain = true;
            throw;
        }
        finally
        {
            requestStopwatch.Stop();
            if (result.Executed)
                ValidationObservability.RecordRequestCompleted("timeout-probe", requestStopwatch.Elapsed.TotalMilliseconds, requestSucceeded);
            _lock.Release();
        }

        await PopulateRecoveryProbeAsync(endpoint, result, cancellationToken);
        return result;
    }

    public async Task<TransportResilienceProbeResult> ProbeConnectionInterruptionRecoveryAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        EnforceExecutionPolicy(activeProbe: true);
        var result = new TransportResilienceProbeResult
        {
            ProbeId = ValidationConstants.ProbeIds.ConnectionInterruption,
            DisplayName = "Connection Interruption Recovery",
            ExpectedOutcome = "A validator-induced STDIO process interruption should be observed and the child process should restart cleanly for a follow-up MCP request."
        };

        if (string.IsNullOrWhiteSpace(_startupCommand))
        {
            result.ActualOutcome = "STDIO restart probe is unavailable because the adapter was not started with a restartable command.";
            return result;
        }

        await WaitForObservedLockAsync(cancellationToken);
        try
        {
            result.Executed = true;
            var sw = Stopwatch.StartNew();
            StopServerProcess();
            sw.Stop();

            result.FailureObserved = true;
            result.FailureElapsedMs = sw.Elapsed.TotalMilliseconds;
            result.FailureResponse = CreateSyntheticFailureResponse("STDIO server process terminated by validator to simulate a transport interruption.", result.FailureElapsedMs);
            result.ActualOutcome = "Validator terminated the STDIO child process and restarted it for recovery verification.";

            await StartProcessCoreAsync(_startupCommand, _startupEnvironment, cancellationToken);
        }
        catch (Exception ex)
        {
            result.ActualOutcome = $"STDIO interruption probe failed before recovery verification: {ex.Message}";
            result.Notes.Add(ex.Message);
            return result;
        }
        finally
        {
            _lock.Release();
        }

        await PopulateRecoveryProbeAsync(endpoint, result, cancellationToken);
        return result;
    }

    public async Task<TransportResult<InitializeResult>> ValidateInitializeAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var response = await CallAsync(endpoint, McpSpecConstants.InitializeMethod, CreateInitializeParameters(), cancellationToken);
        sw.Stop();

        var transportResult = new TransportResult<InitializeResult>
        {
            Transport = new TransportMetadata { Duration = sw.Elapsed },
            IsSuccessful = response.IsSuccess
        };

        if (response.IsSuccess && !string.IsNullOrEmpty(response.RawJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(response.RawJson);
                if (doc.RootElement.TryGetProperty("result", out var result))
                {
                    var payload = JsonSerializer.Deserialize<InitializeResult>(result.GetRawText(), _jsonOptions);
                    return new TransportResult<InitializeResult>
                    {
                        Transport = new TransportMetadata { Duration = sw.Elapsed },
                        IsSuccessful = true,
                        Payload = payload
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse initialize response");
            }
        }

        return transportResult;
    }

    public async Task<TransportResult<CapabilitySummary>> ValidateCapabilitiesAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var isModern = ProtocolEraVersions.IsModern(_protocolVersion) && _modernDiscovery?.IsValid == true;
        var initResult = isModern
            ? new TransportResult<InitializeResult> { IsSuccessful = false, Transport = TransportMetadata.Empty }
            : await ValidateInitializeAsync(endpoint, cancellationToken);

        if (!isModern && !initResult.IsSuccessful)
        {
            return new TransportResult<CapabilitySummary>
            {
                Transport = initResult.Transport,
                IsSuccessful = false,
                Error = initResult.Error ?? "Initialize failed"
            };
        }

        var capabilityDeclarationsAvailable = isModern || CapabilitySnapshotUtils.HasCapabilityDeclarations(initResult.Payload);
        var advertisedCapabilities = isModern
            ? _modernDiscovery!.CapabilityNames
            : CapabilitySnapshotUtils.ExtractAdvertisedCapabilities(initResult.Payload);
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

        var (toolListResponse, toolListDuration) = shouldProbeTools
            ? await ProbeJsonRpcAsync(endpoint, ValidationConstants.Methods.ToolsList, cancellationToken)
            : (null, 0);
        var (resourceListResponse, resourceListDuration) = shouldProbeResources
            ? await ProbeJsonRpcAsync(endpoint, ValidationConstants.Methods.ResourcesList, cancellationToken)
            : (null, 0);
        var (promptListResponse, promptListDuration) = shouldProbePrompts
            ? await ProbeJsonRpcAsync(endpoint, ValidationConstants.Methods.PromptsList, cancellationToken)
            : (null, 0);

        var toolListingSucceeded = toolListResponse?.IsSuccess == true;
        var firstToolName = toolListingSucceeded ? TryGetFirstToolName(toolListResponse?.RawJson) : null;
        var resourceListingSucceeded = resourceListResponse?.IsSuccess == true;
        var promptListingSucceeded = promptListResponse?.IsSuccess == true;

        return new TransportResult<CapabilitySummary>
        {
            Transport = new TransportMetadata
            {
                Duration = toolListDuration > 0 ? TimeSpan.FromMilliseconds(toolListDuration) : initResult.Transport.Duration,
                StatusCode = toolListResponse?.StatusCode ?? initResult.Transport.StatusCode,
                Headers = toolListResponse?.Headers ?? initResult.Transport.Headers,
                RawContent = toolListResponse?.RawJson ?? initResult.Transport.RawContent
            },
            IsSuccessful = (initResult.IsSuccessful && capabilityDeclarationsAvailable) || toolListingSucceeded || resourceListingSucceeded || promptListingSucceeded,
            Error = (initResult.IsSuccessful && capabilityDeclarationsAvailable) || toolListingSucceeded || resourceListingSucceeded || promptListingSucceeded
                ? null
                : toolListResponse?.Error ?? "Capability discovery failed",
            Payload = new CapabilitySummary
            {
                CapabilityDeclarationsAvailable = capabilityDeclarationsAvailable,
                AdvertisedCapabilities = advertisedCapabilities,
                ToolListingSucceeded = toolListingSucceeded,
                ToolInvocationAttempted = false,
                ToolInvocationSucceeded = false,
                FirstToolName = firstToolName,
                DiscoveredToolsCount = CountCollectionItems(toolListResponse, "tools"),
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
            }
        };
    }

    public async Task<ValidatorJsonRpcResponse> SendRawJsonAsync(string endpoint, string rawJson, CancellationToken cancellationToken, bool setContentType = true)
    {
        var protocolVersion = _protocolVersion;
        var (method, requestId, isNotification) = TryReadProbeIdentity(rawJson);
        ValidationInvocationScope.EnsureAllowed(rawJson);
        EnforceExecutionPolicy(method, activeProbe: true);

        var serverProcess = _serverProcess;
        if (serverProcess == null || serverProcess.HasExited)
        {
            return new ValidatorJsonRpcResponse
            {
                StatusCode = -1,
                IsSuccess = false,
                Error = "STDIO server not running.",
                ProbeContext = CreateProbeContext(method, requestId, -1, false, "STDIO server not running.", protocolVersion)
            };
        }

        await WaitForObservedLockAsync(cancellationToken);
        var requestStopwatch = Stopwatch.StartNew();
        var requestSucceeded = false;
        var requestStarted = false;
        try
        {
            if (_sessionUncertain || !ReferenceEquals(serverProcess, _serverProcess))
                return new ValidatorJsonRpcResponse
                {
                    StatusCode = -1, IsSuccess = false,
                    Error = "STDIO session requires an explicit restart after an incomplete or replaced exchange.",
                    ProbeContext = CreateProbeContext(method, requestId, -1, false, "STDIO session is not available for this request.", protocolVersion)
                };
            await ValidationDispatchBoundary.Dispatch(() =>
            {
                AdmitOutboundMessage(method, cancellationToken, activeProbe: true);
                ValidationObservability.RecordRequestStarted("raw-json");
                requestStarted = true;
                return serverProcess.StandardInput.WriteLineAsync(rawJson.AsMemory(), cancellationToken);
            });
            await serverProcess.StandardInput.FlushAsync();

            var responseLine = await ReadLineWithTimeoutAsync(serverProcess.StandardOutput,
                isNotification ? NotificationObservationWindow : TimeSpan.FromSeconds(10), cancellationToken,
                requireOpenStreamOnSilence: isNotification);
            var observedSilence = isNotification && responseLine is null && !serverProcess.HasExited;
            requestSucceeded = !string.IsNullOrEmpty(responseLine) || observedSilence;
            if (!requestSucceeded) _sessionUncertain = true;
            var statusCode = observedSilence ? 202 : string.IsNullOrEmpty(responseLine) ? 500 : 200;
            var error = requestSucceeded ? null : "No response";
            return new ValidatorJsonRpcResponse
            {
                StatusCode = statusCode,
                IsSuccess = requestSucceeded,
                RawJson = responseLine,
                Error = error,
                ElapsedMs = requestStopwatch.Elapsed.TotalMilliseconds,
                ProbeContext = CreateProbeContext(method, requestId, statusCode, requestSucceeded, error, protocolVersion)
            };
        }
        catch
        {
            if (requestStarted) _sessionUncertain = true;
            throw;
        }
        finally
        {
            requestStopwatch.Stop();
            if (requestStarted)
                ValidationObservability.RecordRequestCompleted("raw-json", requestStopwatch.Elapsed.TotalMilliseconds, requestSucceeded);
            _lock.Release();
        }
    }

    public void SetAuthentication(AuthenticationConfig? authentication) { }
    public void SetConcurrencyLimit(int maxConcurrency) { }
    public void SetProtocolVersion(string? protocolVersion)
    {
        _protocolVersion = string.IsNullOrWhiteSpace(protocolVersion) ? null : protocolVersion.Trim();
    }

    public void SetModernDiscovery(ModernDiscoveryEvidence? discovery)
    {
        _modernDiscovery = discovery;
    }
    public void ConfigureExecutionPolicy(ExecutionPolicy? executionPolicy)
    {
        _executionPolicy = executionPolicy == null ? null : OperationPolicySnapshot.From(executionPolicy);
        Interlocked.Exchange(ref _requestCount, 0);
    }

    public Task<string> GetStringAsync(string url, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(string.Empty);
    }

    public Task<HttpTransportProbeResponse> SendHttpTransportProbeAsync(HttpTransportProbeRequest request, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new HttpTransportProbeResponse
        {
            StatusCode = -1,
            IsSuccess = false,
            Error = "Structured HTTP transport probes are not applicable to stdio transports."
        });
    }

    public async Task<StdioTransportProbeResponse> SendStdioTransportProbeAsync(StdioTransportProbeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnforceExecutionPolicy();

        return request.Kind switch
        {
            StdioTransportProbeKind.MessageExchange => await ExecuteMessageExchangeProbeAsync(request, cancellationToken),
            StdioTransportProbeKind.ShutdownLifecycle => await ExecuteShutdownLifecycleProbeAsync(request, cancellationToken),
            _ => CreateUnavailableStdioProbeResponse(request, "Unsupported STDIO transport probe kind.")
        };
    }

    private async Task<StdioTransportProbeResponse> ExecuteMessageExchangeProbeAsync(StdioTransportProbeRequest request, CancellationToken cancellationToken)
    {
        var serverProcess = _serverProcess;
        var protocolVersion = _protocolVersion;
        if (serverProcess == null || serverProcess.HasExited)
        {
            return CreateUnavailableStdioProbeResponse(request, "STDIO server not running.");
        }

        if (string.IsNullOrWhiteSpace(request.RawMessage))
        {
            return CreateUnavailableStdioProbeResponse(request, "STDIO message exchange probe requires a raw message.");
        }

        var (method, requestId, _) = TryReadProbeIdentity(request.RawMessage);
        ValidationInvocationScope.EnsureAllowed(request.RawMessage);
        var timeout = TimeSpan.FromMilliseconds(Math.Max(1, request.ResponseTimeoutMs));

        await WaitForObservedLockAsync(cancellationToken);
        var requestStopwatch = Stopwatch.StartNew();
        var requestSucceeded = false;
        var requestStarted = false;
        try
        {
            if (_sessionUncertain || !ReferenceEquals(serverProcess, _serverProcess))
                return CreateUnavailableStdioProbeResponse(request, "STDIO session requires an explicit restart after an incomplete or replaced exchange.");
            var sw = Stopwatch.StartNew();
            await ValidationDispatchBoundary.Dispatch(() =>
            {
                AdmitOutboundMessage(method, cancellationToken, activeProbe: true);
                ValidationObservability.RecordRequestStarted("message-exchange");
                requestStarted = true;
                return serverProcess.StandardInput.WriteLineAsync(request.RawMessage.AsMemory(), cancellationToken);
            });
            await serverProcess.StandardInput.FlushAsync();

            var responseLine = await ReadLineWithTimeoutAsync(serverProcess.StandardOutput, timeout, cancellationToken);
            string? extraStdoutLine = null;
            if (!string.IsNullOrEmpty(responseLine))
            {
                extraStdoutLine = await ReadLineWithTimeoutAsync(serverProcess.StandardOutput, TimeSpan.FromMilliseconds(25), cancellationToken);
            }

            sw.Stop();
            var hasResponse = !string.IsNullOrEmpty(responseLine);
            if (!hasResponse && (requestId != null || method == null)) _sessionUncertain = true;
            requestSucceeded = hasResponse;
            var error = hasResponse ? null : "No response from STDIO stdout.";
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(extraStdoutLine))
            {
                metadata["extraStdoutLine"] = extraStdoutLine!;
            }

            return new StdioTransportProbeResponse
            {
                ProbeId = request.ProbeId,
                Kind = request.Kind,
                StatusCode = hasResponse ? 200 : 500,
                IsSuccess = hasResponse,
                Executed = true,
                RawStdout = responseLine,
                StderrPreview = SnapshotStderr(),
                Error = error,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                ProbeContext = CreateProbeContext(method, requestId, hasResponse ? 200 : 500, hasResponse, error, protocolVersion),
                Metadata = metadata
            };
        }
        catch
        {
            if (requestStarted) _sessionUncertain = true;
            throw;
        }
        finally
        {
            requestStopwatch.Stop();
            if (requestStarted)
                ValidationObservability.RecordRequestCompleted("message-exchange", requestStopwatch.Elapsed.TotalMilliseconds, requestSucceeded);
            _lock.Release();
        }
    }

    private async Task WaitForObservedLockAsync(CancellationToken cancellationToken)
    {
        var queueStopwatch = Stopwatch.StartNew();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        finally
        {
            queueStopwatch.Stop();
            ValidationObservability.RecordQueue(queueStopwatch.Elapsed.TotalMilliseconds);
        }
    }

    private async Task<StdioTransportProbeResponse> ExecuteShutdownLifecycleProbeAsync(StdioTransportProbeRequest request, CancellationToken cancellationToken)
    {
        if (_serverProcess == null || _serverProcess.HasExited)
        {
            return CreateUnavailableStdioProbeResponse(request, "STDIO server not running.");
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            var sw = Stopwatch.StartNew();
            var shutdownMode = "stdin-close";
            var processExited = false;
            var restarted = false;
            string? error = null;

            try
            {
                _serverProcess.StandardInput.Close();
                processExited = _serverProcess.WaitForExit(1000);
                if (!processExited && !_serverProcess.HasExited)
                {
                    shutdownMode = "kill";
                    _serverProcess.Kill(entireProcessTree: true);
                    processExited = _serverProcess.WaitForExit(3000);
                }

                processExited = processExited || _serverProcess.HasExited;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                _serverProcess.Dispose();
                _serverProcess = null;
                ResetSessionState();
            }

            if (processExited && !string.IsNullOrWhiteSpace(_startupCommand))
            {
                try
                {
                    await StartProcessCoreAsync(_startupCommand, _startupEnvironment, cancellationToken);
                    restarted = _serverProcess != null && !_serverProcess.HasExited;
                }
                catch (Exception ex)
                {
                    error = string.IsNullOrWhiteSpace(error) ? ex.Message : $"{error}; restart failed: {ex.Message}";
                }
            }

            sw.Stop();
            var success = processExited && (string.IsNullOrWhiteSpace(_startupCommand) || restarted);

            return new StdioTransportProbeResponse
            {
                ProbeId = request.ProbeId,
                Kind = request.Kind,
                StatusCode = success ? 200 : 500,
                IsSuccess = success,
                Executed = true,
                StderrPreview = SnapshotStderr(),
                Error = error,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                ProcessExited = processExited,
                Restarted = string.IsNullOrWhiteSpace(_startupCommand) ? null : restarted,
                ShutdownMode = shutdownMode,
                ProbeContext = CreateProbeContext("stdio/shutdown", request.ProbeId, success ? 200 : 500, success, error)
            };
        }
        finally
        {
            _lock.Release();
        }
    }

    private static bool CheckErrorCode(ValidatorJsonRpcResponse response, int expectedCode)
    {
        if (string.IsNullOrWhiteSpace(response.RawJson))
        {
            return false;
        }

        try
        {
            var trimmed = response.RawJson.Trim();
            if (!trimmed.StartsWith("{", StringComparison.Ordinal) && !trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                return false;
            }

            using var json = JsonDocument.Parse(response.RawJson);
            return json.RootElement.TryGetProperty("error", out var error) &&
                   error.TryGetProperty("code", out var code) &&
                   code.GetInt32() == expectedCode;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void EnforceExecutionPolicy(string? method = null, bool activeProbe = false)
    {
        if (_executionPolicy == null)
        {
            return;
        }
        if (_executionPolicy.Mode == ExecutionMode.Safe && activeProbe || !McpOperationAdmission.IsAllowed(_executionPolicy, method))
            throw new OperationAdmissionException("Execution policy did not admit this operation; request was not sent.");
    }

    private void AdmitOutboundMessage(string? method, CancellationToken cancellationToken, bool activeProbe = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnforceExecutionPolicy(method, activeProbe);
        if (_executionPolicy == null) return;
        ValidationRequestBudget.Admit(ref _requestCount, _executionPolicy.MaxRequests);
    }

    private async Task<(ValidatorJsonRpcResponse? Response, double Duration)> ProbeJsonRpcAsync(string endpoint, string method, CancellationToken cancellationToken)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            var response = await CallAsync(endpoint, method, null, cancellationToken);
            sw.Stop();
            return (response, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "STDIO capability probe {Method} failed", method);
            return (null, 0);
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
            _logger.LogDebug(ex, "Failed to parse {Collection} collection while building STDIO capability summary", collectionPropertyName);
        }

        return 0;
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
            _logger.LogDebug(ex, "Failed to parse tool list response while extracting the first tool name");
        }

        return null;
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

    private static object CreateInitializeParameters() => new
    {
        protocolVersion = SchemaRegistryProtocolVersions.NormalizeRequestedVersion(null),
        capabilities = new { },
        clientInfo = new { name = "mcp-benchmark", version = "1.0.0" }
    };

    private async Task SendInitializedNotificationCoreAsync(CancellationToken cancellationToken)
    {
        if (_serverProcess == null || _serverProcess.HasExited || !_initializeSucceeded || _initializedNotificationSent)
        {
            return;
        }

        var notificationJson = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = McpSpecConstants.InitializedNotification
        }, _jsonOptions);

        var stopwatch = Stopwatch.StartNew();
        var written = false;
        try
        {
            await ValidationDispatchBoundary.Dispatch(() =>
            {
                AdmitOutboundMessage(McpSpecConstants.InitializedNotification, cancellationToken);
                ValidationObservability.RecordRequestStarted(McpSpecConstants.InitializedNotification);
                return _serverProcess.StandardInput.WriteLineAsync(notificationJson.AsMemory(), cancellationToken);
            });
            await _serverProcess.StandardInput.FlushAsync();
            written = true;
        }
        finally
        {
            stopwatch.Stop();
            ValidationObservability.RecordRequestCompleted(McpSpecConstants.InitializedNotification, stopwatch.Elapsed.TotalMilliseconds, written);
        }

        var unexpectedResponse = await ReadLineWithTimeoutAsync(_serverProcess.StandardOutput, NotificationObservationWindow, cancellationToken);
        if (!string.IsNullOrWhiteSpace(unexpectedResponse))
        {
            _logger.LogWarning(
                "STDIO server unexpectedly responded to {Notification}; response length: {ResponseLength}",
                McpSpecConstants.InitializedNotification,
                unexpectedResponse.Length);
        }

        _initializedNotificationSent = true;
    }

    private void ResetSessionState()
    {
        _initializeSucceeded = false;
        _initializedNotificationSent = false;
    }

    private async Task PopulateRecoveryProbeAsync(string endpoint, TransportResilienceProbeResult result, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var recoveryResponse = await CallAsync(endpoint, "rpc.recovery.probe", null, cancellationToken);
        sw.Stop();

        result.RecoveryElapsedMs = sw.Elapsed.TotalMilliseconds;
        result.RecoveryResponse = recoveryResponse;
        result.GracefulRecovery = IsResponsiveRecoveryResponse(recoveryResponse);

        if (!result.GracefulRecovery)
        {
            result.Notes.Add("Follow-up recovery probe did not produce a usable STDIO response.");
        }
    }

    private static bool IsResponsiveRecoveryResponse(ValidatorJsonRpcResponse response)
    {
        if (response.StatusCode <= 0 || response.ProbeContext?.ResponseClassification is
            ProbeResponseClassification.ParserBoundary or ProbeResponseClassification.PolicyBlocked or
            ProbeResponseClassification.TransportFailure or ProbeResponseClassification.NoResponse or ProbeResponseClassification.Timeout)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(response.RawJson))
        {
            return true;
        }

        return response.IsSuccess;
    }

    private static ValidatorJsonRpcResponse CreateSyntheticFailureResponse(string error, double elapsedMs)
    {
        return new ValidatorJsonRpcResponse
        {
            StatusCode = -1,
            IsSuccess = false,
            Error = error,
            ElapsedMs = elapsedMs,
            ProbeContext = CreateProbeContext(null, null, -1, false, error)
        };
    }

    private static ValidatorJsonRpcResponse CreateResponseFromLine(string responseLine, double elapsedMs)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseLine);
            // Treat `error` as present only when it's a JSON-RPC error object; some servers
            // emit `{"error":"text"}` strings which would crash TryGetProperty("message").
            var hasErrorObject = false;
            string? errorMessage = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var errorElement) &&
                errorElement.ValueKind == JsonValueKind.Object)
            {
                hasErrorObject = true;
                if (errorElement.TryGetProperty("message", out var messageElement) &&
                    messageElement.ValueKind == JsonValueKind.String)
                {
                    errorMessage = messageElement.GetString();
                }
            }
            return new ValidatorJsonRpcResponse
            {
                StatusCode = hasErrorObject ? 400 : 200,
                IsSuccess = !hasErrorObject,
                RawJson = responseLine,
                Error = errorMessage,
                ElapsedMs = elapsedMs,
                ProbeContext = CreateProbeContext(null, null, hasErrorObject ? 400 : 200, !hasErrorObject, errorMessage)
            };
        }
        catch (JsonException)
        {
            return new ValidatorJsonRpcResponse
            {
                StatusCode = 200,
                IsSuccess = true,
                RawJson = responseLine,
                ElapsedMs = elapsedMs,
                ProbeContext = CreateProbeContext(null, null, 200, true, null)
            };
        }
    }

    private static (string? Method, string? RequestId, bool IsNotification) TryReadProbeIdentity(string rawJson)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null, false);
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
            return (method, requestId, IsNotification(root));
        }
        catch (JsonException)
        {
            return (null, null, false);
        }
    }

    private static ProbeContext CreateProbeContext(string? method, string? requestId, int statusCode, bool isSuccess, string? error,
        string? protocolVersion = null, ProbeResponseClassification? classificationOverride = null)
    {
        var normalizedRequestId = string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId;
        var responseClassification = classificationOverride ?? ClassifyStdioResponse(statusCode, isSuccess, error);

        return new ProbeContext
        {
            ProbeId = string.IsNullOrWhiteSpace(method) ? normalizedRequestId! : $"{method}:{normalizedRequestId}",
            RequestId = normalizedRequestId,
            Method = method,
            ProtocolVersion = protocolVersion,
            Transport = "stdio",
            AuthApplied = false,
            AuthStatus = ProbeAuthStatus.NotApplied,
            ResponseClassification = responseClassification,
            Confidence = responseClassification == ProbeResponseClassification.Success || responseClassification == ProbeResponseClassification.ProtocolError
                ? EvidenceConfidenceLevel.High
                : EvidenceConfidenceLevel.Low,
            StatusCode = statusCode > 0 ? statusCode : null,
            Reason = error
        };
    }

    private static ProbeResponseClassification ClassifyStdioResponse(int statusCode, bool isSuccess, string? error)
    {
        if (isSuccess)
        {
            return ProbeResponseClassification.Success;
        }

        if (statusCode < 0)
        {
            return ProbeResponseClassification.TransportFailure;
        }

        if (error?.Contains("timeout", StringComparison.OrdinalIgnoreCase) == true)
        {
            return ProbeResponseClassification.Timeout;
        }

        if (error?.Contains("No response", StringComparison.OrdinalIgnoreCase) == true ||
            error?.Contains("Empty response", StringComparison.OrdinalIgnoreCase) == true)
        {
            return ProbeResponseClassification.NoResponse;
        }

        return ProbeResponseClassification.ProtocolError;
    }

    private void StartStderrCapture(Process process)
    {
        _stderrCaptureTask = CaptureStderrAsync(process.StandardError.BaseStream);
    }

    private string? SnapshotStderr()
    {
        var snapshot = _stderrBuffer.Snapshot();
        if (snapshot.TotalBytes == 0)
        {
            return null;
        }

        return $"stderr captured (bytes: {snapshot.TotalBytes}; truncated: {snapshot.IsTruncated.ToString().ToLowerInvariant()})";
    }

    private void ClearCapturedStderr()
    {
        _stderrBuffer.Clear();
        _stderrCaptureTask = null;
    }

    private async Task CaptureStderrAsync(Stream stderr)
    {
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                var read = await stderr.ReadAsync(buffer).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                _stderrBuffer.Append(buffer.AsSpan(0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "STDIO stderr capture ended while the process stream was closing");
        }
    }

    private static StdioTransportProbeResponse CreateUnavailableStdioProbeResponse(StdioTransportProbeRequest request, string error)
    {
        return new StdioTransportProbeResponse
        {
            ProbeId = request.ProbeId,
            Kind = request.Kind,
            StatusCode = -1,
            IsSuccess = false,
            Executed = false,
            Error = error,
            ProbeContext = CreateProbeContext(null, request.ProbeId, -1, false, error)
        };
    }

    private void StopServerProcess()
    {
        if (_serverProcess == null)
        {
            return;
        }

        try
        {
            if (!_serverProcess.HasExited)
            {
                _serverProcess.Kill(entireProcessTree: true);
                _serverProcess.WaitForExit(3000);
            }
        }
        finally
        {
            _serverProcess.Dispose();
            _serverProcess = null;
            ResetSessionState();
        }
    }

    private static string[] ParseCommand(string command)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var inQuote = false;

        foreach (var ch in command)
        {
            if (ch == '"')
            {
                inQuote = !inQuote;
                continue;
            }

            if (ch == ' ' && !inQuote && current.Length > 0)
            {
                parts.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        if (parts.Count > 0 && !Path.HasExtension(parts[0]) && !Path.IsPathRooted(parts[0]))
        {
            var resolved = ResolveExecutable(parts[0]);
            if (resolved != null)
            {
                parts[0] = resolved;
            }
        }

        return parts.ToArray();
    }

    private static string? ResolveExecutable(string name)
    {
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator);
        var extensions = OperatingSystem.IsWindows()
            ? new[] { ".cmd", ".exe", ".bat", string.Empty }
            : new[] { string.Empty, ".sh" };

        foreach (var dir in pathDirs)
        {
            foreach (var ext in extensions)
            {
                var fullPath = Path.Combine(dir, name + ext);
                if (File.Exists(fullPath))
                {
                    return fullPath;
                }
            }
        }

        return null;
    }

    private static bool HasMatchingResponseId(JsonElement response, string requestId) =>
        Mcp.Benchmark.Infrastructure.Utilities.JsonRpcResponseIdentity.Matches(response, requestId);

    private static bool IsNotification(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("id", out _) &&
        root.TryGetProperty("jsonrpc", out var version) && version.ValueKind == JsonValueKind.String && version.ValueEquals("2.0") &&
        root.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String &&
        !root.TryGetProperty("result", out _) && !root.TryGetProperty("error", out _) &&
        (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind == JsonValueKind.Object);

    private async Task<string?> ReadResponseLineAsync(StreamReader reader, TimeSpan timeout, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var notifications = 0;
        long bytesObserved = 0;
        var byteLimit = _executionPolicy?.MaxResponseBytes ?? ExecutionPolicyDefaults.DefaultMaxResponseBytes;
        while (stopwatch.Elapsed < timeout)
        {
            var line = await ReadLineWithTimeoutAsync(reader, timeout - stopwatch.Elapsed, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(line)) return line;
            bytesObserved += Encoding.UTF8.GetByteCount(line);
            if (bytesObserved > byteLimit)
            {
                ValidationObservability.RecordResponseRejected(responseWasInitiallySuccessful: false);
                throw new OperationAdmissionException("STDIO response and notification bytes exceeded the response budget.");
            }
            using var document = JsonDocument.Parse(line);
            if (!IsNotification(document.RootElement)) return line;
            if (++notifications > MaximumInterleavedNotifications)
                throw new OperationAdmissionException("STDIO notification count exceeded the response preparation budget.");
        }
        return null;
    }

    private async Task<string?> ReadLineWithTimeoutAsync(
        StreamReader reader, TimeSpan timeout, CancellationToken ct, bool requireOpenStreamOnSilence = false)
    {
        ct.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var builder = new StringBuilder();

        try
        {
            var maxResponseBytes = _executionPolicy?.MaxResponseBytes ?? ExecutionPolicyDefaults.DefaultMaxResponseBytes;
            builder.EnsureCapacity(Math.Min(maxResponseBytes, 4096));
            var encoder = Encoding.UTF8.GetEncoder();
            var character = new char[1];
            var encodedBytes = new byte[4];
            var totalBytes = 0;

            while (true)
            {
                var read = await reader.ReadAsync(character.AsMemory(0, 1), cts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    if (requireOpenStreamOnSilence)
                        throw new EndOfStreamException("STDIO stdout closed during notification observation.");
                    return builder.Length == 0 ? null : builder.ToString();
                }

                if (character[0] == '\n')
                {
                    if (builder.Length > 0 && builder[^1] == '\r')
                    {
                        builder.Length--;
                    }

                    return builder.ToString();
                }

                encoder.Convert(
                    character.AsSpan(),
                    encodedBytes.AsSpan(),
                    flush: false,
                    out _,
                    out var bytesUsed,
                    out _);
                totalBytes += bytesUsed;
                if (totalBytes > maxResponseBytes)
                {
                    ValidationObservability.RecordResponseRejected(responseWasInitiallySuccessful: false);
                    StopServerProcess();
                    throw new InvalidDataException($"STDIO response exceeds configured limit of {maxResponseBytes} bytes.");
                }

                builder.Append(character[0]);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (builder.Length > 0)
            {
                _sessionUncertain = true;
                throw new InvalidDataException("STDIO observation ended with an incomplete stdout frame.");
            }
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_serverProcess != null && !_serverProcess.HasExited)
        {
            try
            {
                _serverProcess.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                _logger.LogDebug(ex, "STDIO standard input was already unavailable during disposal");
            }
        }

        StopServerProcess();
        _lock.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_stderrCaptureTask != null)
        {
            await _stderrCaptureTask.ConfigureAwait(false);
        }
    }
}
