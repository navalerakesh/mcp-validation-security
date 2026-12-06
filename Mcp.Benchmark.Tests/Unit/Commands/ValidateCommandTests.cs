using FluentAssertions;
using System.Security.Cryptography;
using System.Text.Json;
using Mcp.Benchmark.CLI;
using Mcp.Benchmark.CLI.Abstractions;
using Mcp.Benchmark.CLI.Models;
using Mcp.Benchmark.ClientProfiles;
using Mcp.Benchmark.CLI.Services;
using Mcp.Benchmark.CLI.Utilities;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Mcp.Benchmark.Tests.Unit.Commands;

[Collection("Console output")]
public sealed class ValidateCommandTests : IDisposable
{
    private readonly List<string> _sessionRoots = new();
    private readonly List<string> _tempFiles = new();
    private readonly int _originalExitCode = Environment.ExitCode;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedAssessment_ShouldRequireGovernedJournalPreparationBeforeTargetResolution(bool available)
    {
        var root = Path.GetFullPath(Path.Combine(".artifacts", "governed-journal-" + Guid.NewGuid().ToString("N")));
        Mcp.Benchmark.Tests.Unit.Services.SavedAssessmentPlanTests.CreatePrivateDirectory(root);
        _sessionRoots.Add(root);
        var journal = Path.Combine(root, "run.jsonl");
        var configuration = new McpValidatorConfiguration
        {
            Assurance = new() { Profile = "inventory" },
            Execution = new() { Mode = ExecutionMode.Elevated, ConfirmElevatedRisk = true }
        };
        var categories = configuration.Validation.Categories;
        categories.ToolTesting = Mcp.Benchmark.Tests.Unit.Services.SavedAssessmentPlanTests.OwnedConfiguration();
        categories.ToolTesting.AssessmentPlan!.RecoveryJournalPath = journal;
        categories.ProtocolCompliance.TestJsonRpcCompliance = false;
        categories.SecurityTesting.TestInputValidation = false;
        categories.ErrorHandling.TestMalformedJson = false;
        categories.PerformanceTesting.TestConcurrentRequests = false;
        categories.PerformanceTesting.TestResponseTimes = false;
        categories.PerformanceTesting.TestThroughput = false;
        categories.ResourceTesting.TestResourceReading = false;
        categories.ResourceTesting.TestSubscriptions = false;
        categories.PromptTesting.TestPromptExecution = false;
        var configPath = Path.Combine(root, "config.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(configuration));
        var realGovernance = new ExecutionGovernanceService();
        var governance = new Mock<IExecutionGovernanceService>();
        governance.Setup(service => service.BuildValidationPlan(It.IsAny<CliSessionContext>(),
                It.IsAny<McpValidatorConfiguration>(), It.IsAny<string?>()))
            .Returns((CliSessionContext session, McpValidatorConfiguration config, string? output) =>
                realGovernance.BuildValidationPlan(session, config, output));
        governance.Setup(service => service.PrepareAssessmentJournal(It.IsAny<ToolTestingConfig>(), It.IsAny<McpServerConfig>()))
            .Returns((ToolTestingConfig tools, McpServerConfig server) =>
                available ? realGovernance.PrepareAssessmentJournal(tools, server) : null);
        governance.Setup(service => service.ValidateTargetResolutionAsync(It.IsAny<ExecutionPlan>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                File.Exists(journal).Should().BeTrue("private storage must already be prepared before target resolution");
                using var stream = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                reader.ReadToEnd().Should().Contain("\"kind\":\"plan\"");
                return Task.FromResult<IReadOnlyList<string>>(["Owned fixture stop after preparation."]);
            });
        var transport = new Mock<IMcpHttpClient>(MockBehavior.Strict);
        var validator = new Mock<IMcpValidatorService>(MockBehavior.Strict);
        var output = new Mock<IConsoleOutputService>();
        var command = new ValidateCommand(validator.Object, output.Object, Mock.Of<IClientProfileEvaluator>(),
            Mock.Of<IReportGenerator>(), Mock.Of<IValidationReportRenderer>(), Mock.Of<IGitHubActionsReporter>(),
            NullLogger<ValidateCommand>.Instance, Mock.Of<INextStepAdvisor>(), governance.Object,
            new NoOpModelEvaluationExecutor(), Mock.Of<ISessionArtifactStore>(), transport.Object, CreateSessionContext());

        await command.ExecuteAsync("https://1.1.1.1/mcp", null, null, new FileInfo(configPath), false, assuranceProfile: "inventory");

        Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.UsageError);
        governance.Verify(service => service.PrepareAssessmentJournal(It.IsAny<ToolTestingConfig>(), It.IsAny<McpServerConfig>()), Times.Once,
            string.Join("; ", output.Invocations.Where(call => call.Method.Name == "WriteError").Select(call => call.Arguments[0])));
        governance.Verify(service => service.ValidateTargetResolutionAsync(It.IsAny<ExecutionPlan>(), It.IsAny<CancellationToken>()),
            available ? Times.Once() : Times.Never());
        File.Exists(journal).Should().Be(available);
        if (available)
        {
            using var exclusive = File.Open(journal, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        else output.Verify(service => service.WriteError(It.Is<string>(message => message.Contains("prepared private recovery storage"))), Times.Once);
        transport.VerifyNoOtherCalls();
        validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConfiguredInvocationDeadline_ShouldIncludeStartupWithoutRestartingAtValidation()
    {
        var clock = new InvocationClock();
        var path = Path.Combine(Path.GetTempPath(), $"deadline-config-{Guid.NewGuid():N}.json");
        _tempFiles.Add(path);
        await File.WriteAllTextAsync(path, """{"testExecution":{"globalTimeoutMinutes":20}}""");
        var transport = new Mock<IMcpHttpClient>();
        transport.Setup(client => client.StartSessionAsync(It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlyDictionary<string, string>? _, CancellationToken token) =>
            {
                clock.Advance(TimeSpan.FromMinutes(8));
                token.IsCancellationRequested.Should().BeFalse();
                return Task.CompletedTask;
            });
        var validator = new Mock<IMcpValidatorService>();
        validator.Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns((McpValidatorConfiguration _, CancellationToken token) =>
            {
                clock.Advance(TimeSpan.FromMinutes(2));
                token.IsCancellationRequested.Should().BeFalse("there is no hidden ten-minute host limit");
                clock.Advance(TimeSpan.FromMinutes(10));
                token.IsCancellationRequested.Should().BeTrue("startup and validation share the invocation deadline");
                return Task.FromCanceled<ValidationResult>(token);
            });
        var command = new ValidateCommand(validator.Object, Mock.Of<IConsoleOutputService>(), Mock.Of<IClientProfileEvaluator>(),
            Mock.Of<IReportGenerator>(), Mock.Of<IValidationReportRenderer>(), Mock.Of<IGitHubActionsReporter>(),
            NullLogger<ValidateCommand>.Instance, Mock.Of<INextStepAdvisor>(), new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(), Mock.Of<ISessionArtifactStore>(), transport.Object, CreateSessionContext(),
            timeProvider: clock);
        await command.ExecuteAsync("https://1.1.1.1/mcp", null, null, new FileInfo(path), false, assuranceProfile: "inventory");
        Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.TimeoutOrCancellation);
        clock.CreatedTimers.Should().Be(1);
        clock.DueTime.Should().Be(TimeSpan.FromMinutes(20));
        clock.Disposed.Should().BeTrue();
        validator.Verify(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class InvocationClock : TimeProvider
    {
        private TimerCallback? _callback;
        private object? _state;
        private TimeSpan _elapsed;
        public int CreatedTimers { get; private set; }
        public TimeSpan DueTime { get; private set; }
        public bool Disposed { get; private set; }
        public void Advance(TimeSpan duration)
        {
            _elapsed += duration;
            if (_elapsed >= DueTime && !Disposed) _callback!(_state);
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback; _state = state; DueTime = dueTime; CreatedTimers++;
            return new Timer(this);
        }
        private sealed class Timer(InvocationClock clock) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new InvalidOperationException("Invocation deadline must not restart.");
            public void Dispose() => clock.Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Theory]
    [InlineData(McpServerProfile.Public, false, false)]
    [InlineData(McpServerProfile.Public, true, true)]
    [InlineData(McpServerProfile.Authenticated, false, true)]
    [InlineData(McpServerProfile.Enterprise, false, true)]
    public void SuppliedToken_ShouldNotRedefinePublicAuthenticationRequirements(McpServerProfile profile, bool configuredRequired, bool expected)
    {
        var server = new McpServerConfig { Profile = profile, Authentication = new AuthenticationConfig { Required = configuredRequired } };
        CommandConnectionHelper.ApplyAuthenticationOverrides(server, "synthetic-fixture-credential", false);
        server.Authentication.Required.Should().Be(expected);
        server.Authentication.Token.Should().Be("synthetic-fixture-credential");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("different-run", false)]
    [InlineData("reserved-run", true)]
    public async Task IdentityBaseline_ShouldMatchIndependentlyReservedPlanId(string? validationId, bool admitted)
    {
        const string endpoint = "https://example.invalid/mcp";
        var holder = new ValidationResult();
        Mcp.Benchmark.Tests.Unit.Services.ControlledIdentityEvaluatorTests.AddSecurityBaseline(holder, runId: "reserved-run",
            targetDigest: ValidationTargetIdentity.ComputeDigest(new McpServerConfig { Endpoint = endpoint, Transport = "http" }), assessedAt: DateTimeOffset.UtcNow);
        var file = Path.Combine(Path.GetTempPath(), $"identity-baseline-{Guid.NewGuid():N}.json");
        _tempFiles.Add(file);
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(holder.Assurance.RequiredIdentityControls, ArtifactJsonOptions.Create(writeIndented: false)));
        var validator = new Mock<IMcpValidatorService>(MockBehavior.Strict);
        validator.As<ICorrelatedMcpValidatorService>();
        var transport = new Mock<IMcpHttpClient>(MockBehavior.Strict);
        var output = new Mock<IConsoleOutputService>();
        var command = new ValidateCommand(validator.Object, output.Object, Mock.Of<IClientProfileEvaluator>(),
            Mock.Of<IReportGenerator>(), Mock.Of<IValidationReportRenderer>(), Mock.Of<IGitHubActionsReporter>(),
            NullLogger<ValidateCommand>.Instance, Mock.Of<INextStepAdvisor>(), new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(), Mock.Of<ISessionArtifactStore>(), transport.Object, CreateSessionContext());

        await command.ExecuteAsync(endpoint, null, null, null, false, assuranceProfile: "inventory", dryRun: true,
            identityBaselineFile: new FileInfo(file), validationId: validationId);

        Environment.ExitCode.Should().Be(admitted ? 0 : AssuranceExitCodeMapper.UsageError);
        validator.VerifyNoOtherCalls();
        transport.VerifyNoOtherCalls();
        if (!admitted) output.Verify(value => value.WriteError(It.Is<string>(message => message.Contains("baseline could not be admitted"))), Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("standard")]
    public async Task ExecuteAsync_DefaultComprehensive_ShouldRejectMissingPrerequisitesBeforeContact(string? mode)
    {
        var validator = new Mock<IMcpValidatorService>(MockBehavior.Strict);
        var transport = new Mock<IMcpHttpClient>(MockBehavior.Strict);
        var output = new Mock<IConsoleOutputService>();
        var command = new ValidateCommand(validator.Object, output.Object, Mock.Of<IClientProfileEvaluator>(),
            Mock.Of<IReportGenerator>(), Mock.Of<IValidationReportRenderer>(), Mock.Of<IGitHubActionsReporter>(),
            NullLogger<ValidateCommand>.Instance, Mock.Of<INextStepAdvisor>(), new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(), Mock.Of<ISessionArtifactStore>(), transport.Object, CreateSessionContext());

        await command.ExecuteAsync(server: "https://example.invalid/mcp", outputDirectory: null, specProfile: null,
            configFile: null, verbose: false, executionMode: mode);

        Environment.ExitCode.Should().Be(AssuranceExitCodeMapper.UsageError);
        output.Verify(value => value.WriteError(It.Is<string>(message => message.Contains("Comprehensive assessment requires"))), Times.Once);
        validator.VerifyNoOtherCalls();
        transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("{\"server\":null}")]
    [InlineData("{\"server\":{\"heders\":{\"X-Route\":\"route\"}}}")]
    [InlineData("{\"server\":{\"endpoint\":\"first\",\"Endpoint\":\"second\"}}")]
    [InlineData("{\"schemaVersion\":\"2.0.0\"}")]
    [InlineData("{\"schemaVersion\":\"1.0.0\",\"SchemaVersion\":\"1.0.0\"}")]
    public async Task ExecuteAsync_WithInvalidExplicitConfiguration_ShouldRejectBeforeValidation(string? json)
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"invalid-config-{Guid.NewGuid():N}.json");
        _tempFiles.Add(configPath);
        if (json is not null) await File.WriteAllTextAsync(configPath, json);
        var consoleOutput = new Mock<IConsoleOutputService>();
        var validatorService = new Mock<IMcpValidatorService>();
        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>().Object,
            new Mock<IReportGenerator>().Object,
            new Mock<IValidationReportRenderer>().Object,
            new Mock<IGitHubActionsReporter>().Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>().Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>().Object,
            new Mock<IMcpHttpClient>().Object,
            CreateSessionContext());

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: null,
            specProfile: null,
            configFile: new FileInfo(configPath),
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null);

        Environment.ExitCode.Should().NotBe(0);
        validatorService.Invocations.Should().BeEmpty();
        var expectedDiagnostic = json is null ? "not found" : "Configuration";
        consoleOutput.Verify(output => output.WriteError(It.Is<string>(message =>
            message.Contains(expectedDiagnostic, StringComparison.OrdinalIgnoreCase))), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExecuteAsync_WithAdvisoryPolicy_ShouldReturnExitCodeZeroForValidationFailures()
    {
        var sessionContext = CreateSessionContext();
        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult
            {
                OverallStatus = ValidationStatus.Failed,
                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" }
            });

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            new Mock<IReportGenerator>(MockBehavior.Loose).Object,
            new Mock<IValidationReportRenderer>(MockBehavior.Loose).Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: null,
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory);

        Environment.ExitCode.Should().Be(0, string.Join("; ", consoleOutput.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IConsoleOutputService.WriteError))
            .SelectMany(invocation => invocation.Arguments)
            .Select(argument => argument?.ToString())));
        consoleOutput.Verify(output => output.WriteSuccess(It.Is<string>(value => value.Contains("ADVISORY", StringComparison.OrdinalIgnoreCase))), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExecuteAsync_WithStrictPolicy_ShouldReturnExitCodeOneForBalancedPassButLowTrust()
    {
        var sessionContext = CreateSessionContext();
        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult
            {
                OverallStatus = ValidationStatus.Passed,
                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" }
            });

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            new Mock<IReportGenerator>(MockBehavior.Loose).Object,
            new Mock<IValidationReportRenderer>(MockBehavior.Loose).Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: null,
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Strict);

        Environment.ExitCode.Should().Be(1);
        consoleOutput.Verify(output => output.WriteError(It.Is<string>(value => value.Contains("STRICT", StringComparison.OrdinalIgnoreCase))), Times.AtLeastOnce());
    }

        [Fact]
        public async Task ExecuteAsync_WithStrictPolicySuppressionFromConfig_ShouldNotOverrideAssuranceFailure()
        {
                var sessionContext = CreateSessionContext();
                var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
                var validatorService = new Mock<IMcpValidatorService>();
            McpValidatorConfiguration? capturedConfiguration = null;
                validatorService
                        .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
                .Callback<McpValidatorConfiguration, CancellationToken>((configuration, _) => capturedConfiguration = configuration)
                        .ReturnsAsync(new ValidationResult
                        {
                                OverallStatus = ValidationStatus.Passed,
                                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" }
                        });

                var command = new ValidateCommand(
                        validatorService.Object,
                        consoleOutput.Object,
                    new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
                        new Mock<IReportGenerator>(MockBehavior.Loose).Object,
                        new Mock<IValidationReportRenderer>(MockBehavior.Loose).Object,
                        new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
                        NullLogger<ValidateCommand>.Instance,
                        new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
                        new ExecutionGovernanceService(),
                        new NoOpModelEvaluationExecutor(),
                        new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
                        new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
                        sessionContext);

                var configPath = Path.Combine(Path.GetTempPath(), $"validation-policy-{Guid.NewGuid():N}.json");
                _tempFiles.Add(configPath);
                await File.WriteAllTextAsync(
                        configPath,
                        """
                        {
                            "server": {
                                "endpoint": "https://1.1.1.1/mcp",
                                "transport": "http"
                            },
                            "policy": {
                                "mode": "strict",
                                "suppressions": [
                                    {
                                        "id": "suppress-low-trust-during-rollout",
                                        "signalId": "POLICY.TRUST.L4_MINIMUM",
                                        "owner": "navalerakesh",
                                        "reason": "Temporary rollout exception.",
                                        "expiresOn": "2099-01-01T00:00:00Z"
                                    }
                                ]
                            }
                        }
                        """);

                await command.ExecuteAsync(
                        server: string.Empty,
                        outputDirectory: null,
                        specProfile: null,
                        configFile: new FileInfo(configPath),
                        verbose: false,
                        token: null,
                        interactive: false,
                        serverProfile: null,
                        maxConcurrency: null,
                        assuranceProfile: "inventory",
                        policyMode: null);

                Environment.ExitCode.Should().Be(1);
                    capturedConfiguration.Should().NotBeNull();
                    capturedConfiguration!.Policy.Mode.Should().Be(ValidationPolicyModes.Strict);
                    capturedConfiguration.Policy.Suppressions.Should().ContainSingle();
                    capturedConfiguration.Policy.Suppressions[0].SignalId.Should().Be("POLICY.TRUST.L4_MINIMUM");
        }

    [Theory]
    [InlineData(false, ValidationStatus.Passed, false)]
    [InlineData(true, ValidationStatus.Passed, false)]
    [InlineData(false, ValidationStatus.Cancelled, false)]
    [InlineData(false, ValidationStatus.Error, false)]
    [InlineData(false, ValidationStatus.Cancelled, true)]
    [InlineData(false, ValidationStatus.Error, true)]
    [InlineData(true, ValidationStatus.Error, false)]
    public async Task ExecuteAsync_WithOutputDirectory_ShouldPersistFullReportsByDefault(
        bool failRendering, ValidationStatus terminalStatus, bool withBaseline)
    {
        var sessionContext = CreateSessionContext();
        using var cancellation = new CancellationTokenSource();
        var outputRoot = Path.Combine(Path.GetTempPath(), $"validate-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputRoot);
        _sessionRoots.Add(outputRoot);
        FileInfo? baselineFile = null;
        if (withBaseline)
        {
            var baselineRoot = Path.Combine(Path.GetTempPath(), $"validate-baseline-{Guid.NewGuid():N}");
            Directory.CreateDirectory(baselineRoot);
            _sessionRoots.Add(baselineRoot);
            baselineFile = new FileInfo(Path.Combine(baselineRoot, "baseline.json"));
            var baseline = new ValidationResult { OverallStatus = ValidationStatus.Passed };
            baseline.Assurance = Mcp.Benchmark.Core.Services.AssuranceAssessmentEngine.Evaluate(baseline,
                new AssuranceProfileManifest { ProfileId = "inventory", Revision = "2026-11-05.1" });
            await File.WriteAllTextAsync(baselineFile.FullName, JsonSerializer.Serialize(baseline, ArtifactJsonOptions.Create()));
        }

        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (terminalStatus != ValidationStatus.Passed) cancellation.Cancel();
                return Task.FromResult(new ValidationResult
                {
                    OverallStatus = terminalStatus, EndTime = DateTime.UtcNow,
                    CriticalErrors = terminalStatus == ValidationStatus.Error ? ["retained-framework-evidence"] : [],
                    ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" },
                    ValidationConfig = new McpValidatorConfiguration { Reporting = new ReportingConfig() }
                });
            });

        var reportGenerator = new Mock<IReportGenerator>();
        reportGenerator.Setup(generator => generator.GenerateReport(It.IsAny<ValidationResult>())).Returns("# markdown");

        var reportRenderer = new Mock<IValidationReportRenderer>();
        reportRenderer.Setup(renderer => renderer.GenerateHtmlReport(It.IsAny<ValidationResult>(), It.IsAny<ReportingConfig>(), It.IsAny<bool>())).Returns("<html></html>");
        reportRenderer.Setup(renderer => renderer.GenerateSarifReport(It.IsAny<ValidationResult>())).Returns("{}");
        reportRenderer.Setup(renderer => renderer.GenerateJunitReport(It.IsAny<ValidationResult>())).Returns("<testsuites />");
        if (failRendering)
            reportRenderer.Setup(renderer => renderer.GenerateHtmlReport(It.IsAny<ValidationResult>(), It.IsAny<ReportingConfig>(), It.IsAny<bool>()))
                .Throws(terminalStatus == ValidationStatus.Error
                    ? new OperationCanceledException("Synthetic publication cancellation.")
                    : new InvalidOperationException("Synthetic rendering failure."));

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            reportGenerator.Object,
            reportRenderer.Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: new DirectoryInfo(outputRoot),
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory,
            baselineFile: baselineFile,
            cancellationToken: cancellation.Token);

        if (failRendering)
        {
            Environment.ExitCode.Should().Be(70);
            Directory.GetFileSystemEntries(outputRoot).Should().BeEmpty("an incomplete report set must not be published");
            return;
        }
        Directory.GetFiles(outputRoot).Should().BeEmpty();
        outputRoot = Directory.GetDirectories(outputRoot).Should().ContainSingle().Subject;
        Directory.GetFiles(outputRoot, "*-report.md").Should().ContainSingle();
        Directory.GetFiles(outputRoot, "*-report.html").Should().ContainSingle();
        Directory.GetFiles(outputRoot, "*-result.json").Should().ContainSingle();
        Directory.GetFiles(outputRoot, "*-results.sarif.json").Should().ContainSingle();
        Directory.GetFiles(outputRoot, "*-results.junit.xml").Should().ContainSingle();
        Environment.ExitCode.Should().Be(terminalStatus switch
        {
            ValidationStatus.Cancelled => 124,
            ValidationStatus.Error => 70,
            _ => 0
        });
        if (terminalStatus == ValidationStatus.Error)
            (await File.ReadAllTextAsync(Directory.GetFiles(outputRoot, "*-result.json").Single()))
                .Should().Contain("retained-framework-evidence");

        reportRenderer.Verify(renderer => renderer.GenerateHtmlReport(
            It.IsAny<ValidationResult>(),
            It.IsAny<ReportingConfig>(),
            true), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_WithoutExplicitMaxRequests_ShouldUseRaisedDefaultRequestBudget()
    {
        var sessionContext = CreateSessionContext();
        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        McpValidatorConfiguration? capturedConfiguration = null;
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<McpValidatorConfiguration, CancellationToken>((configuration, _) => capturedConfiguration = configuration)
            .ReturnsAsync(new ValidationResult
            {
                OverallStatus = ValidationStatus.Passed,
                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" },
                ValidationConfig = new McpValidatorConfiguration { Reporting = new ReportingConfig() }
            });

        ExecutionPolicy? capturedExecutionPolicy = null;
        var httpClient = new Mock<IMcpHttpClient>(MockBehavior.Loose);
        httpClient
            .Setup(client => client.ConfigureExecutionPolicy(It.IsAny<ExecutionPolicy?>()))
            .Callback<ExecutionPolicy?>(policy => capturedExecutionPolicy = policy?.Clone());

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            new Mock<IReportGenerator>(MockBehavior.Loose).Object,
            new Mock<IValidationReportRenderer>(MockBehavior.Loose).Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            httpClient.Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: null,
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory);

        capturedExecutionPolicy.Should().NotBeNull();
        capturedExecutionPolicy!.MaxRequests.Should().Be(256);
        capturedConfiguration.Should().NotBeNull();
        var categories = capturedConfiguration!.Validation.Categories;
        categories.ToolTesting.TestToolExecution.Should().BeFalse();
        categories.ToolTesting.TestParameterValidation.Should().BeFalse();
        categories.ResourceTesting.TestResourceReading.Should().BeFalse();
        categories.PromptTesting.TestPromptExecution.Should().BeFalse();
        categories.SecurityTesting.TestInputValidation.Should().BeFalse();
        categories.PerformanceTesting.TestConcurrentRequests.Should().BeFalse();
        categories.ErrorHandling.TestMalformedJson.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_WithTimedOutPerformanceAndNoMeasurements_ShouldAnnotateSavedJson()
    {
        var sessionContext = CreateSessionContext();
        var outputRoot = Path.Combine(Path.GetTempPath(), $"validate-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputRoot);
        _sessionRoots.Add(outputRoot);

        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult
            {
                OverallStatus = ValidationStatus.Failed,
                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" },
                ValidationConfig = new McpValidatorConfiguration { Reporting = new ReportingConfig() },
                PerformanceTesting = new PerformanceTestResult
                {
                    Status = TestStatus.Failed,
                    Message = "Operation timed out or was cancelled",
                    CriticalErrors = new List<string> { "Operation timed out or was cancelled" }
                }
            });

        var reportGenerator = new Mock<IReportGenerator>();
        reportGenerator.Setup(generator => generator.GenerateReport(It.IsAny<ValidationResult>())).Returns("# markdown");

        var reportRenderer = new Mock<IValidationReportRenderer>();
        reportRenderer.Setup(renderer => renderer.GenerateHtmlReport(It.IsAny<ValidationResult>(), It.IsAny<ReportingConfig>(), It.IsAny<bool>())).Returns("<html></html>");
        reportRenderer.Setup(renderer => renderer.GenerateSarifReport(It.IsAny<ValidationResult>())).Returns("{}");
        reportRenderer.Setup(renderer => renderer.GenerateJunitReport(It.IsAny<ValidationResult>())).Returns("<testsuites />");

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            reportGenerator.Object,
            reportRenderer.Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: new DirectoryInfo(outputRoot),
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory);

        outputRoot = Directory.GetDirectories(outputRoot).Should().ContainSingle().Subject;
        var jsonPath = Directory.GetFiles(outputRoot, "*-result.json").Should().ContainSingle().Subject;
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
        var performance = document.RootElement
            .GetProperty("measurements")
            .GetProperty("performanceTesting");

        performance.GetProperty("measurementsCaptured").GetBoolean().Should().BeFalse();
        performance.GetProperty("measurementStatus").GetString().Should().Be("Unavailable");
        performance.GetProperty("measurementReason").GetString().Should().Be("Operation timed out or was cancelled");
    }

    [Fact]
    public async Task ExecuteAsync_WithFailedProbeAndZeroMetrics_ShouldAnnotateSavedJsonAsUnavailable()
    {
        var sessionContext = CreateSessionContext();
        var outputRoot = Path.Combine(Path.GetTempPath(), $"validate-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputRoot);
        _sessionRoots.Add(outputRoot);

        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult
            {
                OverallStatus = ValidationStatus.Failed,
                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" },
                ValidationConfig = new McpValidatorConfiguration { Reporting = new ReportingConfig() },
                PerformanceTesting = new PerformanceTestResult
                {
                    Status = TestStatus.Failed,
                    LoadTesting = new LoadTestResult
                    {
                        TotalRequests = 20,
                        SuccessfulRequests = 0,
                        FailedRequests = 20,
                        AverageResponseTimeMs = 0,
                        P95ResponseTimeMs = 0,
                        RequestsPerSecond = 0

                    }
                }
            });

        var reportGenerator = new Mock<IReportGenerator>();
        reportGenerator.Setup(generator => generator.GenerateReport(It.IsAny<ValidationResult>())).Returns("# markdown");

        var reportRenderer = new Mock<IValidationReportRenderer>();
        reportRenderer.Setup(renderer => renderer.GenerateHtmlReport(It.IsAny<ValidationResult>(), It.IsAny<ReportingConfig>(), It.IsAny<bool>())).Returns("<html></html>");
        reportRenderer.Setup(renderer => renderer.GenerateSarifReport(It.IsAny<ValidationResult>())).Returns("{}");
        reportRenderer.Setup(renderer => renderer.GenerateJunitReport(It.IsAny<ValidationResult>())).Returns("<testsuites />");

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            reportGenerator.Object,
            reportRenderer.Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: new DirectoryInfo(outputRoot),
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory);

        outputRoot = Directory.GetDirectories(outputRoot).Should().ContainSingle().Subject;
        var jsonPath = Directory.GetFiles(outputRoot, "*-result.json").Should().ContainSingle().Subject;
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
        var performance = document.RootElement
            .GetProperty("measurements")
            .GetProperty("performanceTesting");

        performance.GetProperty("measurementsCaptured").GetBoolean().Should().BeFalse();
        performance.GetProperty("measurementStatus").GetString().Should().Be("Unavailable");
        performance.GetProperty("measurementReason").GetString().Should().Be("Performance probe attempted 20 request(s) but captured no timing samples because every request failed.");
    }

    [Fact]
    public async Task ExecuteAsync_WithOutputDirectory_ShouldPublishActualArtifactPathsToGitHubReporter()
    {
        var sessionContext = CreateSessionContext();
        var outputRoot = Path.Combine(Path.GetTempPath(), $"validate-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputRoot);
        _sessionRoots.Add(outputRoot);

        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult
            {
                StartTime = new DateTime(2026, 4, 21, 8, 35, 35, DateTimeKind.Utc),
                OverallStatus = ValidationStatus.Passed,
                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" },
                ValidationConfig = new McpValidatorConfiguration { Reporting = new ReportingConfig() }
            });

        var reportGenerator = new Mock<IReportGenerator>();
        reportGenerator.Setup(generator => generator.GenerateReport(It.IsAny<ValidationResult>())).Returns("# markdown");

        var reportRenderer = new Mock<IValidationReportRenderer>();
        reportRenderer.Setup(renderer => renderer.GenerateHtmlReport(It.IsAny<ValidationResult>(), It.IsAny<ReportingConfig>(), It.IsAny<bool>())).Returns("<html></html>");
        reportRenderer.Setup(renderer => renderer.GenerateSarifReport(It.IsAny<ValidationResult>())).Returns("{}");
        reportRenderer.Setup(renderer => renderer.GenerateJunitReport(It.IsAny<ValidationResult>())).Returns("<testsuites />");

        List<string>? publishedArtifactPaths = null;
        var gitHubReporter = new Mock<IGitHubActionsReporter>(MockBehavior.Loose);
        gitHubReporter
            .Setup(reporter => reporter.PublishValidationResult(It.IsAny<ValidationResult>(), It.IsAny<IEnumerable<string>?>()))
            .Callback<ValidationResult, IEnumerable<string>?>((_, artifactPaths) => publishedArtifactPaths = artifactPaths?.ToList());

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            reportGenerator.Object,
            reportRenderer.Object,
            gitHubReporter.Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: new DirectoryInfo(outputRoot),
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory);

        outputRoot = Directory.GetDirectories(outputRoot).Should().ContainSingle().Subject;
        var expectedArtifactPaths = Directory.GetFiles(outputRoot)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        publishedArtifactPaths.Should().NotBeNull();
        publishedArtifactPaths!
            .OrderBy(path => path, StringComparer.Ordinal)
            .Should()
            .Equal(expectedArtifactPaths);
    }

    [Fact]
    public async Task ExecuteAsync_WithClientProfiles_ShouldEvaluateCompatibilityAndPrintSummary()
    {
        var sessionContext = CreateSessionContext();
        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult
            {
                OverallStatus = ValidationStatus.Passed,
                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" },
                ValidationConfig = new McpValidatorConfiguration { Reporting = new ReportingConfig() },
                ToolValidation = new ToolTestResult
                {
                    Status = TestStatus.Passed,
                    ToolsDiscovered = 1,
                    ToolResults = new List<IndividualToolResult>
                    {
                        new() { ToolName = "search_docs", Status = TestStatus.Passed }
                    }
                }
            });

        ClientProfileOptions? capturedOptions = null;
        var clientProfileEvaluator = new Mock<IClientProfileEvaluator>();
        clientProfileEvaluator
            .Setup(evaluator => evaluator.Evaluate(It.IsAny<ValidationResult>(), It.IsAny<ClientProfileOptions?>()))
            .Callback<ValidationResult, ClientProfileOptions?>((_, options) => capturedOptions = options)
            .Returns(new ClientCompatibilityReport
            {
                RequestedProfiles = new List<string> { "claude-code" },
                Assessments = new List<ClientProfileAssessment>
                {
                    new()
                    {
                        ProfileId = "claude-code",
                        DisplayName = "Claude Code",
                        Status = ClientProfileCompatibilityStatus.Compatible,
                        Summary = "All applicable compatibility checks passed."
                    }
                }
            });

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            clientProfileEvaluator.Object,
            new Mock<IReportGenerator>(MockBehavior.Loose).Object,
            new Mock<IValidationReportRenderer>(MockBehavior.Loose).Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: null,
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory,
            clientProfiles: new[] { "claude-code" });

        capturedOptions.Should().NotBeNull();
        capturedOptions!.Profiles.Should().ContainSingle().Which.Should().Be("claude-code");
        consoleOutput.Verify(output => output.WriteSuccess(It.Is<string>(value => value.Contains("Claude Code", StringComparison.Ordinal))), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExecuteAsync_WithDryRun_ShouldNotContactTarget()
    {
        var sessionContext = CreateSessionContext();
        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>(MockBehavior.Strict);

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            new Mock<IReportGenerator>(MockBehavior.Loose).Object,
            new Mock<IValidationReportRenderer>(MockBehavior.Loose).Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: null,
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory,
            executionMode: null,
            dryRun: true);

        Environment.ExitCode.Should().Be(0);
        validatorService.Verify(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ProviderDryRun_ShouldEmitPlanWithoutTrustInputsOrTargetContact()
    {
        var validatorService = new Mock<IMcpValidatorService>(MockBehavior.Strict);
        var command = new ValidateCommand(
            validatorService.Object,
            new Mock<IConsoleOutputService>(MockBehavior.Loose).Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            new Mock<IReportGenerator>(MockBehavior.Loose).Object,
            new Mock<IValidationReportRenderer>(MockBehavior.Loose).Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            CreateSessionContext());

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: null,
            specProfile: null,
            configFile: null,
            verbose: false,
            assuranceProfile: "provider",
            dryRun: true);

        Environment.ExitCode.Should().Be(0);
        validatorService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExecuteAsync_DryRun_ShouldProjectFileCliProfileAndGovernanceOriginsWithoutValues()
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"origin-config-{Guid.NewGuid():N}.json");
        _tempFiles.Add(configPath);
        await File.WriteAllTextAsync(configPath,
            "{\"schemaVersion\":\"1.0.0\",\"server\":{\"endpoint\":\"https://1.1.1.1/mcp\",\"Headers\":{\"canary-header-key\":\"canary-header-value\"}},\"validation\":{\"categories\":{\"tools\":{\"TestToolExecution\":true}}}}");
        var realGovernance = new ExecutionGovernanceService();
        var governance = new Mock<IExecutionGovernanceService>();
        ExecutionPlan? capturedPlan = null;
        AuditManifest? capturedAudit = null;
        governance.Setup(service => service.BuildValidationPlan(It.IsAny<CliSessionContext>(), It.IsAny<McpValidatorConfiguration>(), It.IsAny<string?>()))
            .Returns((CliSessionContext session, McpValidatorConfiguration configuration, string? output) =>
                capturedPlan = realGovernance.BuildValidationPlan(session, configuration, output));
        governance.Setup(service => service.BuildAuditManifest(It.IsAny<ExecutionPlan>(), It.IsAny<ValidationResult?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<ModelEvaluationArtifact?>()))
            .Returns((ExecutionPlan plan, ValidationResult? result, IReadOnlyList<string> artifacts, ModelEvaluationArtifact? model) =>
                capturedAudit = realGovernance.BuildAuditManifest(plan, result, artifacts, model));
        var validator = new Mock<IMcpValidatorService>(MockBehavior.Strict);
        var transport = new Mock<IMcpHttpClient>(MockBehavior.Strict);
        var command = new ValidateCommand(validator.Object, new Mock<IConsoleOutputService>().Object,
            new Mock<IClientProfileEvaluator>().Object, new Mock<IReportGenerator>().Object,
            new Mock<IValidationReportRenderer>().Object, new Mock<IGitHubActionsReporter>().Object,
            NullLogger<ValidateCommand>.Instance, new Mock<INextStepAdvisor>().Object,
            governance.Object, new NoOpModelEvaluationExecutor(), new Mock<ISessionArtifactStore>().Object,
            transport.Object, CreateSessionContext());

        await command.ExecuteAsync(server: "https://1.1.1.1/mcp", outputDirectory: null,
            specProfile: "2025-11-25", configFile: new FileInfo(configPath), verbose: false, dryRun: true);

        Environment.ExitCode.Should().Be(0);
        capturedPlan.Should().NotBeNull();
        capturedAudit.Should().NotBeNull();
        var origins = capturedPlan!.ConfigurationSources!;
        var endpoint = origins.Single(origin => origin.Setting == "$.server.endpoint");
        endpoint.Source.Should().Be(ConfigurationSourceKind.CommandLine);
        endpoint.ReplacedSource.Should().Be(ConfigurationSourceKind.File);
        origins.Single(origin => origin.Setting == "$.server.Headers").Source.Should().Be(ConfigurationSourceKind.File);
        origins.Single(origin => origin.Setting == "$.validation.categories.tools.TestToolExecution")
            .Source.Should().Be(ConfigurationSourceKind.Governance);
        origins.Should().Contain(origin => origin.Source == ConfigurationSourceKind.Profile && origin.Pointer == "--mcpspec");
        origins.Should().Contain(origin => origin.Source == ConfigurationSourceKind.Default);
        JsonSerializer.Serialize(capturedAudit!.ConfigurationSources).Should().Be(JsonSerializer.Serialize(origins)).And.NotContain("canary");
        validator.VerifyNoOtherCalls();
        transport.VerifyNoOtherCalls();
        governance.Verify(service => service.ValidateTargetResolutionAsync(It.IsAny<ExecutionPlan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_WithModelEvaluationEnabled_ShouldEmitSeparateCompanionArtifact()
    {
        var sessionContext = CreateSessionContext();
        var outputRoot = Path.Combine(Path.GetTempPath(), $"validate-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputRoot);
        _sessionRoots.Add(outputRoot);

        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult
            {
                OverallStatus = ValidationStatus.Passed,
                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" },
                ValidationConfig = new McpValidatorConfiguration { Reporting = new ReportingConfig() },
                ToolValidation = new ToolTestResult
                {
                    AiReadinessFindings =
                    [
                        new()
                        {
                            RuleId = ValidationFindingRuleIds.AiReadinessVagueStringSchema,
                            Category = "AiReadiness",
                            Component = "search_docs",
                            Severity = ValidationFindingSeverity.Medium,
                            Summary = "Tool 'search_docs' exposes a vague freeform parameter.",
                            Metadata =
                            {
                                [AiReadinessEvidenceKinds.MetadataKey] = AiReadinessEvidenceKinds.DeterministicSchemaHeuristic
                            }
                        }
                    ]
                }
            });

        var reportGenerator = new Mock<IReportGenerator>();
        reportGenerator.Setup(generator => generator.GenerateReport(It.IsAny<ValidationResult>())).Returns("# markdown");

        var reportRenderer = new Mock<IValidationReportRenderer>();
        reportRenderer.Setup(renderer => renderer.GenerateHtmlReport(It.IsAny<ValidationResult>(), It.IsAny<ReportingConfig>(), It.IsAny<bool>())).Returns("<html></html>");
        reportRenderer.Setup(renderer => renderer.GenerateSarifReport(It.IsAny<ValidationResult>())).Returns("{}");
        reportRenderer.Setup(renderer => renderer.GenerateJunitReport(It.IsAny<ValidationResult>())).Returns("<testsuites />");

                var configPath = Path.Combine(Path.GetTempPath(), $"model-eval-{Guid.NewGuid():N}.json");
                _tempFiles.Add(configPath);
                await File.WriteAllTextAsync(
                        configPath,
                        """
                        {
                            "evaluation": {
                                "modelEvaluation": {
                                    "enabled": true,
                                    "provider": "builtin-rubric",
                                    "model": "builtin-rubric-v1",
                                    "promptSet": "baseline-v1"
                                }
                            }
                        }
                        """);

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            reportGenerator.Object,
            reportRenderer.Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: new DirectoryInfo(outputRoot),
            specProfile: null,
            configFile: new FileInfo(configPath),
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory,
            enableModelEval: true);

        outputRoot = Directory.GetDirectories(outputRoot).Should().ContainSingle().Subject;
        Directory.GetFiles(outputRoot, "*-model-evaluation.json").Should().ContainSingle();
        var modelEvaluationPath = Directory.GetFiles(outputRoot, "*-model-evaluation.json").Single();
        var modelEvaluationJson = await File.ReadAllTextAsync(modelEvaluationPath);
        using var modelEvaluationDocument = JsonDocument.Parse(modelEvaluationJson);
        modelEvaluationDocument.RootElement.GetProperty("documentType").GetString().Should().Be(ArtifactContracts.ModelEvaluationDocumentType);
        modelEvaluationDocument.RootElement.GetProperty("documentSchemaVersion").GetString().Should().Be(ArtifactContracts.ModelEvaluationSchemaVersion);
        var cost = modelEvaluationDocument.RootElement.GetProperty("cost");
        cost.GetProperty("inputTokens").GetInt64().Should().Be(0);
        cost.GetProperty("outputTokens").GetInt64().Should().Be(0);
        cost.GetProperty("amount").GetDecimal().Should().Be(0);
        modelEvaluationJson.Should().Contain("\"status\": \"completed\"");
        modelEvaluationJson.Should().Contain("\"relatedDeterministicFindings\"");
        modelEvaluationJson.Should().Contain(ValidationFindingRuleIds.AiReadinessVagueStringSchema);
        modelEvaluationJson.Should().Contain(AiReadinessEvidenceKinds.DeterministicSchemaHeuristic);
        var resultJsonPath = Directory.GetFiles(outputRoot, "*-result.json").Should().ContainSingle().Subject;
        var resultJson = await File.ReadAllTextAsync(resultJsonPath);
        resultJson.Should().NotContain("modelEvaluation");
    }

    [Fact]
    public async Task ExecuteAsync_WithModelEvaluationEnabledAndNoProvider_ShouldFailFast()
    {
        var sessionContext = CreateSessionContext();
        var outputRoot = Path.Combine(Path.GetTempPath(), $"validate-output-{Guid.NewGuid():N}");
        _sessionRoots.Add(outputRoot);
        var consoleOutput = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var validatorService = new Mock<IMcpValidatorService>();
        validatorService
            .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult
            {
                OverallStatus = ValidationStatus.Passed,
                ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" },
                ValidationConfig = new McpValidatorConfiguration { Reporting = new ReportingConfig() }
            });

        var command = new ValidateCommand(
            validatorService.Object,
            consoleOutput.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            new Mock<IReportGenerator>(MockBehavior.Loose).Object,
            new Mock<IValidationReportRenderer>(MockBehavior.Loose).Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            sessionContext);

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: new DirectoryInfo(outputRoot),
            specProfile: null,
            configFile: null,
            verbose: false,
            token: null,
            interactive: false,
            serverProfile: null,
            maxConcurrency: null,
            assuranceProfile: "inventory",
            policyMode: ValidationPolicyModes.Advisory,
            enableModelEval: true);

        Environment.ExitCode.Should().Be(64);
        consoleOutput.Verify(output => output.WriteError(It.Is<string>(message => message.Contains("no provider was configured", StringComparison.OrdinalIgnoreCase))), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExecuteAsync_WithSignedAttestation_ShouldVerifyCanonicalBytesWithoutPersistingPrivateKey()
    {
        var sessionContext = CreateSessionContext();
        var outputRoot = Path.Combine(Path.GetTempPath(), $"validate-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputRoot);
        _sessionRoots.Add(outputRoot);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKeyPem = key.ExportECPrivateKeyPem();
        var previousKey = Environment.GetEnvironmentVariable("MCPVAL_ATTESTATION_PRIVATE_KEY_PEM");
        Environment.SetEnvironmentVariable("MCPVAL_ATTESTATION_PRIVATE_KEY_PEM", privateKeyPem);

        try
        {
            var validatorService = new Mock<IMcpValidatorService>();
            validatorService
                .Setup(service => service.ValidateServerAsync(It.IsAny<McpValidatorConfiguration>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult
                {
                    ValidationId = "signed-validation",
                    OverallStatus = ValidationStatus.Passed,
                    ComplianceScore = 100,
                    ServerConfig = new McpServerConfig { Endpoint = "https://1.1.1.1/mcp", Transport = "http" },
                    ValidationConfig = new McpValidatorConfiguration(),
                    Run = new ValidationRunDocument
                    {
                        ValidationId = "signed-validation",
                        OperationalMetrics = new ValidationOperationalMetrics { RunCorrelationId = "service-run" }
                    }
                });
            var reportGenerator = new Mock<IReportGenerator>();
            reportGenerator.Setup(generator => generator.GenerateReport(It.IsAny<ValidationResult>())).Returns("report");
            var renderer = new Mock<IValidationReportRenderer>();
            renderer.Setup(value => value.GenerateHtmlReport(It.IsAny<ValidationResult>(), It.IsAny<ReportingConfig>(), It.IsAny<bool>())).Returns("<html></html>");
            renderer.Setup(value => value.GenerateSarifReport(It.IsAny<ValidationResult>())).Returns("{}");
            renderer.Setup(value => value.GenerateJunitReport(It.IsAny<ValidationResult>())).Returns("<testsuites />");
            var command = new ValidateCommand(
                validatorService.Object,
                new Mock<IConsoleOutputService>(MockBehavior.Loose).Object,
                new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
                reportGenerator.Object,
                renderer.Object,
                new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
                NullLogger<ValidateCommand>.Instance,
                new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
                new ExecutionGovernanceService(),
                new NoOpModelEvaluationExecutor(),
                new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
                new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
                sessionContext);

            await command.ExecuteAsync(
                server: "https://1.1.1.1/mcp",
                outputDirectory: new DirectoryInfo(outputRoot),
                specProfile: null,
                configFile: null,
                verbose: false,
                policyMode: ValidationPolicyModes.Advisory,
                assuranceProfile: "inventory",
                signAttestation: true);

            outputRoot = Directory.GetDirectories(outputRoot).Should().ContainSingle().Subject;
            var resultPath = Directory.GetFiles(outputRoot, "*-result.json").Should().ContainSingle().Subject;
            var attestationPath = Directory.GetFiles(outputRoot, "*-attestation.json").Should().ContainSingle().Subject;
            var attestation = JsonSerializer.Deserialize<ValidationAttestation>(
                await File.ReadAllTextAsync(attestationPath),
                ArtifactJsonOptions.Create(writeIndented: false, propertyNameCaseInsensitive: true));

            attestation.Should().NotBeNull();
            ValidationAttestationSigner.Verify(attestation!, await File.ReadAllBytesAsync(resultPath)).Should().BeTrue();
            using var resultDocument = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            var run = resultDocument.RootElement.GetProperty("run");
            run.GetProperty("operationalMetrics").GetProperty("runCorrelationId").GetString()
                .Should().Be(run.GetProperty("validationId").GetString());
            foreach (var artifactPath in Directory.GetFiles(outputRoot))
            {
                (await File.ReadAllTextAsync(artifactPath)).Should().NotContain(privateKeyPem);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("MCPVAL_ATTESTATION_PRIVATE_KEY_PEM", previousKey);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ProviderWithoutTrustInputs_ShouldFailBeforeTargetContact()
    {
        var validatorService = new Mock<IMcpValidatorService>(MockBehavior.Strict);
        var console = new Mock<IConsoleOutputService>(MockBehavior.Loose);
        var command = new ValidateCommand(
            validatorService.Object,
            console.Object,
            new Mock<IClientProfileEvaluator>(MockBehavior.Loose).Object,
            new Mock<IReportGenerator>(MockBehavior.Loose).Object,
            new Mock<IValidationReportRenderer>(MockBehavior.Loose).Object,
            new Mock<IGitHubActionsReporter>(MockBehavior.Loose).Object,
            NullLogger<ValidateCommand>.Instance,
            new Mock<INextStepAdvisor>(MockBehavior.Loose).Object,
            new ExecutionGovernanceService(),
            new NoOpModelEvaluationExecutor(),
            new Mock<ISessionArtifactStore>(MockBehavior.Loose).Object,
            new Mock<IMcpHttpClient>(MockBehavior.Loose).Object,
            CreateSessionContext());

        await command.ExecuteAsync(
            server: "https://1.1.1.1/mcp",
            outputDirectory: null,
            specProfile: null,
            configFile: null,
            verbose: false,
            assuranceProfile: "provider");

        Environment.ExitCode.Should().Be(64);
        validatorService.VerifyNoOtherCalls();
        console.Verify(output => output.WriteError(It.Is<string>(message => message.Contains("requires --sign-attestation", StringComparison.Ordinal))), Times.Once());
    }

    [Fact]
    public void ComputeProviderExecutionPlanDigest_ShouldIgnoreSessionIdentityAndBindAuthority()
    {
        var first = CreateProviderPlan("session-a", ExecutionMode.Standard, 20);
        var sameAuthority = CreateProviderPlan("session-b", ExecutionMode.Standard, 20);
        var changedAuthority = CreateProviderPlan("session-a", ExecutionMode.Elevated, 21);

        ValidateCommand.ComputeProviderExecutionPlanDigest(first)
            .Should().Be(ValidateCommand.ComputeProviderExecutionPlanDigest(sameAuthority));
        ValidateCommand.ComputeProviderExecutionPlanDigest(first)
            .Should().NotBe(ValidateCommand.ComputeProviderExecutionPlanDigest(changedAuthority));
    }

    [Fact]
    public void BuildCurrentProviderRunReceipt_ShouldBindIndependentAssessmentsAndClaims()
    {
        var result = new ValidationResult
        {
            ValidationId = "current-run",
            StartTime = new DateTime(2026, 11, 5, 11, 59, 0, DateTimeKind.Utc),
            Assurance = new AssuranceEvaluation
            {
                Profile = AssuranceProfileCatalog.Provider,
                Claims =
                [
                    new AssuranceClaim
                    {
                        ClaimId = "claim:review",
                        Subject = "tool",
                        Dimension = AssuranceDimension.Security,
                        RequirementLevel = AssuranceRequirementLevel.SecurityControl,
                        Authority = AssuranceAuthority.Heuristic,
                        Source = new AssuranceSourceReference { Revision = "test" },
                        Outcome = AssuranceClaimOutcome.ReviewRequired,
                        Summary = "Review."
                    }
                ],
                Assessments = new AssuranceAssessmentSet
                {
                    CoreConformance = new CoreConformanceAssessment { Status = CoreConformanceStatus.Conformant },
                    SecurityAssurance = new SecurityAssuranceAssessment { Status = SecurityAssuranceStatus.Verified },
                    OperationalReadiness = new OperationalReadinessAssessment { Status = OperationalReadinessStatus.Ready }
                },
                CertificateEligibility = new CertificateEligibilityAssessment
                {
                    ProfileId = "provider",
                    Status = CertificateEligibilityStatus.ReviewRequired
                }
            }
        };

        var receipt = ValidateCommand.BuildCurrentProviderRunReceipt(
            result,
            new string('e', 64),
            new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));

        receipt.RunId.Should().Be("current-run");
        receipt.ResultSha256.Should().MatchRegex("^[a-f0-9]{64}$");
        receipt.NonSuccessClaimIds.Should().Equal("claim:review");
        receipt.CoreConformance.Should().Be(CoreConformanceStatus.Conformant);
    }

    private static ExecutionPlan CreateProviderPlan(string sessionId, ExecutionMode mode, int maxRequests) => new()
    {
        SessionId = sessionId,
        TargetDigest = new string('a', 64),
        Transport = "http",
        ResolvedSchemaVersion = "2026-07-28",
        ProtocolEra = McpProtocolEra.Modern,
        ExecutionMode = mode,
        MaxRequests = maxRequests,
        MaxConcurrency = 2,
        TimeoutSeconds = 30,
        MaxResponseBytes = 1024,
        AllowedHosts = ["example.test"],
        AllowedOrigins = ["https://example.test"],
        PlannedChecks = ["security", "protocol"]
    };

    private CliSessionContext CreateSessionContext()
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), sessionId);
        var state = Path.Combine(root, "state");
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(state);
        Directory.CreateDirectory(logs);
        _sessionRoots.Add(root);
        return new CliSessionContext(sessionId, root, state, logs, Path.Combine(logs, "session.log"));
    }

    public void Dispose()
    {
        Environment.ExitCode = _originalExitCode;
        foreach (var tempFile in _tempFiles)
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }

        foreach (var root in _sessionRoots)
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}