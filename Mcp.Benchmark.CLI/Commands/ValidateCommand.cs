using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcp.Benchmark.CLI.Abstractions;
using Mcp.Benchmark.ClientProfiles;
using Mcp.Benchmark.CLI.Exceptions;
using Mcp.Benchmark.CLI.Models;
using Mcp.Benchmark.CLI.Services;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Resources;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Core.Utilities;
using Microsoft.Extensions.Logging;
using Mcp.Benchmark.CLI.Utilities;
using Mcp.Benchmark.CLI.Utilities.Logging;
using static Mcp.Benchmark.CLI.Utilities.StructuredCommandOutput;

namespace Mcp.Benchmark.CLI;

/// <summary>
/// Command handler for comprehensive MCP server validation operations.
/// Orchestrates execution of protocol, tools, security, performance and other tests
/// and produces human-friendly console output plus optional Markdown reports.
/// </summary>
public class ValidateCommand
{
    private readonly IMcpValidatorService _validatorService;
    private readonly IConsoleOutputService _consoleOutput;
    private readonly IClientProfileEvaluator _clientProfileEvaluator;
    private readonly IReportGenerator _reportGenerator;
    private readonly IValidationReportRenderer _reportRenderer;
    private readonly IGitHubActionsReporter _gitHubActionsReporter;
    private readonly ILogger<ValidateCommand> _logger;
    private readonly INextStepAdvisor _nextStepAdvisor;
    private readonly IExecutionGovernanceService _executionGovernanceService;
    private readonly IModelEvaluationExecutor _modelEvaluationExecutor;
    private readonly ISessionArtifactStore _artifactStore;
    private readonly IMcpHttpClient _httpClient;
    private readonly CliSessionContext _sessionContext;
    private readonly IOfficialConformanceEvidenceImporter _officialConformanceEvidenceImporter;
    private readonly TimeProvider _timeProvider;
    private readonly IOfficialConformanceCollector _conformanceCollector;

