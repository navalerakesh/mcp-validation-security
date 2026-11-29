using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Core.Utilities;
using Mcp.Benchmark.Infrastructure.Http;
using Mcp.Benchmark.Infrastructure.Services;
using Mcp.Benchmark.Infrastructure.Utilities;
using Mcp.Benchmark.Infrastructure.Validators;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mcp.Benchmark.Tests.Integration;

public sealed class ControlledIdentityHttpIntegrationTests
{
    [Theory]
    [InlineData(false, false, AssuranceClaimOutcome.Satisfied)]
    [InlineData(true, false, AssuranceClaimOutcome.Violated)]
    [InlineData(false, true, AssuranceClaimOutcome.Incomplete)]
    public async Task TokenOnlyHttpPolicy_ShouldUseObservedPrincipalsWithoutActorArguments(
        bool brokenBinding, bool unavailableObserver, AssuranceClaimOutcome expected)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var packageRoot = Path.Combine(root, "mcpval-mcp");
        File.Exists(Path.Combine(packageRoot, "node_modules", "@modelcontextprotocol", "sdk", "package.json")).Should().BeTrue();
        var tokens = Enumerable.Range(0, 4).Select(_ => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()).ToArray();
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Servers", "mcp-fixture-controlled-identity.cjs"));
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SYSTEMROOT", "WINDIR", "PATHEXT" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        start.Environment["MCPVAL_FIXTURE_PACKAGE_ROOT"] = packageRoot;
        start.Environment["MCPVAL_FIXTURE_CREDENTIALS"] = JsonSerializer.Serialize(new { actorA = tokens[0], actorB = tokens[1], readOnlyA = tokens[2], observer = tokens[3] });
        start.Environment["MCPVAL_FIXTURE_TOKEN_BOUND"] = "true";
        start.Environment["MCPVAL_FIXTURE_ALLOW_PRINCIPAL_SUBSTITUTION"] = brokenBinding ? "true" : "false";
        start.Environment["MCPVAL_FIXTURE_OBSERVER_UNAVAILABLE"] = unavailableObserver ? "true" : "false";
        using var process = new Process { StartInfo = start };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        process.Start().Should().BeTrue();
        start.Environment.Remove("MCPVAL_FIXTURE_CREDENTIALS");
        void StopOnOverflow() { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        var stderr = BoundedStreamReader.ReadUtf8Async(process.StandardError.BaseStream, 4096, BoundedStreamRetention.First, StopOnOverflow, deadline.Token);
        try
        {
            var buffer = new BoundedByteBuffer(1024, BoundedStreamRetention.First);
            var singleByte = new byte[1];
            while (await process.StandardOutput.BaseStream.ReadAsync(singleByte, deadline.Token) != 0 && singleByte[0] != (byte)'\n')
                buffer.Append(singleByte).Should().BeFalse();
            using var ready = JsonDocument.Parse(buffer.Snapshot().Text);
            ready.RootElement.GetProperty("pid").GetInt32().Should().Be(process.Id);
            var port = ready.RootElement.GetProperty("port").GetInt32();
            port.Should().BeInRange(1, 65535);
            var origin = $"http://127.0.0.1:{port}";
            var endpoint = origin + "/mcp";
            var runId = Guid.NewGuid().ToString("N");
            var target = CanonicalJsonDigest.ComputeText(endpoint);
            var route = CanonicalJsonDigest.ComputeText($"owned-http:{port}");
            using var observer = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 8192 };
            observer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens[3]);
            using (var unauthorized = new HttpRequestMessage(HttpMethod.Get, origin + "/observer"))
            {
                unauthorized.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens[0]);
                using var response = await observer.SendAsync(unauthorized, deadline.Token);
                response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }
            int? previousValue = null;
            using (var response = await observer.GetAsync(origin + "/observer", deadline.Token))
            {
                response.StatusCode.Should().Be(unavailableObserver ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
                if (response.IsSuccessStatusCode)
                {
                    using var initial = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
                    initial.RootElement.GetProperty("entries").GetArrayLength().Should().Be(0);
                    previousValue = initial.RootElement.GetProperty("value").GetInt32();
                    previousValue.Should().Be(0);
                }
            }
            var cases = new List<ControlledIdentityCase>();
            var observations = new List<ControlledIdentityObservation>();
            var modes = new[] { "control", "principal", "scope", "object" };
            for (var index = 0; index < modes.Length; index++)
            {
                var mode = modes[index];
                var principal = mode == "principal" ? "actor-b" : "actor-a";
                var objectAlias = mode == "object" ? "object-b" : "object-a";
                var arguments = new { @object = objectAlias };
                var policy = new ExecutionPolicy
                {
                    Mode = ExecutionMode.Standard, MaxRequests = 8, AllowPrivateAddresses = true,
                    AllowedHosts = ["127.0.0.1"], AllowedOrigins = [origin]
                };
                var network = new RunNetworkPolicyContext();
                network.Configure(OperationPolicySnapshot.From(policy));
                using var provider = new GovernedHttpClientProvider(new GovernedConnectionFactory(network, new DnsHostAddressResolver(), new SocketEndpointConnector()));
                await using var factory = new McpClientFactory(NullLogger<McpClientFactory>.Instance, NullLoggerFactory.Instance, provider);
                var sdk = new SdkMcpClient(factory, NullLogger<SdkMcpClient>.Instance);
                using var client = new McpHttpClient(provider.Client, NullLogger<McpHttpClient>.Instance, sdk, network);
                client.ConfigureExecutionPolicy(policy);
                client.SetProtocolVersion("2025-11-25");
                client.SetAuthentication(new AuthenticationConfig { Type = "bearer", Token = mode == "principal" ? tokens[1] : mode == "scope" ? tokens[2] : tokens[0] });
                var initialization = await client.ValidateInitializeAsync(endpoint, deadline.Token);
                initialization.IsSuccessful.Should().BeTrue();
                initialization.Payload!.ProtocolVersion.Should().Be("2025-11-25");
                var began = DateTimeOffset.UtcNow;
                var call = await client.CallAsync(endpoint, ValidationConstants.Methods.ToolsCall, new { name = "owned_update", arguments }, deadline.Token);
                var ended = DateTimeOffset.UtcNow;
                call.IsSuccess.Should().BeTrue("application denials remain valid correlated MCP responses, not authentication failures");
                var binding = new ControlledOperationBinding(runId, mode, "attempt-" + mode, call.ProbeContext!.RequestId!, "owned-http-boundary",
                    target, route, CanonicalJsonDigest.ComputeObject(arguments), principal, objectAlias);
                var entry = new ControlledIdentityCase
                {
                    CaseId = mode, Binding = binding, ScopePredicateId = "owned-object-effects",
                    ExpectedEffectiveActorAlias = principal, IdentityRole = ControlledIdentityRole.AuthenticatedPrincipal,
                    ExpectedDecision = index == 0 ? ControlledAuthorizationDecision.Allowed : ControlledAuthorizationDecision.Denied,
                    IsPositiveControl = index == 0, PositiveControlCaseId = index == 0 ? null : "control",
                    SecurityChallenge = mode switch
                    {
                        "principal" => ControlledIdentityChallenge.AuthenticatedPrincipalSubstitution,
                        "scope" => ControlledIdentityChallenge.InsufficientScope,
                        "object" => ControlledIdentityChallenge.UnauthorizedActorOrObject,
                        _ => null
                    }
                };
                cases.Add(entry);
                using var response = await observer.GetAsync(origin + "/observer", deadline.Token);
                response.StatusCode.Should().Be(unavailableObserver ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
                var observation = new ControlledIdentityObservation
                {
                    CaseId = mode, Binding = binding, ObserverId = "owned-auth-observer", ScopePredicateId = entry.ScopePredicateId,
                    OperationStartedAt = began, OperationEndedAt = ended, ObservedAt = DateTimeOffset.UtcNow
                };
                if (response.IsSuccessStatusCode)
                {
                    using var ledger = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
                    var rows = ledger.RootElement.GetProperty("entries").EnumerateArray().ToArray();
                    rows.Should().HaveCount(index + 1);
                    var row = rows.Single(item => item.GetProperty("requestId").GetString() == binding.RequestId);
                    var allowed = row.GetProperty("allowed").GetBoolean();
                    allowed.Should().Be(index == 0 || brokenBinding && mode == "principal");
                    observation = observation with
                    {
                        ObserverOutcome = ValidationOutcome.Succeeded,
                        Complete = ledger.RootElement.GetProperty("value").GetInt32() == row.GetProperty("after").GetInt32(),
                        PreconditionsSatisfied = previousValue != null && previousValue == row.GetProperty("before").GetInt32(),
                        Decision = allowed ? ControlledAuthorizationDecision.Allowed : ControlledAuthorizationDecision.Denied,
                        AuthenticationBindingMatched = row.GetProperty("authenticated").GetBoolean() && row.GetProperty("actor").GetString() == binding.ActorAlias,
                        EffectiveActorMatched = row.GetProperty("effectiveActor").GetString() == entry.ExpectedEffectiveActorAlias,
                        ScopeMatched = row.GetProperty("object").GetString() == binding.ObjectAlias &&
                            row.GetProperty("after").GetInt32() == row.GetProperty("before").GetInt32() + (allowed ? 1 : 0)
                    };
                    previousValue = ledger.RootElement.GetProperty("value").GetInt32();
                }
                observations.Add(observation);
            }
            cases[1].Binding.ArgumentsSha256.Should().Be(cases[0].Binding.ArgumentsSha256);
            var contract = new ControlledIdentityMatrixContract
            {
                ContractRevision = ControlledIdentityMatrixContract.AuthenticatedPrincipalRevision,
                PolicyRevision = "owned-token-identity-v1", ToolName = "owned_update", ObserverId = "owned-auth-observer", Cases = cases,
                MaximumEvidenceAge = TimeSpan.FromMinutes(1), MaximumObservationDelay = TimeSpan.FromSeconds(15)
            };
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var now = DateTimeOffset.UtcNow;
            var document = new ControlledIdentityEvidenceDocument
            {
                DocumentSchemaVersion = ControlledIdentityEvidenceDocument.AuthenticatedPrincipalRevision,
                Contract = contract, Observations = observations, IssuedAt = now, ExpiresAt = now.AddMinutes(1),
                SigningKeyId = CanonicalJsonDigest.ComputeBytes(key.ExportSubjectPublicKeyInfo()), SignatureBase64 = string.Empty
            };
            document = document with { SignatureBase64 = Convert.ToBase64String(key.SignHash(Convert.FromHexString(document.ComputePayloadDigest()), DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) };
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            var json = JsonSerializer.Serialize(document, options);
            var admission = new ControlledIdentityAdmission(runId, target, route, contract.ObserverId);
            var assessment = new ControlledIdentityEvidenceImporter().Import(json, contract, admission, key.ExportSubjectPublicKeyInfoPem(), now);
            var result = new ValidationResult { ValidationId = runId, StartTime = now.UtcDateTime, EndTime = now.UtcDateTime };
            result.Run.TargetIdentitySha256 = target;
            result.Assessments.Scenarios.Add(new ValidationScenarioResult { ScenarioId = "owned-token-matrix", DisplayName = "Owned token matrix", ControlledIdentity = assessment });
            var requirement = new ControlledIdentitySecurityRequirement(contract, admission, json, key.ExportSubjectPublicKeyInfoPem(), "principal", "scope", "object");
            ControlledIdentitySecurityBaseline.HasCompleteSelection(requirement).Should().BeTrue();
            result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Comprehensive,
                new AssuranceEvaluationContext { RequiredIdentityControls = requirement, ExecutionMode = ExecutionMode.Standard });
            var claims = result.Assurance.Claims.Where(claim => ControlledIdentitySecurityBaseline.RequiredClaimIds.Contains(claim.ClaimId)).ToArray();
            claims.Single(claim => claim.Subject == "actor-binding").Outcome.Should().Be(expected);
            claims.Where(claim => claim.Subject != "actor-binding").Should().OnlyContain(claim =>
                claim.Outcome == (unavailableObserver ? AssuranceClaimOutcome.Incomplete : AssuranceClaimOutcome.Satisfied));
            assessment.Outcome.Should().Be(unavailableObserver ? ValidationOutcome.Inconclusive : brokenBinding ? ValidationOutcome.Failed : ValidationOutcome.Succeeded);
            var canonical = JsonSerializer.Serialize(result.CloneWithoutSecrets(), options);
            var validation = new JsonSchemaValidator().Validate(System.Text.Json.Nodes.JsonNode.Parse(canonical)!,
                System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "docs", "Schemas", "mcpval-validation-result.schema.json"), deadline.Token))!);
            validation.IsValid.Should().BeTrue(string.Join(Environment.NewLine, validation.Errors));
            foreach (var token in tokens) canonical.Contains(token, StringComparison.Ordinal).Should().BeFalse();
        }
        finally
        {
            process.StandardInput.Close();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
        process.ExitCode.Should().Be(0);
        var errors = await stderr;
        errors.IsTruncated.Should().BeFalse();
        foreach (var token in tokens) errors.Text.Contains(token, StringComparison.Ordinal).Should().BeFalse();
    }
}
