using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Mcp.Benchmark.CLI;
using Mcp.Benchmark.CLI.Abstractions;
using Mcp.Benchmark.CLI.Exceptions;
using Mcp.Benchmark.CLI.Models;
using Mcp.Benchmark.CLI.Services;
using Mcp.Benchmark.CLI.Utilities;
using Mcp.Benchmark.ClientProfiles;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Mcp.Benchmark.Tests.Unit.Commands;

[Collection("Console output")]
public sealed class ConformanceCollectionTests : IDisposable
{
    private const string Target = "https://example.invalid/mcp";
    private readonly string _root = Path.Combine(Directory.GetCurrentDirectory(), ".conformance-cli-tests-" + Guid.NewGuid().ToString("N"));
    private readonly int _previousExit = Environment.ExitCode;
    private readonly Mock<IOfficialConformanceCollector> _collector = new(MockBehavior.Strict);
    private readonly Mock<IMcpValidatorService> _validator = new();
    private readonly Mock<IMcpHttpClient> _transport = new();
    private readonly Mock<IOfficialConformanceEvidenceImporter> _importer = new();
    private readonly Mock<IConsoleOutputService> _console = new();
    private ExecutionPlan? _plan;

    private ValidateCommand Command(TimeProvider? clock = null)
    {
        var owner = new ExecutionGovernanceService();
        var governance = new Mock<IExecutionGovernanceService>();
        governance.Setup(value => value.BuildValidationPlan(It.IsAny<CliSessionContext>(), It.IsAny<McpValidatorConfiguration>(), It.IsAny<string?>()))
            .Returns((CliSessionContext session, McpValidatorConfiguration config, string? output) =>
                _plan = owner.BuildValidationPlan(session, config, output));
        governance.Setup(value => value.ValidateTargetResolutionAsync(It.IsAny<ExecutionPlan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());
        governance.Setup(value => value.BuildAuditManifest(It.IsAny<ExecutionPlan>(), It.IsAny<ValidationResult?>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<ModelEvaluationArtifact?>()))
            .Returns((ExecutionPlan plan, ValidationResult? result, IReadOnlyList<string> paths, ModelEvaluationArtifact? model) =>
                owner.BuildAuditManifest(plan, result, paths, model));
        var report = new Mock<IReportGenerator>();
        report.SetReturnsDefault("fixture report");
        var renderer = new Mock<IValidationReportRenderer>();
        renderer.SetReturnsDefault("fixture artifact");
        return new ValidateCommand(_validator.Object, _console.Object, Mock.Of<IClientProfileEvaluator>(),
            report.Object, renderer.Object, Mock.Of<IGitHubActionsReporter>(),
            NullLogger<ValidateCommand>.Instance, Mock.Of<INextStepAdvisor>(), governance.Object,
            new NoOpModelEvaluationExecutor(), Mock.Of<ISessionArtifactStore>(), _transport.Object,
            new CliSessionContext("reserved-run"), _importer.Object, timeProvider: clock, conformanceCollector: _collector.Object);
    }

    private async Task<FileInfo> Config(Action<JsonObject>? change = null)
    {
        Directory.CreateDirectory(_root);
        var config = new JsonObject
        {
            ["target"] = Target,
            ["validationId"] = "reserved-run",
            ["scenarioAuth"] = new JsonArray(OfficialConformanceContract.RequiredServerScenarios
                .Concat(OfficialConformanceContract.NotScoredServerScenarios.Select(item => item.ScenarioId))
                .Select(id => (JsonNode)new JsonObject { ["scenarioId"] = id, ["intention"] = "preserve" }).ToArray()),
            ["limits"] = new JsonObject { ["maxRequests"] = 99 }
        };
        change?.Invoke(config);
        var path = Path.Combine(_root, "operator-config.json");
        await File.WriteAllTextAsync(path, config.ToJsonString());
        return new FileInfo(path);
    }

    private Task Execute(FileInfo? config, bool dryRun = false, string mode = "standard", DirectoryInfo? output = null,
        FileInfo? nativeConfig = null, FileInfo? imported = null, string assurance = "inventory") =>
        Command().ExecuteAsync(Target, output ?? new DirectoryInfo(_root), null, nativeConfig, false,
            assuranceProfile: assurance, executionMode: mode, dryRun: dryRun, maxRequests: 5,
            validationId: "reserved-run", collectConformanceFile: config, conformanceResultsFile: imported);

    [Fact]
    public async Task OrdinaryValidation_DoesNotInvokeCollector()
    {
        _validator.Setup(value => value.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        await Execute(null);
        _collector.VerifyNoOtherCalls();
        _validator.Verify(value => value.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DryRun_PlansSplitWithoutCollectorOrNativeContact()
    {
        await Execute(await Config(), dryRun: true);
        Environment.ExitCode.Should().Be(0);
        _plan!.ConformanceCollection.Should().BeEquivalentTo(new
        {
            TotalTargetRequestBudget = 5, RequestedExternalRequestBudget = 99,
            EffectiveExternalRequestBudget = 4, ReservedNativeRequestBudget = 1
        });
        _collector.VerifyNoOtherCalls();
        _validator.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ComprehensiveDryRun_ShouldDescribeMissingEvidenceWithoutPretendingExecutionReadiness()
    {
        await Execute(null, dryRun: true, assurance: "comprehensive");
        Environment.ExitCode.Should().Be(0, "the command produced a plan, not a successful assessment");
        _plan!.PreparationErrors.Should().Contain(message => message.Contains("official conformance evidence", StringComparison.Ordinal));
        _plan.PreparationErrors.Should().Contain(message => message.Contains("identity baseline", StringComparison.Ordinal));
        _plan.IsValid.Should().BeTrue();
        _collector.VerifyNoOtherCalls();
        _validator.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("native", false)]
    [InlineData("comprehensive", false)]
    [InlineData("native", true)]
    [InlineData("comprehensive", true)]
    public async Task ExactInputsWithBroadProbes_ShouldExplainConflictWithoutContact(string profile, bool planning)
    {
        Directory.CreateDirectory(_root);
        var configPath = Path.Combine(_root, "exact-inputs.json");
        await File.WriteAllTextAsync(configPath, """
            {"validation":{"categories":{"tools":{"customScenarios":[
              {"toolName":"private-name-canary","parameters":{"query":"private-input-canary"}}
            ]}}}}
            """);
        await Execute(null, dryRun: planning, nativeConfig: new FileInfo(configPath), assurance: profile);

        Environment.ExitCode.Should().Be(planning ? 0 : 64);
        if (planning)
            _plan!.PreparationErrors.Should().Contain(message => message.Contains("Exact operation/input selection") &&
                message.Contains("--assurance inventory") && !message.Contains("canary"));
        _collector.VerifyNoOtherCalls();
        _validator.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("https://example.invalid/mcp", false)]
    [InlineData("http://127.0.0.1:8765/mcp", null)]
    [InlineData("http://[::1]:8765/mcp", null)]
    public async Task OfflineFeasibility_ShouldSeparateStructuralBlockersFromUnverifiedPrerequisites(string target, bool? canComplete)
    {
        var file = await Config(config =>
        {
            config["target"] = target;
            config["allowHttp"] = target.StartsWith("http:", StringComparison.Ordinal);
            foreach (var scenario in config["scenarioAuth"]!.AsArray())
                if (scenario!["scenarioId"]!.GetValue<string>() == "dns-rebinding-protection")
                    scenario["intention"] = "omit";
        });
        var configuration = new McpValidatorConfiguration
        {
            Server = new McpServerConfig { Endpoint = target }
        };
        var plan = new ExecutionPlan
        {
            ValidationId = "reserved-run", ExecutionMode = ExecutionMode.Standard, DryRun = true,
            OutputDirectory = _root, Transport = "http", ResolvedSchemaVersion = OfficialConformanceContract.RequirementSetRevision,
            MaxRequests = 5, MaxConcurrency = 1, MaxResponseBytes = 1024, TimeoutSeconds = 10
        };
        await ConformanceCollectionAdmission.PrepareAsync(file, plan, configuration, CancellationToken.None);
        var feasibility = plan.ConformanceCollection!.Feasibility!;
        feasibility.CanCompleteRequiredCollection.Should().Be(canComplete);
        feasibility.TargetContacted.Should().BeFalse();
        feasibility.Prerequisites.Should().Contain(item => item.Requirement == "official-fixtures" && item.Status == "unknown");
        feasibility.Prerequisites.Should().Contain(item => item.Requirement == "node-npm" && item.Status == "unknown");
        feasibility.ManifestSha256.Should().Be(Mcp.Benchmark.Core.Utilities.CanonicalJsonDigest.ComputeBytes(
            await OfficialConformanceCollector.ReadBundledAssetAsync("scripts/conformance-adapter/manifest.json", CancellationToken.None)));
        _collector.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("comprehensive", false, true)]
    [InlineData("provider", false, true)]
    [InlineData("comprehensive", true, false)]
    [InlineData("inventory", false, false)]
    [InlineData("ci", false, false)]
    public async Task KnownImpossibleCollection_ShouldStopRequiredAssuranceButPreserveExplicitDiagnostics(string profile, bool dryRun, bool rejects)
    {
        var file = await Config();
        var configuration = new McpValidatorConfiguration { Server = new McpServerConfig { Endpoint = Target } };
        configuration.Assurance.Profile = profile;
        var plan = new ExecutionPlan
        {
            ValidationId = "reserved-run", ExecutionMode = ExecutionMode.Standard, DryRun = dryRun,
            OutputDirectory = _root, Transport = "http", ResolvedSchemaVersion = OfficialConformanceContract.RequirementSetRevision,
            MaxRequests = 5, MaxConcurrency = 1, MaxResponseBytes = 1024, TimeoutSeconds = 10
        };
        var prepare = () => ConformanceCollectionAdmission.PrepareAsync(file, plan, configuration, CancellationToken.None);
        if (rejects)
            await prepare.Should().ThrowAsync<CliUsageException>().WithMessage("*dns-requires-loopback-target*");
        else
            await prepare.Should().NotThrowAsync();
        plan.ConformanceCollection!.Feasibility!.CanCompleteRequiredCollection.Should().BeFalse();
        _collector.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("target")]
    [InlineData("run")]
    [InlineData("scenario")]
    [InlineData("unknown")]
    [InlineData("secret")]
    [InlineData("limit")]
    [InlineData("private")]
    public async Task InvalidConfig_RejectsBeforeAnyContact(string invalid)
    {
        var file = await Config(config =>
        {
            switch (invalid)
            {
                case "target": config["target"] = "https://other.invalid/mcp"; break;
                case "run": config["validationId"] = "other-run"; break;
                case "scenario": config["scenarioAuth"] = new JsonArray(); break;
                case "unknown": config["scriptPath"] = "untrusted.mjs"; break;
                case "secret": config["credential"] = new JsonObject { ["target"] = Target, ["token"] = "do-not-persist" }; break;
                case "limit": config["limits"]!["maxRequests"] = 0; break;
                case "private": config["allowPrivateAddresses"] = true; break;
            }
        });
        await Execute(file);
        Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.UsageError);
        _collector.VerifyNoOtherCalls();
        _validator.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DuplicateConfig_RejectsBeforeAnyContact()
    {
        var file = await Config();
        var json = await File.ReadAllTextAsync(file.FullName);
        await File.WriteAllTextAsync(file.FullName, json.Replace("\"target\":", "\"target\":\"https://other.invalid/mcp\",\"target\":", StringComparison.Ordinal));
        await Execute(file);
        Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.UsageError);
        _collector.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("safe")]
    [InlineData("missing")]
    [InlineData("exclusive")]
    [InlineData("scope")]
    [InlineData("disabled-operation")]
    [InlineData("identity")]
    public async Task UnsupportedAdmission_RejectsBeforeAnyContact(string reason)
    {
        var file = await Config();
        FileInfo? native = null;
        if (reason is "scope" or "disabled-operation")
        {
            var path = Path.Combine(_root, "native.json");
            await File.WriteAllTextAsync(path, reason == "scope"
                ? """{"validation":{"categories":{"tools":{"specificTools":["one-tool"]}}}}"""
                : """{"validation":{"categories":{"tools":{"testToolExecution":false}}}}""");
            native = new FileInfo(path);
        }
        if (reason == "identity") _validator.As<ICorrelatedMcpValidatorService>();
        await Execute(reason == "missing" ? new FileInfo(Path.Combine(_root, "missing.json")) : file,
            mode: reason == "safe" ? "safe" : "standard", nativeConfig: native,
            imported: reason == "exclusive" ? file : null, assurance: reason == "identity" ? "comprehensive" : "inventory");
        Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.UsageError);
        _collector.VerifyNoOtherCalls();
        _validator.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CollectionRequiresExplicitOutput()
    {
        await Command().ExecuteAsync(Target, null, null, null, false, assuranceProfile: "inventory",
            executionMode: "standard", collectConformanceFile: await Config());
        Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.UsageError);
        _collector.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UnsupportedProtocol_RejectsBeforeCollection()
    {
        await Command().ExecuteAsync(Target, new DirectoryInfo(_root), "2025-11-25", null, false,
            assuranceProfile: "inventory", executionMode: "standard", collectConformanceFile: await Config());
        Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.UsageError);
        _collector.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CaReference_RequiresHttpsBeforeCollection(bool https)
    {
        Directory.CreateDirectory(_root);
        var caPath = Path.Combine(_root, "owned-ca.pem");
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=owned-conformance-test-ca", key, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        await File.WriteAllTextAsync(caPath, certificate.ExportCertificatePem());
        var target = https ? Target : Target.Replace("https:", "http:", StringComparison.Ordinal);
        var config = await Config(value =>
        {
            value["target"] = target;
            value["allowHttp"] = !https;
            value["caCertificate"] = new JsonObject { ["target"] = target, ["filePath"] = caPath };
        });
        await Command().ExecuteAsync(target, new DirectoryInfo(_root), null, null, false,
            assuranceProfile: "inventory", executionMode: "standard", validationId: "reserved-run",
            dryRun: true, collectConformanceFile: config);
        Environment.ExitCode.Should().Be(https ? 0 : AssuranceExitCodeMapper.UsageError);
        if (!https) _console.Verify(value => value.WriteError(It.Is<string>(message => message.Contains("Conformance CA", StringComparison.Ordinal))), Times.Once);
        _collector.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
        _validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PackagedAdapter_MatchesEmbeddedTrustWithoutLaunchingRuntime()
    {
        var files = await OfficialConformanceCollector.ReadTrustedBundleAsync(CancellationToken.None);
        files.Should().ContainKey("scripts/run-official-conformance.mjs");
        files.Should().ContainKey("scripts/official-conformance-package-lock.json");
        files.Should().ContainKey("Mcp.Benchmark.Core/Resources/official-conformance-pin.json");
        using var manifest = JsonDocument.Parse(files["scripts/conformance-adapter/manifest.json"]);
        foreach (var item in manifest.RootElement.GetProperty("codeFiles").EnumerateArray())
        {
            var relative = Path.GetRelativePath(ConformanceCollectionAdmission.CompanionRoot,
                Path.GetFullPath(Path.Combine(ConformanceCollectionAdmission.CompanionRoot, "scripts", "conformance-adapter", item.GetString()!)));
            files.Should().ContainKey(relative);
        }
        _collector.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(4, "reserved-run", 1, true, false)]
    [InlineData(0, "reserved-run", 5, true, false)]
    [InlineData(5, "reserved-run", 0, true, false)]
    [InlineData(1, "other-run", 0, true, false)]
    [InlineData(4, "reserved-run", 1, false, false)]
    [InlineData(4, "reserved-run", 1, false, true)]
    public async Task CollectionBindsRunAndAggregateBudget(int observed, string runId, int expectedNative, bool nativeCancelled, bool correlatedRun)
    {
        var correlated = correlatedRun ? _validator.As<ICorrelatedMcpValidatorService>() : null;
        ConformanceCollectionRequest? captured = null;
        _collector.Setup(value => value.CollectAsync(It.IsAny<ConformanceCollectionRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ConformanceCollectionRequest request, CancellationToken _) =>
            {
                captured = request;
                return Task.FromResult(new ConformanceCollectionResult("{\"accepted\":\"fixture\"}", 7));
            });
        _importer.Setup(value => value.Import(It.IsAny<string>(), It.IsAny<OfficialConformanceImportContext?>()))
            .Returns((string _, OfficialConformanceImportContext? context) =>
            {
                context!.ExpectedValidationId.Should().Be("reserved-run");
                context.ExpectedTargetIdentitySha256.Should().Be(_plan!.TargetDigest);
                context.ExpectedProtocolVersion.Should().Be(_plan.ResolvedSchemaVersion);
                var limits = captured!.Configuration.Limits;
                return new OfficialConformanceImportResult
                {
                    Assessment = new OfficialConformanceAssessment
                    {
                        Runner = new OfficialConformanceRunnerIdentity { PackageName = "fixture", Version = "1", SourceCommit = "", PackageSha256 = "" },
                        RequirementSet = new OfficialConformanceRequirementSet { Revision = "", Sha256 = "" },
                        Target = new OfficialConformanceTargetIdentity { IdentitySha256 = _plan.TargetDigest, ProtocolVersion = _plan.ResolvedSchemaVersion, Transport = "http" },
                        VerificationStatus = OfficialConformanceVerificationStatus.Incomplete,
                        RunState = OfficialConformanceRunState.Failed,
                        Adapter = new OfficialConformanceAdapterAssessment
                        {
                            Id = "fixture", Revision = "1", ValidationId = runId, Execution = "adapted",
                            CodeSha256 = new string('a', 64), DependencyLockSha256 = new string('b', 64), ManifestSha256 = new string('c', 64),
                            ScenarioAuth = captured.Configuration.ScenarioAuth,
                            Limits = new(limits["maxRequests"], limits["maxConcurrency"], limits["maxResponseBytes"],
                                limits["maxOutputBytes"], limits["maxEvidenceBytes"], limits["scenarioTimeoutMs"], limits["runTimeoutMs"]),
                            Observed = new(observed, 0, 0)
                        }
                    }
                };
            });
        Task<ValidationResult> NativeResult(McpValidatorConfiguration configuration)
        {
            configuration.Execution!.MaxRequests.Should().Be(expectedNative);
            if (nativeCancelled) throw new OperationCanceledException();
            return Task.FromResult(new ValidationResult
            {
                OverallStatus = ValidationStatus.Passed,
                ServerConfig = new McpServerConfig { Endpoint = Target, Transport = "http" },
                ProtocolVersion = _plan!.ResolvedSchemaVersion,
                Run = { TerminationOutcome = ValidationOutcome.Succeeded }
            });
        }
        _validator.Setup(value => value.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns((McpValidatorConfiguration configuration, CancellationToken _) => NativeResult(configuration));
        correlated?.Setup(value => value.ValidateServerAsync(It.IsAny<ValidationRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ValidationRunRequest request, CancellationToken _) => NativeResult(request.CreateConfiguration()));
        await Execute(await Config());
        captured!.Configuration.ValidationId.Should().Be("reserved-run");
        captured.Configuration.Target.Should().Be(Target);
        captured.Configuration.Limits["maxRequests"].Should().Be(4);
        Environment.ExitCode.Should().NotBe(0);
        _validator.Verify(value => value.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()),
            expectedNative > 0 && !correlatedRun ? Times.Once() : Times.Never());
        if (expectedNative > 0)
        {
            _plan!.ConformanceCollection!.ExternalObserved!.Requests.Should().Be(observed);
            _plan.ConformanceCollection.EffectiveNativeRequestBudget.Should().Be(expectedNative);
            var evidence = Directory.GetFiles(_root, "*conformance-evidence.json", SearchOption.AllDirectories).Single();
            (await File.ReadAllTextAsync(evidence)).Should().Be("{\"accepted\":\"fixture\"}");
            var auditPath = Directory.GetFiles(_root, "*audit.json", SearchOption.AllDirectories).Single();
            (await File.ReadAllTextAsync(auditPath)).Should().Contain("conformance-evidence.json");
            if (!nativeCancelled)
            {
                Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.Failed);
                Directory.GetFiles(_root, "*-result.json", SearchOption.AllDirectories).Should().ContainSingle();
                _importer.Verify(value => value.Import(It.IsAny<string>(), It.IsAny<OfficialConformanceImportContext?>()), Times.Exactly(2));
            }
        }
        else _transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectorFailureOrCancellation_NeverRunsNative(bool cancelled)
    {
        _collector.Setup(value => value.CollectAsync(It.IsAny<ConformanceCollectionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(cancelled ? new OperationCanceledException() : new IOException("fixture failure"));
        await Execute(await Config());
        Environment.ExitCode.Should().Be(cancelled ? AssuranceExitCodeMapper.TimeoutOrCancellation : AssuranceExitCodeMapper.RuntimeIntegrityFailure);
        _validator.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
        Directory.GetFiles(_root, "audit.json", SearchOption.AllDirectories).Should().ContainSingle();
    }

    [Fact]
    public async Task CollectorConsumesInvocationDeadline_ExpiredResultCannotStartNative()
    {
        var clock = new ExpiringClock();
        _collector.Setup(value => value.CollectAsync(It.IsAny<ConformanceCollectionRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ConformanceCollectionRequest _, CancellationToken token) =>
            {
                token.IsCancellationRequested.Should().BeFalse();
                clock.Expire();
                token.IsCancellationRequested.Should().BeTrue();
                return Task.FromResult(new ConformanceCollectionResult("{}", 0));
            });
        await Command(clock).ExecuteAsync(Target, new DirectoryInfo(_root), null, null, false,
            assuranceProfile: "inventory", executionMode: "standard", validationId: "reserved-run",
            collectConformanceFile: await Config());
        Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.TimeoutOrCancellation);
        clock.CreatedTimers.Should().Be(1);
        _validator.VerifyNoOtherCalls();
        _transport.VerifyNoOtherCalls();
        _importer.VerifyNoOtherCalls();
    }

    private sealed class ExpiringClock : TimeProvider
    {
        private Action? _expire;
        public int CreatedTimers { get; private set; }
        public void Expire() => _expire!();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            CreatedTimers++;
            _expire = () => callback(state);
            return new Timer();
        }
        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new InvalidOperationException("Deadline cannot restart.");
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void InvalidExplicitNodePath_DoesNotFallBack()
    {
        var action = () => OfficialConformanceCollector.ResolveNodePath(Path.Combine(_root, "no-node"));
        action.Should().Throw<CliUsageException>().WithMessage("*no fallback*");
    }

    [Fact]
    public void ChildEnvironment_ExcludesAmbientSecretsAndRuntimeOverrides()
    {
        const string variable = "MCPVAL_CONFORMANCE_TEST_CREDENTIAL";
        Environment.SetEnvironmentVariable(variable, "fixture-bearer");
        try
        {
            var config = new ConformanceCollectionConfig
            {
                Target = Target, ScenarioAuth = [], Credential = new(Target, variable)
            };
            var start = OfficialConformanceCollector.CreateStartInfo("/fixture/node", _root, config, "config.json", "evidence.json");
            start.Environment.Keys.Should().BeSubsetOf(["PATH", "SystemRoot", "HOME", "TMPDIR", "TMP", "TEMP", variable]);
            start.Environment[variable].Should().Be("fixture-bearer");
            string.Join(" ", start.ArgumentList).Should().NotContain("fixture-bearer").And.Contain("--adapter-config");
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public async Task OwnedNodeProcess_ObservesNonzeroExitAndCancellation()
    {
        var node = OfficialConformanceCollector.ResolveNodePath(null);
        ProcessStartInfo Start(string code)
        {
            var start = new ProcessStartInfo(node) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(code);
            start.Environment.Clear();
            return start;
        }
        (await OfficialConformanceCollector.RunProcessAsync(Start("process.stdout.write('owned fixture'); process.exitCode=7"), CancellationToken.None)).Should().Be(7);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var action = () => OfficialConformanceCollector.RunProcessAsync(Start("setInterval(()=>{},1000)"), stop.Token);
        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    public void Dispose()
    {
        Environment.ExitCode = _previousExit;
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