    public ValidateCommand(
        IMcpValidatorService validatorService,
        IConsoleOutputService consoleOutput,
        IClientProfileEvaluator clientProfileEvaluator,
        IReportGenerator reportGenerator,
        IValidationReportRenderer reportRenderer,
        IGitHubActionsReporter gitHubActionsReporter,
        ILogger<ValidateCommand> logger,
        INextStepAdvisor nextStepAdvisor,
        IExecutionGovernanceService executionGovernanceService,
        IModelEvaluationExecutor modelEvaluationExecutor,
        ISessionArtifactStore artifactStore,
        IMcpHttpClient httpClient,
        CliSessionContext sessionContext,
        IOfficialConformanceEvidenceImporter? officialConformanceEvidenceImporter = null,
        TimeProvider? timeProvider = null,
        IOfficialConformanceCollector? conformanceCollector = null)
    {
        _validatorService = validatorService ?? throw new ArgumentNullException(nameof(validatorService));
        _consoleOutput = consoleOutput ?? throw new ArgumentNullException(nameof(consoleOutput));
        _clientProfileEvaluator = clientProfileEvaluator ?? throw new ArgumentNullException(nameof(clientProfileEvaluator));
        _reportGenerator = reportGenerator ?? throw new ArgumentNullException(nameof(reportGenerator));
        _reportRenderer = reportRenderer ?? throw new ArgumentNullException(nameof(reportRenderer));
        _gitHubActionsReporter = gitHubActionsReporter ?? throw new ArgumentNullException(nameof(gitHubActionsReporter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _nextStepAdvisor = nextStepAdvisor ?? throw new ArgumentNullException(nameof(nextStepAdvisor));
        _executionGovernanceService = executionGovernanceService ?? throw new ArgumentNullException(nameof(executionGovernanceService));
        _modelEvaluationExecutor = modelEvaluationExecutor ?? throw new ArgumentNullException(nameof(modelEvaluationExecutor));
        _artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _sessionContext = sessionContext ?? throw new ArgumentNullException(nameof(sessionContext));
        _officialConformanceEvidenceImporter = officialConformanceEvidenceImporter ?? UnavailableOfficialConformanceEvidenceImporter.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _conformanceCollector = conformanceCollector ?? new OfficialConformanceCollector();
    }

    private sealed class UnavailableOfficialConformanceEvidenceImporter : IOfficialConformanceEvidenceImporter
    {
        public static UnavailableOfficialConformanceEvidenceImporter Instance { get; } = new();

        public OfficialConformanceImportResult Import(string json, OfficialConformanceImportContext? context = null) =>
            throw new InvalidOperationException("Official conformance evidence importer is not configured for this host.");
    }

    /// <summary>
    /// Executes the validation command with the specified parameters.
    /// This is invoked by Program.cs when the `validate` subcommand is used.
    /// </summary>
    public async Task ExecuteAsync(
        string server,
        DirectoryInfo? outputDirectory,
        string? specProfile,
        FileInfo? configFile,
        bool verbose,
        string? token = null,
        bool interactive = false,
        string? serverProfile = null,
        int? maxConcurrency = null,
        string? policyMode = null,
        string? assuranceProfile = null,
        string[]? clientProfiles = null,
        string? reportDetail = null,
        string? executionMode = null,
        bool? dryRun = null,
        string[]? allowedHosts = null,
        bool? allowPrivateAddresses = null,
        int? maxRequests = null,
        int? timeoutSeconds = null,
        string? persistenceMode = null,
        string? redactLevel = null,
        string? traceMode = null,
        bool? confirmElevatedRisk = null,
        bool? enableModelEval = null,
        string? contentSafetyContext = null,
        string[]? allowedOrigins = null,
        string? protocolEra = null,
        FileInfo? baselineFile = null,
        bool? regressionOnly = null,
        string? outputFormat = null,
        bool? signAttestation = null,
        FileInfo? conformanceResultsFile = null,
        string[]? extensionIds = null,
        FileInfo? providerHarnessFile = null,
        FileInfo? providerAuthorizationKeyFile = null,
        CancellationToken cancellationToken = default,
        FileInfo? identityBaselineFile = null,
        string? validationId = null,
        FileInfo? collectConformanceFile = null)
    {
        var structuredOutput = string.Equals(outputFormat, "json", StringComparison.OrdinalIgnoreCase);
        _consoleOutput.SetVerbose(verbose);
        _consoleOutput.SetStructuredOutput(structuredOutput);
        _nextStepAdvisor.Reset();
        McpValidatorConfiguration? configuration = null;
        var targetEndpoint = server;
        ExecutionPlan? collectionExecutionPlan = null;
        var collectionArtifactsPublished = false;

        try
        {
            if (collectConformanceFile != null && conformanceResultsFile != null)
                throw new CliUsageException("--collect-conformance and --conformance-results are mutually exclusive.");
            if (string.IsNullOrWhiteSpace(server) && (configFile == null || !configFile.Exists))
            {
                throw new CliUsageException("Server endpoint or configuration file must be provided.");
            }

            if (verbose)
            {
                _consoleOutput.WriteInfo($"Starting MCP server validation for: {server}");
            }

            // Load and normalize configuration
            var profileOverride = ParseServerProfile(serverProfile);
            var contentSafetyContextOverride = ParseContentSafetyContextProfile(contentSafetyContext);
            var sources = new ConfigurationSourceTracker();
            configuration = await LoadConfigurationAsync(server, specProfile, configFile, profileOverride, contentSafetyContextOverride, sources, cancellationToken);
            configuration.Server.ProtocolEra = CommandConnectionHelper.ParseProtocolEra(protocolEra) ?? configuration.Server.ProtocolEra;
            if (!string.IsNullOrWhiteSpace(protocolEra)) sources.RecordCommandLine(value => value.Server.ProtocolEra, "--protocol-era");
            ApplyPolicyOverride(configuration, policyMode, sources);
            ApplyAssuranceOverride(configuration, assuranceProfile, sources);
            ApplyClientProfileOverride(configuration, clientProfiles, sources);
            ApplyExtensionOverride(configuration, extensionIds, sources);
            ApplyReportingOverrides(configuration, reportDetail, sources);
            ExecutionPolicyOverrides.Apply(
                configuration,
                maxConcurrency,
                executionMode,
                dryRun,
                allowedHosts,
                allowPrivateAddresses,
                maxRequests,
                timeoutSeconds,
                persistenceMode,
                redactLevel,
                traceMode,
                confirmElevatedRisk,
                enableModelEval,
                allowedOrigins,
                sources);
            configuration.Execution ??= new ExecutionPolicy();
            ApplyTestExecutionOverrides(configuration, configuration.Execution.MaxConcurrency, sources);
            var comprehensiveErrors = ComprehensiveAssessmentRequirements.GetPreflightErrors(configuration, conformanceResultsFile != null || collectConformanceFile != null, configuration.Execution.DryRun);
            if (comprehensiveErrors.Count > 0)
                throw new CliUsageException(string.Join(" ", comprehensiveErrors));
            if (configuration.Assurance.Profile == AssuranceProfileCatalog.Comprehensive.ProfileId && !configuration.Execution.DryRun &&
                _validatorService is not ICorrelatedMcpValidatorService)
                throw new CliUsageException("Comprehensive assessment requires a validator service supporting immutable admitted run requests.");
            targetEndpoint = configuration.Server.Endpoint ?? targetEndpoint;
            var effectiveProfile = configuration.Server.Profile;

            if (profileOverride.HasValue)
            {
                effectiveProfile = profileOverride.Value;
            }

            var effectiveContentSafetyContext = ContentSafetyAnalysisContext.FromServerConfig(configuration.Server).Profile;

            // Surface effective access profile and spec profile to the user
            var activeSpecProfile = string.IsNullOrWhiteSpace(configuration.Reporting.SpecProfile)
                ? "default (latest)"
                : configuration.Reporting.SpecProfile;
            _consoleOutput.WriteInfo($"Access profile: {effectiveProfile}; risk context: {effectiveContentSafetyContext}; MCP spec profile: {activeSpecProfile}");

            EnsureAuthenticationPrerequisites(effectiveProfile, configuration, token, interactive, targetEndpoint);

            // Apply authentication overrides from CLI if provided
            CommandConnectionHelper.ApplyAuthenticationOverrides(configuration.Server, token, interactive, sources);

            // Apply output directory override if specified
            if (outputDirectory != null)
            {
                configuration.Reporting.OutputDirectory = outputDirectory.FullName;
                sources.RecordCommandLine(value => value.Reporting.OutputDirectory, "--output");
            }
            if (signAttestation.HasValue)
            {
                configuration.Reporting.SignAttestation = signAttestation.Value;
                sources.RecordCommandLine(value => value.Reporting.SignAttestation, "--sign-attestation");
            }
            if (regressionOnly.HasValue)
            {
                configuration.Policy.RegressionOnly = regressionOnly.Value;
                sources.RecordCommandLine(value => value.Policy.RegressionOnly, "--regression-only");
            }

            var explicitOutputDirectory = ResolveExplicitOutputDirectory(outputDirectory, configuration);
            var providerAssuranceRequested = string.Equals(
                configuration.Assurance.Profile,
                AssuranceProfileCatalog.Provider.ProfileId,
                StringComparison.Ordinal);
            var providerActiveExecution = providerAssuranceRequested && configuration.Execution.DryRun != true;
            var attestationReady = false;
            if (configuration.Reporting.SignAttestation)
            {
                if (string.IsNullOrWhiteSpace(explicitOutputDirectory))
                {
                    throw new CliUsageException("Signed attestations require an explicit output directory.");
                }
                var privateKeyPem = Environment.GetEnvironmentVariable("MCPVAL_ATTESTATION_PRIVATE_KEY_PEM");
                if (string.IsNullOrWhiteSpace(privateKeyPem))
                {
                    throw new CliUsageException("Signed attestations require MCPVAL_ATTESTATION_PRIVATE_KEY_PEM.");
                }
                try
                {
                    ValidationAttestationSigner.ValidatePrivateKey(privateKeyPem);
                    attestationReady = true;
                }
                catch (Exception exception) when (exception is ArgumentException or CryptographicException)
                {
                    throw new CliUsageException($"Attestation private key is invalid: {exception.Message}");
                }
            }

            if (providerActiveExecution && !configuration.Reporting.SignAttestation)
                throw new CliUsageException("Provider assurance requires --sign-attestation and an explicit output directory.");
            if (providerActiveExecution && (providerHarnessFile == null || providerAuthorizationKeyFile == null))
                throw new CliUsageException("Provider assurance requires --provider-harness and --provider-authorization-key.");
            if (!providerAssuranceRequested && (providerHarnessFile != null || providerAuthorizationKeyFile != null))
                throw new CliUsageException("Provider harness inputs are accepted only with --assurance provider.");
            if (providerAssuranceRequested && (providerHarnessFile == null) != (providerAuthorizationKeyFile == null))
                throw new CliUsageException("Provider harness and authorization key must be supplied together.");

            _sessionContext.ApplyExecutionPolicy(configuration.Execution);
            var executionPlan = _executionGovernanceService.BuildValidationPlan(_sessionContext, configuration, explicitOutputDirectory);
            if (validationId != null && !ControlledEvidenceAdmission.IsValidIdentifier(validationId))
                throw new CliUsageException("The reserved validation ID is invalid.");
            executionPlan.ValidationId = validationId ?? _sessionContext.SessionId;
            executionPlan.ConfigurationSources = sources.Snapshot(configuration);
            if (executionPlan.DryRun)
            {
                var preparationErrors = ComprehensiveAssessmentRequirements.GetPreflightErrors(configuration,
                    conformanceResultsFile != null || collectConformanceFile != null,
                    planningOnly: true, describeExecutionRequirements: true).ToList();
                if (configuration.Assurance.Profile == AssuranceProfileCatalog.Comprehensive.ProfileId && identityBaselineFile == null)
                    preparationErrors.Add("Comprehensive assessment requires independently observed signed identity evidence; no identity baseline was supplied.");
                executionPlan.PreparationErrors = preparationErrors;
            }
            if (!executionPlan.IsValid)
            {
                throw new CliUsageException(BuildExecutionErrorMessage(executionPlan.ValidationErrors));
            }
            var collectionConfig = collectConformanceFile == null ? null :
                await ConformanceCollectionAdmission.PrepareAsync(collectConformanceFile, executionPlan, configuration, cancellationToken);
            executionPlan.ProviderExecutionPlanSha256 = ComputeProviderExecutionPlanDigest(executionPlan);

            var conformanceEvidenceJson = await LoadOfficialConformanceEvidenceAsync(
                conformanceResultsFile,
                cancellationToken,
                configuration.Assurance.Profile == AssuranceProfileCatalog.Comprehensive.ProfileId && !configuration.Execution.DryRun
                    ? new OfficialConformanceImportContext
                    {
                        ExpectedValidationId = executionPlan.ValidationId,
                        ExpectedTargetIdentitySha256 = executionPlan.TargetDigest,
                        ExpectedProtocolVersion = executionPlan.ResolvedSchemaVersion
                    } : null).ConfigureAwait(false);
            var baselineResult = baselineFile == null ? null : await LoadBaselineAsync(baselineFile, cancellationToken).ConfigureAwait(false);
            ControlledIdentitySecurityRequirement? identityControls = null;
            if (identityBaselineFile != null)
            {
                identityControls = await BoundedArtifactReader.ReadIdentityBaselineAsync(identityBaselineFile, cancellationToken).ConfigureAwait(false);
                try
                {
                    ControlledIdentitySecurityBaseline.VerifyRequirement(identityControls, executionPlan.ValidationId,
                        executionPlan.TargetDigest, DateTimeOffset.UtcNow, cancellationToken);
                    if (!ControlledIdentitySecurityBaseline.HasCompleteSelection(identityControls))
                        throw new InvalidDataException("The selected baseline does not identify all required control cases.");
                }
                catch (Exception exception) when (exception is InvalidDataException or ArgumentException)
                {
                    throw new CliUsageException("The selected signed identity baseline could not be admitted.", exception);
                }
            }
            if (!configuration.Execution.DryRun && configuration.Assurance.Profile == AssuranceProfileCatalog.Comprehensive.ProfileId && identityControls == null)
                throw new CliUsageException("Comprehensive assessment requires --identity-baseline with the selected signed security controls.");
            if (identityControls != null && _validatorService is not ICorrelatedMcpValidatorService)
                throw new CliUsageException("Identity baseline admission requires correlated validation execution.");
            ProviderHarnessManifest? providerHarnessManifest = null;
            ProviderAuthorizationVerification? providerAuthorizationVerification = null;
            ProviderHarnessAssessment? providerHarnessAssessment = null;
            var providerExecutionPlanDigest = executionPlan.ProviderExecutionPlanSha256;
            if (providerHarnessFile != null && providerAuthorizationKeyFile != null)
            {
                providerHarnessManifest = await BoundedArtifactReader.ReadProviderHarnessAsync(
                    providerHarnessFile!,
                    cancellationToken).ConfigureAwait(false);
                var trustedPublicKey = await BoundedArtifactReader.ReadTextAsync(
                    providerAuthorizationKeyFile!,
                    BoundedArtifactReader.MaximumPublicKeyBytes,
                    cancellationToken).ConfigureAwait(false);
                providerAuthorizationVerification = ProviderAuthorizationVerifier.Verify(
                    providerHarnessManifest,
                    trustedPublicKey);
                providerHarnessAssessment = ProviderHarnessEvaluator.Evaluate(
                    providerHarnessManifest,
                    providerAuthorizationVerification,
                    executionPlan.TargetDigest,
                    executionPlan.ResolvedSchemaVersion,
                    providerExecutionPlanDigest,
                    configuration.Execution.Mode,
                    DateTimeOffset.UtcNow,
                    executionPlan.PlannedChecks);
                if (providerHarnessAssessment.Status == ProviderHarnessStatus.Invalid)
                {
                    throw new CliUsageException(
                        "Provider harness verification failed: " + string.Join(" ", providerHarnessAssessment.Reasons));
                }
            }

            if (!structuredOutput)
            {
                DisplayExecutionPlan(executionPlan);
            }
            _consoleOutput.DisplayConfigurationStatus(configFile?.FullName, configFile?.Exists ?? false);

            if (executionPlan.DryRun)
            {
                var dryRunAuditManifest = _executionGovernanceService.BuildAuditManifest(
                    executionPlan,
                    result: null,
                    artifactPaths: Array.Empty<string>(),
                    modelEvaluationArtifact: null);
                var dryRunArtifactPaths = await PersistOperationalArtifactsAsync(explicitOutputDirectory, executionPlan, dryRunAuditManifest, modelEvaluationArtifact: null);

                if (dryRunArtifactPaths.Count > 0)
                {
                    _consoleOutput.WriteSuccess($"Operational artifacts generated: {string.Join(", ", dryRunArtifactPaths)}");
                }

                _consoleOutput.WriteSuccess("Dry run complete. No requests were sent.");
                Environment.ExitCode = 0;
                if (structuredOutput)
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(
                        new CliResultEnvelope { CommandName = "validate", ExitCode = 0, Result = executionPlan },
                        ArtifactJsonOptions.Create(writeIndented: false)));
                }
                return;
            }

            var deadlineMinutes = executionPlan.GlobalTimeoutMinutes
                ?? throw new InvalidOperationException("Validation execution plan is missing the configured total-run deadline.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(deadlineMinutes), _timeProvider);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            using var dispatchBoundary = ValidationDispatchBoundary.Begin(cancellationToken, DateTimeOffset.UtcNow.AddMinutes(deadlineMinutes));
            if (collectionConfig != null) collectionExecutionPlan = executionPlan;
            using var invocationScope = ValidationInvocationScope.BeginRun(configuration.Validation.Categories);
            using var preparedAssessmentJournal = configuration.Validation.Categories.ToolTesting.AssessmentPlan == null
                ? null
                : _executionGovernanceService.PrepareAssessmentJournal(configuration.Validation.Categories.ToolTesting, configuration.Server)
                    ?? throw new CliUsageException("Saved assessment requires prepared private recovery storage before target contact.");
            var targetResolutionErrors = await _executionGovernanceService.ValidateTargetResolutionAsync(executionPlan, cts.Token);
            if (targetResolutionErrors.Count > 0)
            {
                throw new CliUsageException(BuildExecutionErrorMessage(targetResolutionErrors));
            }

            if (collectionConfig != null)
            {
                var collected = await _conformanceCollector.CollectAsync(
                    new ConformanceCollectionRequest(collectionConfig, explicitOutputDirectory!), cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                var imported = _officialConformanceEvidenceImporter.Import(collected.EvidenceJson,
                    new OfficialConformanceImportContext
                    {
                        ExpectedValidationId = executionPlan.ValidationId,
                        ExpectedTargetIdentitySha256 = executionPlan.TargetDigest,
                        ExpectedProtocolVersion = executionPlan.ResolvedSchemaVersion
                    });
                var adapter = imported.Assessment.Adapter;
                var split = executionPlan.ConformanceCollection!;
                if (adapter == null || adapter.ValidationId != executionPlan.ValidationId ||
                    imported.Assessment.Target.IdentitySha256 != executionPlan.TargetDigest ||
                    imported.Assessment.Target.ProtocolVersion != executionPlan.ResolvedSchemaVersion ||
                    adapter.Limits.MaxRequests != split.EffectiveExternalRequestBudget ||
                    adapter.Limits.MaxConcurrency != collectionConfig.Limits["maxConcurrency"] ||
                    adapter.Limits.MaxResponseBytes != collectionConfig.Limits["maxResponseBytes"] ||
                    adapter.Limits.MaxOutputBytes != collectionConfig.Limits["maxOutputBytes"] ||
                    adapter.Limits.MaxEvidenceBytes != collectionConfig.Limits["maxEvidenceBytes"] ||
                    adapter.Limits.ScenarioTimeoutMs != collectionConfig.Limits["scenarioTimeoutMs"] ||
                    adapter.Limits.RunTimeoutMs != collectionConfig.Limits["runTimeoutMs"] ||
                    adapter.Observed.Requests < 0 || adapter.Observed.Requests > split.EffectiveExternalRequestBudget ||
                    !adapter.ScenarioAuth.SequenceEqual(collectionConfig.ScenarioAuth))
                    throw new CliUsageException("Collected conformance evidence does not match the admitted target, run, intentions, or request budget.");
                split.AcceptedEvidenceJson = collected.EvidenceJson;
                split.ExternalObserved = adapter.Observed;
                split.CollectorExitCode = collected.ExitCode;
                split.RecommendedExitCode = collected.ExitCode != 0 || imported.Assessment.Failed > 0
                    ? AssuranceExitCodeMapper.Failed
                    : imported.Assessment.RunState != OfficialConformanceRunState.Completed ||
                      imported.Assessment.VerificationStatus != OfficialConformanceVerificationStatus.Verified
                        ? AssuranceExitCodeMapper.Incomplete : AssuranceExitCodeMapper.Satisfied;
                split.EffectiveNativeRequestBudget = checked(executionPlan.MaxRequests - (int)adapter.Observed.Requests);
                if (split.EffectiveNativeRequestBudget < 1)
                    throw new CliUsageException("External collection exhausted the reserved native request budget.");
                configuration.Execution.MaxRequests = split.EffectiveNativeRequestBudget.Value;
                conformanceEvidenceJson = collected.EvidenceJson;
            }

            var transportExecutionPolicy = configuration.Execution.Clone();
            transportExecutionPolicy.AllowedHosts = executionPlan.AllowedHosts.ToList();
            transportExecutionPolicy.AllowedOrigins = executionPlan.AllowedOrigins.ToList();
            _httpClient.ConfigureExecutionPolicy(transportExecutionPolicy);
            if (!string.Equals(configuration.Server.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
                _httpClient.ConfigureHttpDiscoveryRetries(configuration.TestExecution.RetryAttempts, configuration.TestExecution.RetryDelayMs);
            configuration.Server.ProtocolVersion = executionPlan.ResolvedSchemaVersion;

            await _httpClient.StartSessionAsync(configuration.Server.Endpoint!, configuration.Server.Environment, cts.Token);

            _consoleOutput.ShowProgress(ValidationMessages.Progress.Initializing);

            var requestId = executionPlan.ValidationId;
            var request = conformanceEvidenceJson == null ? ValidationRunRequest.Capture(configuration, requestId)
                : ValidationRunRequest.CaptureWithConformance(configuration, conformanceEvidenceJson, requestId);
            if (identityControls != null) request = request.WithIdentityControls(identityControls);
            var result = _validatorService is ICorrelatedMcpValidatorService correlatedValidatorService
                ? await correlatedValidatorService.ValidateServerAsync(request, cts.Token)
                : await _validatorService.ValidateServerAsync(configuration, cts.Token);
            if (result.ValidationId != requestId)
            {
                result.ValidationId = requestId;
                if (result.Run.OperationalMetrics != null)
                {
                    result.Run.OperationalMetrics.RunCorrelationId = result.ValidationId;
                }
            }
            try
            {
                result.ClientCompatibility = _clientProfileEvaluator.Evaluate(result, configuration.ClientProfiles);
            }
            catch (ArgumentException ex)
            {
                throw new CliUsageException(ex.Message);
            }
            if (conformanceEvidenceJson != null &&
                (_validatorService is not ICorrelatedMcpValidatorService || result.Assessments.OfficialConformance == null))
            {
                AttachOfficialConformanceEvidence(
                    result,
                    conformanceEvidenceJson,
                    executionPlan.TargetDigest,
                    result.ProtocolVersion ?? executionPlan.ResolvedSchemaVersion,
                    collectionConfig == null ? null : executionPlan.ValidationId);
            }

            var assuranceProfileManifest = AssuranceProfileCatalog.Resolve(configuration.Assurance.Profile);
            var certificationTime = ValidationAssessmentClock.GetTimestamp(result);
            var suppressionAssessment = ValidationPolicyEvaluator.AssessSuppressions(
                configuration.Policy,
                certificationTime);
            var preliminaryContext = new AssuranceEvaluationContext
            {
                ExecutionMode = configuration.Execution.Mode,
                HasSignedAttestation = attestationReady,
                RequiredExtensionIds = configuration.Validation.Extensions,
                ActiveWaiverCount = suppressionAssessment.ActiveCount,
                InvalidWaiverCount = suppressionAssessment.InvalidSuppressions.Count
            };
            result.Assurance = AssuranceAssessmentEngine.Evaluate(
                result,
                assuranceProfileManifest,
                preliminaryContext);

            if (providerHarnessManifest != null && providerAuthorizationVerification != null)
            {
                providerHarnessAssessment = ProviderHarnessEvaluator.Evaluate(
                    providerHarnessManifest,
                    providerAuthorizationVerification,
                    executionPlan.TargetDigest,
                    executionPlan.ResolvedSchemaVersion,
                    providerExecutionPlanDigest,
                    configuration.Execution.Mode,
                    certificationTime,
                    executionPlan.PlannedChecks,
                    BuildCurrentProviderRunReceipt(result, providerExecutionPlanDigest, certificationTime));
            }

            result.Assurance = AssuranceAssessmentEngine.Evaluate(
                result,
                assuranceProfileManifest,
                new AssuranceEvaluationContext
                {
                    ExecutionMode = configuration.Execution.Mode,
                    HasSignedAttestation = attestationReady,
                    ProviderHarness = providerHarnessAssessment,
                    RequiredExtensionIds = configuration.Validation.Extensions,
                    ActiveWaiverCount = suppressionAssessment.ActiveCount,
                    InvalidWaiverCount = suppressionAssessment.InvalidSuppressions.Count
                });

            result.Run.TargetIdentitySha256 = executionPlan.TargetDigest;
            result.Run.AssessmentScopeSha256 = ValidationComparisonIdentity.ComputeScopeDigest(configuration);
            if (baselineResult != null)
            {
                result.BaselineComparison = ValidationBaselineEvaluator.Compare(
                    baselineResult,
                    result);
            }
            result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, configuration.Policy);

            result.Run.ExecutionPlanSha256 = providerExecutionPlanDigest;
            result.Run.ExecutionMode = configuration.Execution.Mode;
            result.Run.PlannedChecks = executionPlan.PlannedChecks.ToArray();

            result.ValidationConfig = configuration.CloneWithoutSecrets();

            var safeConfig = configuration.CloneWithoutSecrets();
            var safeResult = result.CloneWithoutSecrets();
            ModelEvaluationArtifact? modelEvaluationArtifact = null;
                var modelEvaluationPolicy = configuration.Evaluation?.ModelEvaluation;

                if (modelEvaluationPolicy?.Enabled == true)
            {
                modelEvaluationArtifact = await _modelEvaluationExecutor.ExecuteAsync(
                    BuildModelEvaluationInput(safeResult),
                    executionPlan,
                    modelEvaluationPolicy,
                    cts.Token);
            }

            // Display main results; verbose turns on additional console output via ConsoleOutputService
            _consoleOutput.DisplayValidationResults(result, showDetails: verbose);
            DisplayAssuranceOutcome(result.Assurance);
            DisplayPolicyOutcome(result.PolicyOutcome);
            DisplayClientCompatibility(result.ClientCompatibility);

            PersistSessionArtifact(safeConfig, safeResult, verbose);

            IReadOnlyList<string> artifactPaths = Array.Empty<string>();

            if (result.PolicyOutcome is { Passed: false } || result.OverallStatus != ValidationStatus.Passed)
            {
                _consoleOutput.WriteSessionLogHint("Validation log");
                _nextStepAdvisor.SuggestSessionLogReview("Validation log");
            }

            _nextStepAdvisor.SuggestSpecProfiles(
                configuration.Reporting.SpecProfile,
                result.ProtocolVersion ?? configuration.Server.ProtocolVersion);

            // Persist Markdown report if requested
            if (!string.IsNullOrWhiteSpace(explicitOutputDirectory))
            {
                using var artifactPersistence = new CancellationTokenSource(ValidationShutdownPolicy.ArtifactPersistenceTimeout);
                try
                {
                    artifactPaths = await SaveValidationResultsAsync(
                        result,
                        explicitOutputDirectory,
                        verbose,
                        executionPlan,
                        modelEvaluationArtifact,
                        artifactPersistence.Token);
                    collectionArtifactsPublished = true;
                }
                catch (OperationCanceledException exception)
                {
                    throw new IOException("Artifact bundle publication did not complete.", exception);
                }
            }
            else
            {
                var auditManifest = _executionGovernanceService.BuildAuditManifest(
                    executionPlan,
                    safeResult,
                    artifactPaths: Array.Empty<string>(),
                    modelEvaluationArtifact);
                artifactPaths = await PersistOperationalArtifactsAsync(
                    explicitOutputDirectory: null,
                    executionPlan,
                    auditManifest,
                    modelEvaluationArtifact);
            }

            _gitHubActionsReporter.PublishValidationResult(safeResult, artifactPaths);

            Environment.ExitCode = AssuranceExitCodeMapper.Map(result);
            if (executionPlan.ConformanceCollection?.RecommendedExitCode is { } collectionExit && Environment.ExitCode == 0)
                Environment.ExitCode = collectionExit;
            if (structuredOutput)
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(
                    new CliResultEnvelope { CommandName = "validate", ExitCode = Environment.ExitCode, Result = safeResult },
                    ArtifactJsonOptions.Create(writeIndented: false)));
            }
        }
        catch (CliExceptionBase cliEx)
        {
            var loggedTarget = SessionLogRedactor.Redact(targetEndpoint, RedactionLevel.Strict);
            if (structuredOutput)
            {
                WriteStructuredError(
                    cliEx.ErrorCode,
                    cliEx is CliUsageException ? "usage" : "operation",
                    cliEx.Message,
                    cliEx.ExitCode,
                    cliEx.IsTransient);
            }
            _consoleOutput.WriteError(cliEx.Message);
            _consoleOutput.WriteSessionLogHint("Validation log");
            _nextStepAdvisor.SuggestSessionLogReview("Validation log");
            _logger.LogWarning(cliEx, "Validation aborted for target {Target}: {Message}", loggedTarget, cliEx.Message);
            Environment.ExitCode = cliEx.ExitCode;
        }
        catch (OperationCanceledException)
        {
            var loggedTarget = SessionLogRedactor.Redact(targetEndpoint, RedactionLevel.Strict);
            if (structuredOutput)
            {
                WriteStructuredError("VALIDATION_TIMEOUT", "timeout", ValidationMessages.Errors.TimeoutOccurred, 124, retryable: true);
            }
            _consoleOutput.WriteError(ValidationMessages.Errors.TimeoutOccurred);
            _consoleOutput.WriteSessionLogHint("Validation log");
            _nextStepAdvisor.SuggestSessionLogReview("Validation log");
            _logger.LogWarning("Validation timed out for target {Target}", loggedTarget);
            Environment.ExitCode = 124;
        }
        catch (Exception ex)
        {
            var loggedTarget = SessionLogRedactor.Redact(targetEndpoint, RedactionLevel.Strict);
            if (structuredOutput)
            {
                WriteStructuredError("VALIDATION_RUNTIME_INTEGRITY", "runtime", ValidationMessages.Errors.UnexpectedError, AssuranceExitCodeMapper.RuntimeIntegrityFailure, retryable: false);
            }
            _consoleOutput.WriteError(ValidationMessages.Errors.UnexpectedError);
            _consoleOutput.WriteSessionLogHint("Validation log");
            _nextStepAdvisor.SuggestSessionLogReview("Validation log");
            _logger.LogError(ex, "Validation failed for target {Target}", loggedTarget);
            if (IsAuthenticationFailure(ex))
            {
                _nextStepAdvisor.SuggestAuthenticationFlow("validate", targetEndpoint);
            }
            Environment.ExitCode = AssuranceExitCodeMapper.RuntimeIntegrityFailure;
        }
        finally
        {
            if (collectionExecutionPlan != null && !collectionArtifactsPublished)
            {
                collectionExecutionPlan.ConformanceCollection!.RecommendedExitCode = Environment.ExitCode;
                try
                {
                    using var persistence = new CancellationTokenSource(ValidationShutdownPolicy.ArtifactPersistenceTimeout);
                    await PersistCollectionFailureAsync(collectionExecutionPlan, persistence.Token);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    _consoleOutput.WriteError("Conformance failure artifacts could not be published.");
                }
            }
            if (!structuredOutput)
            {
                _nextStepAdvisor.Render();
            }
        }
    }

    private async Task PersistCollectionFailureAsync(ExecutionPlan plan, CancellationToken token)
    {
        await AtomicFileWriter.WriteBundleAsync(plan.OutputDirectory!, CreateArtifactBaseName(plan.ValidationId) + "-collection",
            async (staging, cancellation) =>
            {
                var paths = new List<string>();
                if (plan.ConformanceCollection?.AcceptedEvidenceJson is { } evidence)
                {
                    var evidencePath = Path.Combine(staging, "conformance-evidence.json");
                    await AtomicFileWriter.WriteAllTextAsync(evidencePath, evidence, staging, cancellation);
                    paths.Add(evidencePath);
                }
                var audit = _executionGovernanceService.BuildAuditManifest(plan, null, paths, null);
                var auditPath = Path.Combine(staging, "audit.json");
                await AtomicFileWriter.WriteAllTextAsync(auditPath, JsonSerializer.Serialize(audit, ArtifactJsonOptions.Create()), staging, cancellation);
                paths.Add(auditPath);
                return paths;
            }, token);
    }

    private static async Task<ValidationResult> LoadBaselineAsync(FileInfo baselineFile, CancellationToken cancellationToken)
    {
        if (!baselineFile.Exists)
        {
            throw new CliUsageException($"Baseline result file was not found: {baselineFile.FullName}");
        }

        return await BoundedArtifactReader.ReadValidationResultAsync(baselineFile, cancellationToken).ConfigureAwait(false);
    }

    private static void ApplyTestExecutionOverrides(McpValidatorConfiguration configuration, int? maxConcurrency, ConfigurationSourceTracker sources)
    {
        if (configuration.TestExecution == null)
        {
            configuration.TestExecution = new TestExecutionConfig();
        }

        configuration.Validation ??= new ValidationConfig();
        configuration.Validation.Categories ??= new ValidationScenarios();

        if (maxConcurrency.HasValue)
        {
            var normalized = Math.Clamp(
                maxConcurrency.Value,
                ExecutionPolicyDefaults.MinimumPositiveValue,
                ExecutionPolicyDefaults.MaximumConcurrency);
            configuration.TestExecution.MaxParallelThreads = normalized;
            configuration.TestExecution.DefaultTestTimeoutMs = Math.Max(1000, configuration.Server.TimeoutMs);
            configuration.Validation.Categories.PerformanceTesting.MaxConcurrentConnections = normalized;
            sources.Record(value => value.TestExecution.MaxParallelThreads, ConfigurationSourceKind.Governance,
                nameof(ExecutionPolicy.MaxConcurrency), "Derived from the effective concurrency budget.");
            sources.Record(value => value.TestExecution.DefaultTestTimeoutMs, ConfigurationSourceKind.Governance,
                nameof(McpServerConfig.TimeoutMs), "Derived from the effective request timeout.");
            sources.Record(value => value.Validation.Categories.PerformanceTesting.MaxConcurrentConnections, ConfigurationSourceKind.Governance,
                nameof(ExecutionPolicy.MaxConcurrency), "Derived from the effective concurrency budget.");
        }
    }

    private static void ApplyPolicyOverride(McpValidatorConfiguration configuration, string? policyMode, ConfigurationSourceTracker sources)
    {
        configuration.Policy ??= new ValidationPolicyConfig();
        configuration.Policy.Mode = ValidationPolicyEvaluator.NormalizeMode(string.IsNullOrWhiteSpace(policyMode)
            ? configuration.Policy.Mode
            : policyMode);
        if (!string.IsNullOrWhiteSpace(policyMode)) sources.RecordCommandLine(value => value.Policy.Mode, "--policy");
    }

    private static void ApplyAssuranceOverride(McpValidatorConfiguration configuration, string? assuranceProfile, ConfigurationSourceTracker sources)
    {
        var requestedProfile = string.IsNullOrWhiteSpace(assuranceProfile)
            ? configuration.Assurance.Profile
            : assuranceProfile;
        try
        {
            configuration.Assurance.Profile = AssuranceProfileCatalog.Resolve(requestedProfile).ProfileId;
            if (!string.IsNullOrWhiteSpace(assuranceProfile)) sources.RecordCommandLine(value => value.Assurance.Profile, "--assurance");
        }
        catch (ArgumentException ex)
        {
            throw new CliUsageException(ex.Message);
        }
    }

    private static void ApplyClientProfileOverride(McpValidatorConfiguration configuration, string[]? clientProfiles, ConfigurationSourceTracker sources)
    {
        if (clientProfiles == null || clientProfiles.Length == 0)
        {
            return;
        }

        var normalizedProfiles = clientProfiles
            .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalizedProfiles.Count == 0)
        {
            return;
        }

        configuration.ClientProfiles = new ClientProfileOptions
        {
            Profiles = normalizedProfiles
        };
        sources.RecordCommandLine(value => value.ClientProfiles!.Profiles, "--client-profile");
    }

    private static void ApplyExtensionOverride(McpValidatorConfiguration configuration, string[]? extensionIds, ConfigurationSourceTracker sources)
    {
        if (extensionIds == null || extensionIds.Length == 0)
        {
            return;
        }

        configuration.Validation ??= new ValidationConfig();
        configuration.Validation.Extensions = extensionIds
            .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToList();
        sources.RecordCommandLine(value => value.Validation.Extensions, "--extension");
    }

    private async Task<string?> LoadOfficialConformanceEvidenceAsync(
        FileInfo? conformanceResultsFile,
        CancellationToken cancellationToken,
        OfficialConformanceImportContext? requiredContext = null)
    {
        if (conformanceResultsFile == null)
        {
            return null;
        }

        try
        {
            var json = await BoundedArtifactReader.ReadTextAsync(
                conformanceResultsFile,
                OfficialConformanceContract.MaximumEvidenceBytes,
                cancellationToken).ConfigureAwait(false);
            var imported = _officialConformanceEvidenceImporter.Import(json, requiredContext);
            if (requiredContext != null && imported.Assessment.VerificationStatus != OfficialConformanceVerificationStatus.Verified)
                throw new CliUsageException("Comprehensive assessment requires verified official conformance evidence for the selected target and protocol.");
            return json;
        }
        catch (Mcp.Benchmark.Core.Exceptions.OfficialConformanceEvidenceException exception)
        {
            throw new CliUsageException(exception.Message);
        }
    }

    private void AttachOfficialConformanceEvidence(
        ValidationResult result,
        string json,
        string targetIdentitySha256,
        string protocolVersion,
        string? expectedValidationId = null)
    {
        try
        {
            var imported = _officialConformanceEvidenceImporter.Import(json, new OfficialConformanceImportContext
            {
                ExpectedValidationId = expectedValidationId,
                ExpectedTargetIdentitySha256 = targetIdentitySha256,
                ExpectedProtocolVersion = protocolVersion
            });
            var reconciliation = OfficialConformanceReconciler.Reconcile(imported.Assessment, result.Assurance.Claims);
            imported.Assessment.Conflicts.AddRange(reconciliation.Conflicts);
            imported.Assessment.Decisions.AddRange(reconciliation.Decisions);
            if (reconciliation.Conflicts.Count > 0)
            {
                imported.Assessment.VerificationStatus = OfficialConformanceVerificationStatus.Conflict;
            }
            result.Assessments.OfficialConformance = imported.Assessment;
            result.Evidence.Coverage.AddRange(imported.Coverage);
            result.Evidence.Observations.AddRange(imported.Observations);
        }
        catch (Mcp.Benchmark.Core.Exceptions.OfficialConformanceEvidenceException exception)
        {
            throw new CliUsageException(exception.Message);
        }
    }

    private static void ApplyReportingOverrides(McpValidatorConfiguration configuration, string? reportDetail, ConfigurationSourceTracker sources)
    {
        configuration.Reporting ??= new ReportingConfig();
        if (TryParseReportDetailLevel(reportDetail, out var detailLevel))
        {
            sources.RecordBooleanChanges(configuration, ConfigurationSourceKind.CommandLine, "--report-detail",
                "Explicit CLI reporting detail.", () => configuration.Reporting.ApplyDetailLevel(detailLevel));
            sources.RecordCommandLine(value => value.Reporting.DetailLevel, "--report-detail");
            return;
        }

        var previousDetail = configuration.Reporting.DetailLevel;
        sources.RecordBooleanChanges(configuration, ConfigurationSourceKind.Profile, nameof(ReportingConfig.DetailLevel),
            "Normalized reporting detail profile.", configuration.Reporting.NormalizeDetailLevel);
        if (previousDetail != configuration.Reporting.DetailLevel)
            sources.Record(value => value.Reporting.DetailLevel, ConfigurationSourceKind.Profile, nameof(ReportingConfig.DetailLevel),
                "Detail derived from effective reporting preferences.");
    }

    private static bool TryParseReportDetailLevel(string? rawDetailLevel, out ReportDetailLevel detailLevel)
    {
        if (!string.IsNullOrWhiteSpace(rawDetailLevel) &&
            Enum.TryParse(rawDetailLevel, ignoreCase: true, out detailLevel))
        {
            return true;
        }

        detailLevel = default;
        return false;
    }

    private static void NormalizeServerConfig(McpServerConfig serverConfig, string server, ConfigurationSourceTracker sources)
    {
        if (!string.IsNullOrWhiteSpace(server))
        {
            serverConfig.Endpoint = server;
            sources.RecordCommandLine(value => value.Server.Endpoint, "--server");

            if (Uri.TryCreate(server, UriKind.Absolute, out var uri))
            {
                if (uri.Scheme is "http" or "https")
                {
                    serverConfig.Transport = "http";
                    sources.Record(value => value.Server.Transport, ConfigurationSourceKind.CommandLine, "--server", "Transport inferred from CLI endpoint.");
                }
                else if (uri.Scheme is "ws" or "wss")
                {
                    serverConfig.Transport = "websocket";
                    sources.Record(value => value.Server.Transport, ConfigurationSourceKind.CommandLine, "--server", "Transport inferred from CLI endpoint.");
                }
            }
            else if (server.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     server.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                serverConfig.Transport = "http";
                sources.Record(value => value.Server.Transport, ConfigurationSourceKind.CommandLine, "--server", "Transport inferred from CLI endpoint.");
            }
        }
    }

    private static void ApplySpecProfile(McpValidatorConfiguration configuration, string? specProfile)
    {
        if (string.IsNullOrWhiteSpace(specProfile))
        {
            return;
        }

        configuration.Validation.Categories.ProtocolCompliance.ProtocolVersion = specProfile;
        configuration.Reporting.SpecProfile = specProfile;
    }

    private async Task<McpValidatorConfiguration> LoadConfigurationAsync(
        string server,
        string? specProfile,
        FileInfo? configFile,
        McpServerProfile? serverProfileOverride,
        ContentSafetyContextProfile? contentSafetyContextOverride,
        ConfigurationSourceTracker sources,
        CancellationToken cancellationToken)
    {
        McpValidatorConfiguration configuration;

        if (configFile is not null)
        {
            var document = await _sessionContext.ReadConfigurationAsync(configFile, cancellationToken).ConfigureAwait(false);
            configuration = document.Configuration;
            sources.RecordFileSettings(document.SuppliedSettings);
        }
        else
        {
            configuration = new McpValidatorConfiguration();
        }

        NormalizeServerConfig(configuration.Server, server, sources);
        ApplySpecProfile(configuration, specProfile);
        ApplyServerProfileOverride(configuration, serverProfileOverride);
        ApplyContentSafetyContextOverride(configuration, contentSafetyContextOverride);

        if (!string.IsNullOrWhiteSpace(specProfile))
        {
            sources.RecordCommandLine(value => value.Reporting.SpecProfile, "--mcpspec");
            sources.Record(value => value.Validation.Categories.ProtocolCompliance.ProtocolVersion, ConfigurationSourceKind.Profile,
                "--mcpspec", "Protocol validation revision selected by the MCP specification profile.");
        }
        if (serverProfileOverride.HasValue) sources.RecordCommandLine(value => value.Server.Profile, "--access");
        if (contentSafetyContextOverride.HasValue) sources.RecordCommandLine(value => value.Server.ContentSafetyContext, "--risk-context");

        return configuration;
    }

    private void EnsureAuthenticationPrerequisites(
        McpServerProfile profile,
        McpValidatorConfiguration configuration,
        string? token,
        bool interactive,
        string? endpointHint)
    {
        if (!RequiresStrictAuthentication(profile))
        {
            return;
        }

        var hasToken = !string.IsNullOrWhiteSpace(token) ||
                       !string.IsNullOrWhiteSpace(configuration.Server.Authentication?.Token) ||
                       configuration.Server.Authentication?.TokenRef is { Name.Length: > 0 };

        if (hasToken || interactive)
        {
            return;
        }

        _nextStepAdvisor.SuggestAuthenticationFlow("validate", endpointHint);
        throw new CliAuthenticationRequiredException(
            "Authenticated or enterprise servers require credentials. Provide -t/--token or enable -i/--interactive.");
    }

    private static void ApplyServerProfileOverride(
        McpValidatorConfiguration configuration,
        McpServerProfile? serverProfileOverride)
    {
        if (serverProfileOverride.HasValue)
        {
            configuration.Server.Profile = serverProfileOverride.Value;
        }
    }

    private static void ApplyContentSafetyContextOverride(
        McpValidatorConfiguration configuration,
        ContentSafetyContextProfile? contentSafetyContextOverride)
    {
        if (contentSafetyContextOverride.HasValue)
        {
            configuration.Server.ContentSafetyContext = contentSafetyContextOverride.Value;
        }
    }

    private static McpServerProfile? ParseServerProfile(string? rawProfile)
    {
        if (string.IsNullOrWhiteSpace(rawProfile))
        {
            return null;
        }

        return Enum.TryParse<McpServerProfile>(rawProfile, ignoreCase: true, out var parsed)
            ? parsed
            : null;
    }

    private static ContentSafetyContextProfile? ParseContentSafetyContextProfile(string? rawProfile)
    {
        if (string.IsNullOrWhiteSpace(rawProfile))
        {
            return null;
        }

        var normalized = rawProfile.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Trim();

        foreach (var profile in Enum.GetValues<ContentSafetyContextProfile>())
        {
            if (string.Equals(profile.ToString(), normalized, StringComparison.OrdinalIgnoreCase))
            {
                return profile;
            }
        }

        return null;
    }

    private void DisplayPolicyOutcome(ValidationPolicyOutcome? policyOutcome)
    {
        if (policyOutcome == null)
        {
            return;
        }

        var modeLabel = policyOutcome.Mode.ToUpperInvariant();
        if (policyOutcome.Passed)
        {
            _consoleOutput.WriteSuccess($"Policy {modeLabel}: {policyOutcome.Summary}");
        }
        else
        {
            _consoleOutput.WriteError($"Policy {modeLabel}: {policyOutcome.Summary}");
        }

        foreach (var reason in policyOutcome.Reasons.Take(3))
        {
            _consoleOutput.WriteWarning($"Policy reason: {reason}");
        }

        if (policyOutcome.AppliedSuppressions.Count > 0)
        {
            _consoleOutput.WriteSuccess($"Applied suppressions: {policyOutcome.AppliedSuppressions.Count} entry(ies), muting {policyOutcome.SuppressedSignalCount} signal(s).");
        }

        foreach (var suppression in policyOutcome.AppliedSuppressions.Take(3))
        {
            _consoleOutput.WriteWarning($"Suppressed by {suppression.Owner}: {suppression.Id} ({suppression.MatchedSignalCount} signal(s))");
        }

        foreach (var ignored in policyOutcome.IgnoredSuppressions.Take(3))
        {
            _consoleOutput.WriteWarning($"Ignored suppression {ignored.Id}: {ignored.Reason}");
        }
    }

    private void DisplayAssuranceOutcome(AssuranceEvaluation? assurance)
    {
        if (assurance == null)
        {
            return;
        }

        var assessments = assurance.Assessments;
        if (assessments.NativeAssessment is { } native)
        {
            _consoleOutput.WriteWarning($"Native {native.Status} ({native.Name} / {native.Revision}): {native.Reason}");
            _consoleOutput.WriteWarning(NativeAssessment.ScopeLimitation);
            foreach (var scope in native.MissingScopes.Concat(native.ExcludedScopes))
                _consoleOutput.WriteWarning($"Native {scope.Outcome}: {scope.LayerId}/{scope.Scope}: {scope.Reason}");
        }
        var summary = $"Assurance {assurance.Profile.ProfileId.ToUpperInvariant()}: " +
            $"core={assessments.CoreConformance.Status}, " +
            $"security={assessments.SecurityAssurance.Status}, " +
            $"operations={assessments.OperationalReadiness.Status}, " +
            $"certificate={assurance.CertificateEligibility.Status}.";
        if (assurance.CertificateEligibility.Status == CertificateEligibilityStatus.Eligible)
        {
            _consoleOutput.WriteSuccess(summary);
        }
        else
        {
            _consoleOutput.WriteWarning(summary);
        }

        foreach (var reason in assurance.CertificateEligibility.Reasons.Take(3))
        {
            _consoleOutput.WriteWarning($"Assurance reason: {reason}");
        }
    }

    private void DisplayClientCompatibility(ClientCompatibilityReport? compatibilityReport)
    {
        if (compatibilityReport?.Assessments.Count > 0 != true)
        {
            return;
        }

        _consoleOutput.WriteInfo("Client profile compatibility:");
        foreach (var assessment in compatibilityReport.Assessments)
        {
            var message = $"{assessment.DisplayName} ({assessment.ProfileId}): {assessment.StatusLabel}. {assessment.Summary}";
            switch (assessment.Status)
            {
                case ClientProfileCompatibilityStatus.Compatible:
                    _consoleOutput.WriteSuccess(message);
                    break;
                case ClientProfileCompatibilityStatus.CompatibleWithWarnings:
                    _consoleOutput.WriteWarning(message);
                    break;
                default:
                    _consoleOutput.WriteError(message);
                    break;
            }

            foreach (var requirement in assessment.Requirements
                         .Where(item => item.Outcome is ClientProfileRequirementOutcome.Warning or ClientProfileRequirementOutcome.Failed)
                         .Take(2))
            {
                _consoleOutput.WriteWarning($"{assessment.ProfileId}/{requirement.RequirementId}: {requirement.Summary}");
            }
        }
    }

    private static bool IsAuthenticationFailure(Exception exception)
    {
        return ValidationReliability.IsAuthenticationFailure(exception);
    }

    private static bool RequiresStrictAuthentication(McpServerProfile profile)
    {
        return profile == McpServerProfile.Authenticated || profile == McpServerProfile.Enterprise;
    }

    private void PersistSessionArtifact(McpValidatorConfiguration configuration, ValidationResult safeResult, bool verbose)
    {
        _artifactStore.TrySaveJson(
            "validate-results",
            new
            {
                timestamp = DateTimeOffset.UtcNow,
                configuration,
                result = safeResult,
                verbose
            });
    }

    /// <summary>
    /// Saves validation results to disk: a primary Markdown report, a JSON
    /// snapshot that can be used later with the offline <c>report</c> command,
    /// and a SARIF artifact for CI/code scanning integrations.
    /// </summary>
    private async Task<IReadOnlyList<string>> SaveValidationResultsAsync(
        ValidationResult result,
        string outputDirectory,
        bool verbose,
        ExecutionPlan executionPlan,
        ModelEvaluationArtifact? modelEvaluationArtifact,
        CancellationToken cancellationToken)
    {
        var baseName = CreateArtifactBaseName(result.ValidationId);
        var paths = await AtomicFileWriter.WriteBundleAsync(outputDirectory, baseName,
            (staging, token) => WriteValidationBundleContentsAsync(result, staging, baseName, verbose,
                executionPlan, modelEvaluationArtifact, token), cancellationToken);
        foreach (var path in paths) _logger.LogInformation("Validation artifact published: {Path}", path);
        _consoleOutput.WriteSuccess($"Reports generated: {string.Join(", ", paths.Where(path => path.EndsWith("-report.md", StringComparison.Ordinal) || path.EndsWith("-report.html", StringComparison.Ordinal)))}");
        return paths;
    }

    private async Task<IReadOnlyList<string>> WriteValidationBundleContentsAsync(
        ValidationResult result,
        string outputDirectory,
        string baseName,
        bool verbose,
        ExecutionPlan executionPlan,
        ModelEvaluationArtifact? modelEvaluationArtifact,
        CancellationToken cancellationToken)
    {

        // Always work from a redacted clone when persisting artifacts so that
        // no tokens, passwords or sensitive headers are written to disk.
        var safeResult = result.CloneWithoutSecrets();

        // Human‑readable Markdown report used by most users.
        var markdownPath = Path.Combine(outputDirectory, $"{baseName}-report.md");
        var reportContent = _reportGenerator.GenerateReport(safeResult);
        await AtomicFileWriter.WriteAllTextAsync(markdownPath, reportContent, outputDirectory, cancellationToken);

        var htmlPath = Path.Combine(outputDirectory, $"{baseName}-report.html");
        var includeDetailedSections = safeResult.ValidationConfig.Reporting.IncludesDetailedSections();
        var html = _reportRenderer.GenerateHtmlReport(safeResult, safeResult.ValidationConfig.Reporting, includeDetailedSections);
        await AtomicFileWriter.WriteAllTextAsync(htmlPath, html, outputDirectory, cancellationToken);

        // Machine‑readable JSON snapshot for offline reporting (mcpval report).
        var jsonPath = Path.Combine(outputDirectory, $"{baseName}-result.json");
        var jsonOptions = ArtifactJsonOptions.Create();

        var jsonRoot = JsonSerializer.SerializeToNode(safeResult, jsonOptions) as JsonObject
            ?? throw new InvalidOperationException("Failed to serialize validation result to JSON.");
        AnnotatePerformanceMeasurementState(jsonRoot, safeResult.PerformanceTesting);
        var json = jsonRoot.ToJsonString(jsonOptions);
        await AtomicFileWriter.WriteAllTextAsync(jsonPath, json, outputDirectory, cancellationToken);

        var sarifPath = Path.Combine(outputDirectory, $"{baseName}-results.sarif.json");
        var sarif = _reportRenderer.GenerateSarifReport(safeResult);
        await AtomicFileWriter.WriteAllTextAsync(sarifPath, sarif, outputDirectory, cancellationToken);

        var junitPath = Path.Combine(outputDirectory, $"{baseName}-results.junit.xml");
        var junit = _reportRenderer.GenerateJunitReport(safeResult);
        await AtomicFileWriter.WriteAllTextAsync(junitPath, junit, outputDirectory, cancellationToken);

        var savedPaths = new List<string> { markdownPath, htmlPath, jsonPath, sarifPath, junitPath };
        if (executionPlan.ConformanceCollection?.AcceptedEvidenceJson is { } evidenceJson)
        {
            var evidencePath = Path.Combine(outputDirectory, $"{baseName}-conformance-evidence.json");
            await AtomicFileWriter.WriteAllTextAsync(evidencePath, evidenceJson, outputDirectory, cancellationToken);
            savedPaths.Add(evidencePath);
        }

        if (safeResult.ValidationConfig.Reporting.SignAttestation)
        {
            var privateKeyPem = Environment.GetEnvironmentVariable("MCPVAL_ATTESTATION_PRIVATE_KEY_PEM")!;
            var attestation = ValidationAttestationSigner.Sign(safeResult.ValidationId, jsonPath, privateKeyPem);
            var attestationPath = Path.Combine(outputDirectory, $"{baseName}-attestation.json");
            var attestationJson = JsonSerializer.Serialize(attestation, jsonOptions);
            await AtomicFileWriter.WriteAllTextAsync(attestationPath, attestationJson, outputDirectory, cancellationToken);
            savedPaths.Add(attestationPath);
        }

        // Emit an aggregate profile summary artifact when client profiles are evaluated.
        if (safeResult.ClientCompatibility?.Assessments.Count > 0)
        {
            var profileSummaryPath = Path.Combine(outputDirectory, $"{baseName}-profile-summary.json");
            var profileSummary = BuildClientProfileSummary(safeResult);
            var profileSummaryJson = JsonSerializer.Serialize(profileSummary, jsonOptions);
            await AtomicFileWriter.WriteAllTextAsync(profileSummaryPath, profileSummaryJson, outputDirectory, cancellationToken);
            savedPaths.Add(profileSummaryPath);
        }

        if (modelEvaluationArtifact != null)
        {
            var modelEvaluationPath = Path.Combine(outputDirectory, $"{baseName}-model-evaluation.json");
            var modelEvaluationJson = JsonSerializer.Serialize(modelEvaluationArtifact, jsonOptions);
            await AtomicFileWriter.WriteAllTextAsync(modelEvaluationPath, modelEvaluationJson, outputDirectory, cancellationToken);
            savedPaths.Add(modelEvaluationPath);
        }

        var auditManifest = _executionGovernanceService.BuildAuditManifest(
            executionPlan,
            safeResult,
            savedPaths,
            modelEvaluationArtifact);
        var auditManifestPath = Path.Combine(outputDirectory, $"{baseName}-audit.json");
        var auditManifestJson = JsonSerializer.Serialize(auditManifest, jsonOptions);
        await AtomicFileWriter.WriteAllTextAsync(auditManifestPath, auditManifestJson, outputDirectory, cancellationToken);
        savedPaths.Add(auditManifestPath);

        return savedPaths;
    }

    private async Task<IReadOnlyList<string>> PersistOperationalArtifactsAsync(
        string? explicitOutputDirectory,
        ExecutionPlan executionPlan,
        AuditManifest auditManifest,
        ModelEvaluationArtifact? modelEvaluationArtifact)
    {
        var artifactPaths = new List<string>();

        if (!string.IsNullOrWhiteSpace(explicitOutputDirectory))
        {
            if (!Directory.Exists(explicitOutputDirectory))
            {
                Directory.CreateDirectory(explicitOutputDirectory);
            }

            var jsonOptions = ArtifactJsonOptions.Create();

            var baseName = CreateArtifactBaseName(executionPlan.SessionId);

            if (modelEvaluationArtifact != null)
            {
                var modelEvaluationPath = Path.Combine(explicitOutputDirectory, $"{baseName}-model-evaluation.json");
                var modelEvaluationJson = JsonSerializer.Serialize(modelEvaluationArtifact, jsonOptions);
                await AtomicFileWriter.WriteAllTextAsync(modelEvaluationPath, modelEvaluationJson, explicitOutputDirectory);
                artifactPaths.Add(modelEvaluationPath);
            }

            var updatedAuditManifest = _executionGovernanceService.BuildAuditManifest(
                executionPlan,
                result: null,
                artifactPaths,
                modelEvaluationArtifact);
            var auditManifestPath = Path.Combine(explicitOutputDirectory, $"{baseName}-audit.json");
            var auditManifestJson = JsonSerializer.Serialize(updatedAuditManifest, jsonOptions);
            await AtomicFileWriter.WriteAllTextAsync(auditManifestPath, auditManifestJson, explicitOutputDirectory);
            artifactPaths.Add(auditManifestPath);
            return artifactPaths;
        }

        var persistedAuditPath = _artifactStore.TrySaveJson("audit-manifest", auditManifest);
        if (!string.IsNullOrWhiteSpace(persistedAuditPath))
        {
            artifactPaths.Add(persistedAuditPath);
        }

        if (modelEvaluationArtifact != null)
        {
            var persistedModelEvaluationPath = _artifactStore.TrySaveJson("model-evaluation", modelEvaluationArtifact);
            if (!string.IsNullOrWhiteSpace(persistedModelEvaluationPath))
            {
                artifactPaths.Add(persistedModelEvaluationPath);
            }
        }

        return artifactPaths;
    }

    private static string CreateArtifactBaseName(string identity)
    {
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity ?? string.Empty)))
            .ToLowerInvariant()[..12];
        return $"mcp-validation-{timestamp}-{digest}";
    }

    private void DisplayExecutionPlan(ExecutionPlan executionPlan)
    {
        _consoleOutput.DisplaySessionBanner();
        Console.WriteLine();
        _consoleOutput.WriteHeader("EXECUTION PLAN");
        Console.WriteLine($"Target: {executionPlan.Target}");
        Console.WriteLine($"Transport: {executionPlan.Transport}");
        Console.WriteLine($"Protocol: {executionPlan.RequestedProtocolProfile} -> {executionPlan.ResolvedSchemaVersion} ({executionPlan.ProtocolEra.ToString().ToLowerInvariant()}; selection={executionPlan.ProtocolEraSelection.ToString().ToLowerInvariant()})");
        Console.WriteLine($"Mode: {executionPlan.ExecutionMode}");
        Console.WriteLine($"Dry Run: {(executionPlan.DryRun ? "enabled" : "disabled")}");
        foreach (var error in executionPlan.PreparationErrors ?? [])
            Console.WriteLine($"Execution prerequisite: {error}");
        Console.WriteLine($"Persistence: {executionPlan.PersistenceMode}");
        Console.WriteLine($"Redaction: {executionPlan.RedactionLevel}");
        Console.WriteLine($"Trace: {executionPlan.TraceMode}");
        Console.WriteLine($"Timeout: {executionPlan.TimeoutSeconds}s per request");
        Console.WriteLine($"Response Limit: {executionPlan.MaxResponseBytes} bytes");
        Console.WriteLine($"Request Budget: {executionPlan.MaxRequests}");
        if (executionPlan.ConformanceCollection is { } collection)
        {
            Console.WriteLine($"External conformance: requested {collection.RequestedExternalRequestBudget}, admitted {collection.EffectiveExternalRequestBudget}; native reserve {collection.ReservedNativeRequestBudget} target attempts.");
            Console.WriteLine(collection.SetupPolicy);
            if (collection.Feasibility is { } feasibility)
            {
                Console.WriteLine($"Required conformance collection: {(feasibility.CanCompleteRequiredCollection == false ? "structurally blocked" : "not yet established")}; no target contact during planning.");
                foreach (var prerequisite in feasibility.Prerequisites)
                    Console.WriteLine($"  {prerequisite.Requirement}: {prerequisite.Status} ({prerequisite.ReasonCode}). {prerequisite.NextAction}");
            }
        }
        Console.WriteLine($"Catalog Payload Budget: {executionPlan.MaxCatalogPayloadCharacters} characters across native catalogs");
        Console.WriteLine($"Total Run Deadline: {executionPlan.GlobalTimeoutMinutes} minutes");
        if (executionPlan.RequestDemand is { } demand)
            Console.WriteLine($"Planned Request Demand: at least {demand.KnownMinimumAttempts} for successful admitted scope; upper estimate {(demand.HasUnknownExpansion ? "unknown" : demand.KnownMinimumAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture))}. Actual limit: {demand.EnforcedAttemptLimit}.");
        Console.WriteLine($"Concurrency: {executionPlan.MaxConcurrency}");
        foreach (var selection in executionPlan.InvocationSelections)
            Console.WriteLine($"Invocation Selection: {selection.Method}, {selection.Identities.Count} exact identities, {(selection.ExplicitInputsOnly ? "explicit inputs only" : "generated arguments permitted")}; catalog binding required before execution.");
        Console.WriteLine("Extension traffic: advertisement-dependent; resource category flags and exact selections also apply.");
        Console.WriteLine($"Provider Plan SHA-256: {executionPlan.ProviderExecutionPlanSha256}");
        Console.WriteLine($"Allowed Hosts: {(executionPlan.AllowedHosts.Count == 0 ? "(target host only)" : string.Join(", ", executionPlan.AllowedHosts))}");
        Console.WriteLine($"Allowed Origins: {(executionPlan.AllowedOrigins.Count == 0 ? "none" : string.Join(", ", executionPlan.AllowedOrigins))}");
        Console.WriteLine($"Private Addresses: {(executionPlan.AllowPrivateAddresses ? "allowed" : "blocked")}");
        Console.WriteLine($"Model Evaluation: {(executionPlan.ModelEvaluationEnabled ? "enabled" : "disabled")}");

        if (executionPlan.SelectedClientProfiles.Count > 0)
        {
            Console.WriteLine($"Client Profiles: {string.Join(", ", executionPlan.SelectedClientProfiles)}");
        }

        if (executionPlan.OutputDirectory != null)
        {
            Console.WriteLine($"Output Directory: {executionPlan.OutputDirectory}");
        }

        Console.WriteLine($"Planned Checks: {string.Join(", ", executionPlan.PlannedChecks)}");
        Console.WriteLine($"Planned Artifacts: {string.Join(", ", executionPlan.PlannedArtifacts)}");
        Console.WriteLine();
    }

    private static string BuildExecutionErrorMessage(IReadOnlyList<string> errors)
    {
        return "Execution plan rejected:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(error => $"- {error}"));
    }

    internal static string ComputeProviderExecutionPlanDigest(ExecutionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var nativeDigest = CanonicalJsonDigest.ComputeObject(new
        {
            plan.TargetDigest,
            plan.Transport,
            plan.ResolvedSchemaVersion,
            plan.ProtocolEra,
            plan.ExecutionMode,
            plan.InvocationSelections,
            plan.MaxRequests,
            plan.MaxConcurrency,
            plan.TimeoutSeconds,
            plan.MaxResponseBytes,
            plan.MaxCatalogPayloadCharacters,
            plan.GlobalTimeoutMinutes,
            AllowedHosts = plan.AllowedHosts.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            AllowedOrigins = plan.AllowedOrigins.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            PlannedChecks = plan.PlannedChecks.OrderBy(value => value, StringComparer.Ordinal).ToArray()
        });
        return plan.ConformanceCollection is not { } collection ? nativeDigest : CanonicalJsonDigest.ComputeObject(new
        {
            NativeExecutionPlanSha256 = nativeDigest,
            collection.ConfigurationSha256,
            collection.TotalTargetRequestBudget,
            collection.RequestedExternalRequestBudget,
            collection.EffectiveExternalRequestBudget,
            collection.ReservedNativeRequestBudget
        });
    }

    internal static ProviderHarnessRunReceipt BuildCurrentProviderRunReceipt(
        ValidationResult result,
        string executionPlanSha256,
        DateTimeOffset completedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(result);
        var nonSuccessClaimIds = result.Assurance.Claims
            .Where(claim => claim.Outcome is not (AssuranceClaimOutcome.Satisfied or AssuranceClaimOutcome.NotApplicable))
            .Select(claim => claim.ClaimId)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var semanticResultSha256 = CanonicalJsonDigest.ComputeObject(new
        {
            CoreConformance = result.Assurance.Assessments.CoreConformance.Status,
            SecurityAssurance = result.Assurance.Assessments.SecurityAssurance.Status,
            OperationalReadiness = result.Assurance.Assessments.OperationalReadiness.Status,
            NonSuccessClaimIds = nonSuccessClaimIds
        });
        return new ProviderHarnessRunReceipt
        {
            RunId = result.ValidationId,
            ResultSha256 = semanticResultSha256,
            ExecutionPlanSha256 = executionPlanSha256,
            StartedAtUtc = new DateTimeOffset(result.StartTime.ToUniversalTime()),
            EndedAtUtc = completedAtUtc,
            CoreConformance = result.Assurance.Assessments.CoreConformance.Status,
            SecurityAssurance = result.Assurance.Assessments.SecurityAssurance.Status,
            OperationalReadiness = result.Assurance.Assessments.OperationalReadiness.Status,
            NonSuccessClaimIds = nonSuccessClaimIds
        };
    }

    private static string? ResolveExplicitOutputDirectory(DirectoryInfo? outputDirectory, McpValidatorConfiguration configuration)
    {
        if (outputDirectory != null)
        {
            return outputDirectory.FullName;
        }

        return configuration.Execution?.PersistenceMode == PersistenceMode.ExplicitOutput
            ? configuration.Reporting.OutputDirectory
            : null;
    }

    private static object BuildClientProfileSummary(ValidationResult result)
    {
        var assessments = result.ClientCompatibility!.Assessments;

        return new
        {
            documentType = ArtifactContracts.ClientProfileSummaryDocumentType,
            documentSchemaVersion = ArtifactContracts.ClientProfileSummarySchemaVersion,
            generatedUtc = (result.EndTime ?? result.StartTime).ToUniversalTime().ToString("O"),
            validationId = result.ValidationId,
            validatorVersion = result.Producer.Version,
            serverEndpoint = result.ServerConfig.Endpoint,
            assuranceProfile = result.Assurance.Profile.ProfileId,
            nativeAssessmentStatus = result.Assurance.Assessments.NativeAssessment?.Status,
            nativeAssessmentRevision = result.Assurance.Assessments.NativeAssessment?.Revision,
            certificateEligibility = result.Assurance.CertificateEligibility.Status,
            coreConformance = result.Assurance.Assessments.CoreConformance.Status,
            securityAssurance = result.Assurance.Assessments.SecurityAssurance.Status,
            operationalReadiness = result.Assurance.Assessments.OperationalReadiness.Status,
            policyPassed = result.PolicyOutcome?.Passed,
            policySummary = result.PolicyOutcome?.Summary,
            evidenceSummary = result.Assurance.EvidenceSummary,
            profileCount = assessments.Count,
            compatibleCount = assessments.Count(a => a.Status == ClientProfileCompatibilityStatus.Compatible),
            warningCount = assessments.Count(a => a.Status == ClientProfileCompatibilityStatus.CompatibleWithWarnings),
            incompatibleCount = assessments.Count(a => a.Status == ClientProfileCompatibilityStatus.Incompatible),
            profiles = assessments.Select(a => new
            {
                profileId = a.ProfileId,
                displayName = a.DisplayName,
                status = a.StatusLabel,
                passedRequirements = a.PassedRequirements,
                warningRequirements = a.WarningRequirements,
                failedRequirements = a.FailedRequirements,
                topBlockers = a.Requirements
                    .Where(r => r.Outcome == ClientProfileRequirementOutcome.Failed)
                    .Select(r => new
                    {
                        requirementId = r.RequirementId,
                        title = r.Title,
                        ruleIds = r.RuleIds,
                        recommendation = r.Recommendation
                    })
                    .ToList()
            }).ToList()
        };
    }

    private static ModelEvaluationInput BuildModelEvaluationInput(ValidationResult result)
    {
        var aiFindings = result.ToolValidation?.AiReadinessFindings ?? new List<ValidationFinding>();
        return new ModelEvaluationInput
        {
            ValidationId = result.ValidationId,
            AssuranceProfile = result.Assurance.Profile.ProfileId,
            CoreConformance = result.Assurance.Assessments.CoreConformance.Status,
            SecurityAssurance = result.Assurance.Assessments.SecurityAssurance.Status,
            OperationalReadiness = result.Assurance.Assessments.OperationalReadiness.Status,
            CertificateEligibility = result.Assurance.CertificateEligibility.Status,
            NonSuccessClaims = result.Assurance.Claims
                .Where(claim => claim.Outcome is not (AssuranceClaimOutcome.Satisfied or AssuranceClaimOutcome.NotApplicable))
                .Select(claim => new ModelEvaluationClaimInput(claim.ClaimId, claim.Dimension, claim.Authority, claim.Outcome, claim.Subject))
                .ToArray(),
            ClientProfiles = result.ClientCompatibility?.Assessments
                .Select(assessment => new ModelEvaluationClientInput(assessment.ProfileId, assessment.Status))
                .ToArray() ?? Array.Empty<ModelEvaluationClientInput>(),
            AiFindings = aiFindings
                .Where(finding => !string.IsNullOrWhiteSpace(finding.RuleId))
                .Select(finding => new ModelEvaluationFindingInput(
                    finding.RuleId,
                    finding.Category,
                    finding.Component,
                    finding.Severity,
                    finding.Metadata.TryGetValue(AiReadinessEvidenceKinds.MetadataKey, out var evidenceKind)
                        ? evidenceKind
                        : AiReadinessEvidenceKinds.Infer(null, finding.RuleId)))
                .ToArray()
        };
    }

    private static void AnnotatePerformanceMeasurementState(JsonObject root, PerformanceTestResult? performance)
    {
        if (performance == null ||
            root["measurements"] is not JsonObject measurementsObject ||
            measurementsObject["performanceTesting"] is not JsonObject performanceObject)
        {
            return;
        }

        var measurementsCaptured = PerformanceMeasurementEvaluator.HasObservedMetrics(performance);
        performanceObject["measurementsCaptured"] = measurementsCaptured;
        performanceObject["measurementStatus"] = measurementsCaptured ? "Captured" : "Unavailable";

        if (!measurementsCaptured)
        {
            performanceObject["measurementReason"] = PerformanceMeasurementEvaluator.GetUnavailableReason(
                performance,
                "Performance measurements were not captured before the run ended.");
        }
    }
}
