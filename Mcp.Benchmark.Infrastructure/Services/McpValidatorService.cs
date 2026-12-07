using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Core.Utilities;
using Mcp.Benchmark.Infrastructure.Registries;
using Mcp.Benchmark.Infrastructure.Scenarios;
using Mcp.Benchmark.Infrastructure.Utilities;
using Mcp.Compliance.Spec;

namespace Mcp.Benchmark.Infrastructure.Services;

/// <summary>
/// Main MCP server validator service implementation.
/// Orchestrates comprehensive validation testing using the official MCP SDK.
/// </summary>
public class McpValidatorService : IMcpValidatorService, ICorrelatedMcpValidatorService
{
    private readonly IProtocolComplianceValidator _protocolValidator;
    private readonly IToolValidator _toolValidator;
    private readonly IResourceValidator _resourceValidator;
    private readonly IPromptValidator _promptValidator;
    private readonly ISecurityValidator _securityValidator;
    private readonly IPerformanceValidator _performanceValidator;
    private readonly IErrorHandlingValidator _errorHandlingValidator;
    private readonly IMcpHttpClient _httpClient;
    private readonly IAggregateScoringStrategy _scoringStrategy;
    private readonly IValidationSessionBuilder _sessionBuilder;
    private readonly IValidationApplicabilityResolver _applicabilityResolver;
    private readonly IValidationPackRegistry<IProtocolFeaturePack> _protocolFeaturePackRegistry;
    private readonly IValidationPackRegistry<IValidationScenarioPack> _scenarioPackRegistry;
    private readonly IProtocolRuleRegistry _protocolRuleRegistry;
    private readonly IHealthCheckService _healthCheckService;
    private readonly ITelemetryService _telemetryService;
    private readonly ILogger<McpValidatorService> _logger;
    private readonly IValidatorProcessResourceSampler _processResourceSampler;
    private readonly TimeProvider _timeProvider;
    private static readonly IOfficialConformanceEvidenceImporter ConformanceImporter = new OfficialConformanceEvidenceImporter();

    /// <summary>
    /// Initializes a new instance of the McpValidatorService class.
    /// </summary>
    public McpValidatorService(
        IProtocolComplianceValidator protocolValidator,
        IToolValidator toolValidator,
        IResourceValidator resourceValidator,
        IPromptValidator promptValidator,
        ISecurityValidator securityValidator,
        IPerformanceValidator performanceValidator,
        IErrorHandlingValidator errorHandlingValidator,
        IValidationSessionBuilder sessionBuilder,
        IValidationApplicabilityResolver applicabilityResolver,
        IValidationPackRegistry<IProtocolFeaturePack> protocolFeaturePackRegistry,
        IValidationPackRegistry<IValidationScenarioPack> scenarioPackRegistry,
        IProtocolRuleRegistry protocolRuleRegistry,
        IMcpHttpClient httpClient,
        IAggregateScoringStrategy scoringStrategy,
        IHealthCheckService healthCheckService,
        ITelemetryService telemetryService,
        ILogger<McpValidatorService> logger,
        IValidatorProcessResourceSampler? processResourceSampler = null,
        TimeProvider? timeProvider = null)
    {
        _protocolValidator = protocolValidator ?? throw new ArgumentNullException(nameof(protocolValidator));
        _toolValidator = toolValidator ?? throw new ArgumentNullException(nameof(toolValidator));
        _resourceValidator = resourceValidator ?? throw new ArgumentNullException(nameof(resourceValidator));
        _promptValidator = promptValidator ?? throw new ArgumentNullException(nameof(promptValidator));
        _securityValidator = securityValidator ?? throw new ArgumentNullException(nameof(securityValidator));
        _performanceValidator = performanceValidator ?? throw new ArgumentNullException(nameof(performanceValidator));
        _errorHandlingValidator = errorHandlingValidator ?? throw new ArgumentNullException(nameof(errorHandlingValidator));
        _sessionBuilder = sessionBuilder ?? throw new ArgumentNullException(nameof(sessionBuilder));
        _applicabilityResolver = applicabilityResolver ?? throw new ArgumentNullException(nameof(applicabilityResolver));
        _protocolFeaturePackRegistry = protocolFeaturePackRegistry ?? throw new ArgumentNullException(nameof(protocolFeaturePackRegistry));
        _scenarioPackRegistry = scenarioPackRegistry ?? throw new ArgumentNullException(nameof(scenarioPackRegistry));
        _protocolRuleRegistry = protocolRuleRegistry ?? throw new ArgumentNullException(nameof(protocolRuleRegistry));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _scoringStrategy = scoringStrategy ?? throw new ArgumentNullException(nameof(scoringStrategy));
        _healthCheckService = healthCheckService ?? throw new ArgumentNullException(nameof(healthCheckService));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _processResourceSampler = processResourceSampler ?? new ValidatorProcessResourceSampler();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Validates an MCP server against the specified configuration and scenarios.
    /// </summary>
    /// <param name="configuration">The validation configuration containing server details and test scenarios.</param>
    /// <param name="cancellationToken">Cancellation token to stop the validation process.</param>
    /// <returns>A comprehensive validation result containing all test outcomes.</returns>
    public Task<ValidationResult> ValidateServerAsync(McpValidatorConfiguration configuration, CancellationToken cancellationToken = default)
    {
        return ValidateServerAsync(ValidationRunRequest.Capture(configuration), cancellationToken);
    }

    public async Task<ValidationResult> ValidateServerAsync(ValidationRunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var configuration = request.CreateConfiguration();
        cancellationToken.ThrowIfCancellationRequested();
        var testExecution = configuration.TestExecution ?? new TestExecutionConfig();
        var globalTimeout = testExecution.GlobalTimeoutMinutes;
        if (globalTimeout <= 0 || globalTimeout > ExecutionPolicyDefaults.MaximumTimeoutSeconds / 60)
            throw new ValidationSessionException("GlobalTimeoutMinutes must be a positive, supported total-run deadline.", ValidationStatus.Failed);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(globalTimeout), _timeProvider);
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        cancellationToken = runCancellation.Token;
        using var dispatchBoundary = ValidationDispatchBoundary.Begin(cancellationToken, DateTimeOffset.UtcNow.AddMinutes(globalTimeout));
        using var catalogBudget = ValidationCatalogBudget.BeginRun(request.OperationPolicy.MaxCatalogPayloadCharacters);
        using var invocationScope = ValidationInvocationScope.BeginRun(configuration.Validation.Categories);
        var admissionErrors = ComprehensiveAssessmentRequirements.GetPreflightErrors(configuration, request.ConformanceEvidenceJson != null);
        if (admissionErrors.Count > 0)
            throw new ValidationSessionException(string.Join(" ", admissionErrors), ValidationStatus.Failed);
        using var assessmentJournalOwner = SavedAssessmentJournal.Begin(configuration.Validation.Categories.ToolTesting, configuration.Server, reusePrepared: true);
        var assessmentJournal = assessmentJournalOwner ?? SavedAssessmentJournal.Current;
        using var assessmentCancellation = cancellationToken.Register(() => assessmentJournal?.RecordCancellation());
        OfficialConformanceImportResult? importedConformance = null;
        if (request.ConformanceEvidenceJson != null)
        {
            importedConformance = ConformanceImporter.Import(request.ConformanceEvidenceJson, new OfficialConformanceImportContext
            {
                ExpectedValidationId = request.RequestId,
                ExpectedTargetIdentitySha256 = request.TargetIdentitySha256,
                ExpectedProtocolVersion = AssuranceProfileCatalog.Resolve(configuration.Assurance.Profile).ProfileId == AssuranceProfileCatalog.Comprehensive.ProfileId
                    ? configuration.Server.ProtocolVersion : null
            });
            if (AssuranceProfileCatalog.Resolve(configuration.Assurance.Profile).ProfileId == AssuranceProfileCatalog.Comprehensive.ProfileId &&
                importedConformance.Assessment.VerificationStatus != OfficialConformanceVerificationStatus.Verified)
                throw new ValidationSessionException("Comprehensive assessment requires verified conformance evidence.", ValidationStatus.Failed);
        }
        ControlledIdentityScenarioPack? identityBaselinePack = null;
        if (AssuranceProfileCatalog.Resolve(configuration.Assurance.Profile).ProfileId == AssuranceProfileCatalog.Comprehensive.ProfileId || request.IdentityControls != null)
        {
            if (request.IdentityControls == null)
                throw new ValidationSessionException("Comprehensive assessment requires the selected signed identity security baseline.", ValidationStatus.Failed);
            var assessment = ControlledIdentitySecurityBaseline.VerifyRequirement(request.IdentityControls, request.RequestId,
                request.TargetIdentitySha256, DateTimeOffset.UtcNow, cancellationToken);
            if (!ControlledIdentitySecurityBaseline.HasCompleteSelection(request.IdentityControls))
                throw new ValidationSessionException("The identity security baseline does not select all required control cases.", ValidationStatus.Failed);
            identityBaselinePack = new ControlledIdentityScenarioPack(assessment, request.IdentityControls.Admission);
        }
        ConfigureTransportPolicy(configuration.Server, configuration.Execution, force: true);
        if (!string.Equals(configuration.Server.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
            _httpClient.ConfigureHttpDiscoveryRetries(testExecution.RetryAttempts, testExecution.RetryDelayMs);
        var safeTarget = configuration.Server.CloneWithoutSecrets().Endpoint ?? "Unknown";
        _logger.LogInformation("Starting comprehensive validation for target: {Target}", safeTarget);
        _telemetryService.TrackEvent("ValidationStarted", new Dictionary<string, string> { { "Target", safeTarget } });

        var result = new ValidationResult
        {
            ValidationId = Guid.NewGuid().ToString(),
            StartTime = DateTime.UtcNow,
            ServerConfig = configuration.Server.CloneWithoutSecrets(),
            ValidationConfig = configuration.CloneForDeterministicResult(),
            OverallStatus = ValidationStatus.InProgress,
            ProtocolVersion = configuration.Server.ProtocolVersion
        };
        result.ValidationId = request.RequestId;
        result.Run.TargetIdentitySha256 = request.TargetIdentitySha256;
        result.Run.ExecutionMode = configuration.Execution?.Mode ?? ExecutionMode.Safe;
        result.Run.AssessmentScopeSha256 = ValidationComparisonIdentity.ComputeScopeDigest(configuration);
        var categoryEvidenceProjected = false;
        var scenarioEvidenceProjected = false;
        IReadOnlyList<ScenarioPackExecutionPlan> scenarioPlans = [];
        var assuranceEvaluationAttempted = false;
        var summaryCalculationAttempted = false;
        var processResourcesAtStart = CaptureProcessResources();
        var runStopwatch = System.Diagnostics.Stopwatch.StartNew();
        using var runTelemetry = ValidationObservability.BeginRun(
            result.ValidationId,
            configuration.Execution?.MaxRequests ?? ExecutionPolicyDefaults.DefaultMaxRequests);

        var conformanceAttached = false;
        var conformanceBound = false;
        void AttachConformance()
        {
            if (conformanceAttached || !conformanceBound || importedConformance == null) return;
            conformanceAttached = true;
            var reconciliation = OfficialConformanceReconciler.Reconcile(importedConformance.Assessment, AssuranceClaimProjector.Project(result));
            importedConformance.Assessment.Conflicts.AddRange(reconciliation.Conflicts);
            importedConformance.Assessment.Decisions.AddRange(reconciliation.Decisions);
            if (reconciliation.Conflicts.Count > 0) importedConformance.Assessment.VerificationStatus = OfficialConformanceVerificationStatus.Conflict;
            result.Assessments.OfficialConformance = importedConformance.Assessment;
            result.Evidence.Coverage.AddRange(importedConformance.Coverage);
            result.Evidence.Observations.AddRange(importedConformance.Observations);
        }

        ValidationResult CompleteRun()
        {
            try
            {
                if (assessmentJournal != null)
                {
                    result.ToolValidation ??= new() { Status = result.OverallStatus == ValidationStatus.Cancelled ? TestStatus.Cancelled : TestStatus.Inconclusive };
                    result.ToolValidation.AssessmentCases = assessmentJournal.Evidence;
                    SavedAssessmentPlans.FinalizeResiduals(assessmentJournal.Evidence);
                    if (cancellationToken.IsCancellationRequested)
                        foreach (var item in assessmentJournal.Evidence.Where(item => item.Effect == "not-dispatched"))
                        {
                            item.Outcome = ValidationOutcome.Cancelled;
                            item.Summary = "Cancelled before dispatch; no new target calls or cleanup were admitted.";
                        }
                    if (!assessmentJournal.PersistenceFailed)
                    {
                        try { assessmentJournal.Append(new { kind = "run-terminal", cancelled = cancellationToken.IsCancellationRequested, cases = assessmentJournal.Evidence }); }
                        catch (IOException) { /* The journal latches the failure; retained public evidence must still be projected. */ }
                    }
                    if (assessmentJournal.PersistenceFailed)
                    {
                        result.OverallStatus = ValidationStatus.Error;
                        result.Run.TerminationOutcome = ValidationOutcome.Error;
                        result.CriticalErrors.Add("Private recovery persistence failed; prior write-ahead effects remain uncertain and recovery requires separate approval.");
                    }
                }
                if (!categoryEvidenceProjected && configuration.Validation?.Categories is { } terminalCategories)
                {
                    PopulateProtocolDetails(result);
                    PopulateAssessmentLayers(result);
                    PopulateCoverage(result, terminalCategories, result.OverallStatus);
                    categoryEvidenceProjected = true;
                }
                if (!scenarioEvidenceProjected)
                {
                    FinalizeScenarioPlans(result, scenarioPlans, cancellationToken.IsCancellationRequested);
                    scenarioEvidenceProjected = true;
                }
                if (!assuranceEvaluationAttempted)
                {
                    if (!summaryCalculationAttempted)
                    {
                        summaryCalculationAttempted = true;
                        var terminalStatus = result.OverallStatus;
                        try { CalculateOverallResults(result); }
                        finally { result.OverallStatus = terminalStatus; }
                    }
                    assuranceEvaluationAttempted = true;
                    AttachConformance();
                    result.Assurance = AssuranceAssessmentEngine.Evaluate(
                        result,
                        AssuranceProfileCatalog.Resolve(configuration.Assurance.Profile),
                        new AssuranceEvaluationContext
                        {
                            ExecutionMode = configuration.Execution?.Mode ?? ExecutionMode.Safe,
                            RequiredIdentityControls = request.IdentityControls,
                            RequiredExtensionIds = configuration.Validation?.Extensions ?? []
                        });
                }
            }
            catch (Exception finalizationException)
            {
                result.OverallStatus = ValidationStatus.Error;
                result.CriticalErrors.Add("Validation framework error: retained evidence could not be fully interpreted.");
                _logger.LogError("Partial evidence finalization failed with {ExceptionType}", finalizationException.GetType().Name);
            }
            var processResourcesAtEnd = CaptureProcessResources();
            runStopwatch.Stop();
            result.Summary.CriticalIssues = result.CriticalErrors.Count;
            result.Run.OperationalMetrics = runTelemetry.Complete(runStopwatch.Elapsed.TotalMilliseconds);
            result.Run.OperationalMetrics.CatalogPayloadCharactersReserved = catalogBudget.Reserved;
            result.Run.OperationalMetrics.CatalogPayloadCharacterLimit = catalogBudget.Limit;
            var processorTimeDelta = processResourcesAtStart != null && processResourcesAtEnd != null &&
                processResourcesAtStart.TotalProcessorTime >= TimeSpan.Zero &&
                processResourcesAtEnd.TotalProcessorTime >= processResourcesAtStart.TotalProcessorTime
                    ? (double?)(processResourcesAtEnd.TotalProcessorTime - processResourcesAtStart.TotalProcessorTime).TotalMilliseconds : null;
            result.Run.OperationalMetrics.ValidatorProcessResources = new ValidatorProcessResourceMetrics(
                processorTimeDelta,
                processResourcesAtStart?.WorkingSetBytes > 0 ? processResourcesAtStart.WorkingSetBytes : null,
                processResourcesAtEnd?.WorkingSetBytes > 0 ? processResourcesAtEnd.WorkingSetBytes : null);
            result.Run.OperationalMetrics.EvidenceCoverageRatio = result.Assurance?.EvidenceSummary.EvidenceCoverageRatio
                ?? ValidationEvidenceSummarizer.Summarize(result.Evidence.Coverage).EvidenceCoverageRatio;
            return result;
        }

        var requestedConcurrency = configuration.TestExecution?.EnableParallelExecution == false
            ? 1
            : configuration.TestExecution?.MaxParallelThreads ?? Environment.ProcessorCount;
        var executionConcurrency = configuration.Execution?.MaxConcurrency ?? ExecutionPolicyDefaults.DefaultMaxConcurrency;
        var calibratedConcurrency = Math.Min(
            ValidationCalibration.GetFunctionalProbeConcurrency(configuration.Server, requestedConcurrency), executionConcurrency);
        _httpClient.SetConcurrencyLimit(calibratedConcurrency);

        ValidationSessionContext session;
        try
        {
            using (ValidationObservability.MeasureStage("session.bootstrap"))
            {
                session = await _sessionBuilder.BuildAsync(configuration, cancellationToken);
            }
        }
        catch (ValidationSessionException vex)
        {
            _telemetryService.TrackEvent("ValidationSessionFailed", new Dictionary<string, string>
            {
                { "Target", safeTarget },
                { "Reason", vex.Message }
            });

            result.OverallStatus = vex.Status;
            result.Run.TerminationOutcome = vex.Status switch
            {
                ValidationStatus.Cancelled => ValidationOutcome.Cancelled,
                ValidationStatus.Error => ValidationOutcome.Error,
                _ => ValidationOutcome.Inconclusive
            };
            result.CriticalErrors.Add(vex.Message);
            result.EndTime = DateTime.UtcNow;
            return CompleteRun();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result.OverallStatus = ValidationStatus.Cancelled;
            result.EndTime = DateTime.UtcNow;
            _telemetryService.TrackEvent("ValidationCancelled");
            return CompleteRun();
        }
        catch (OperationCanceledException ex)
        {
            result.OverallStatus = ValidationStatus.Error;
            result.EndTime = DateTime.UtcNow;
            result.CriticalErrors.Add("Validation framework error: an internal operation timed out or was cancelled without caller cancellation.");
            _logger.LogError(ex, "Validation bootstrap failed due to internal cancellation");
            _telemetryService.TrackException(ex);
            return CompleteRun();
        }
        catch (Exception bootstrapException)
        {
            result.OverallStatus = ValidationStatus.Error;
            result.EndTime = DateTime.UtcNow;
            result.CriticalErrors.Add("Validation framework error: session bootstrap failed.");
            _logger.LogError("Validation bootstrap failed with {ExceptionType}", bootstrapException.GetType().Name);
            _telemetryService.TrackEvent("ValidationSessionFailed");
            return CompleteRun();
        }

        try
        {
            // Replace the mutable server config reference with the effective (cloned) instance
            configuration.Server = session.EffectiveServer;
            result.ServerConfig = session.EffectiveServer;
            result.ProtocolVersion = session.ProtocolVersion ?? session.EffectiveServer.ProtocolVersion;
            result.InitializationHandshake = session.InitializationHandshake;
            result.ModernDiscovery = session.ModernDiscovery;
            result.BootstrapHealth = session.BootstrapHealth;
            result.ServerProfile = session.ServerProfile;
            result.ServerProfileSource = session.ServerProfileSource;
            if (importedConformance != null && importedConformance.Assessment.Target.ProtocolVersion != result.ProtocolVersion)
            {
                importedConformance = null;
                result.Run.TerminationOutcome = ValidationOutcome.Inconclusive;
                result.CriticalErrors.Add("Admitted conformance evidence does not match the negotiated protocol; active validation was not started.");
                result.EndTime = DateTime.UtcNow;
                return CompleteRun();
            }

            conformanceBound = importedConformance != null;
            var effectiveConcurrency = Math.Min(
                ValidationCalibration.GetFunctionalProbeConcurrency(session.EffectiveServer, requestedConcurrency), executionConcurrency);
            if (effectiveConcurrency != calibratedConcurrency)
            {
                _httpClient.SetConcurrencyLimit(effectiveConcurrency);
            }

            if (session.CapabilitySnapshot != null)
            {
                result.CapabilitySnapshot = session.CapabilitySnapshot;
                PropagateCapabilitySnapshot(configuration, session.CapabilitySnapshot);
            }

            var selectedClientProfiles = configuration.ClientProfiles?.Profiles?.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray()
                ?? Array.Empty<string>();
            var selectedExtensions = configuration.Validation?.Extensions ?? new List<string>();
            var applicabilityContext = selectedExtensions.Count == 0
                ? _applicabilityResolver.Build(session, configuration, selectedClientProfiles)
                : _applicabilityResolver.Build(session, configuration, selectedClientProfiles, selectedExtensions);
            result.Run.SchemaVersion = applicabilityContext.SchemaVersion;
            result.Run.ApplicabilityContext = applicabilityContext;
            PopulateAppliedPacks(result, applicabilityContext);
            var assertionPack = configuration.Validation?.Categories?.ToolTesting is { } assertionTools &&
                assertionTools.CustomScenarios.Any(scenario => scenario.ResultAssertion != null)
                ? new OperatorResultAssertionScenarioPack(assertionTools) : null;
            if (assertionPack != null) AddAppliedPacks(result.Evidence.AppliedPacks, [assertionPack.Descriptor]);
            var assessmentPack = configuration.Validation?.Categories?.ToolTesting is { AssessmentPlan: not null } assessmentTools
                ? new SavedAssessmentScenarioPack(assessmentTools) : null;
            if (assessmentPack != null) AddAppliedPacks(result.Evidence.AppliedPacks, [assessmentPack.Descriptor]);
            var readWorkload = configuration.Validation?.Categories is { PerformanceTesting.HasReadWorkload: true } workloadCategories
                ? ReadOperationWorkloads.Capture(workloadCategories.PerformanceTesting, workloadCategories.ToolTesting) : null;
            var readWorkloadPack = readWorkload == null ? null : new ReadWorkloadScenarioPack(readWorkload);
            if (readWorkloadPack != null) AddAppliedPacks(result.Evidence.AppliedPacks, [readWorkloadPack.Descriptor]);
            var resolvedScenarioPacks = _scenarioPackRegistry.Resolve(applicabilityContext)
                .Concat(identityBaselinePack == null ? [] : new IValidationScenarioPack[] { identityBaselinePack })
                .Concat(assessmentPack == null ? [] : new IValidationScenarioPack[] { assessmentPack })
                .Concat(readWorkloadPack == null ? [] : new IValidationScenarioPack[] { readWorkloadPack })
                .Concat(assertionPack == null ? [] : new IValidationScenarioPack[] { assertionPack }).ToArray();
            scenarioPlans = resolvedScenarioPacks.Select(pack => new ScenarioPackExecutionPlan(pack.Descriptor)).ToArray();
            var planningFailed = false;
            var plannedScenarioIdentities = new HashSet<(string Layer, string Scope)>();
            for (var packIndex = 0; packIndex < resolvedScenarioPacks.Length; packIndex++)
            {
                try
                {
                    foreach (var scenario in resolvedScenarioPacks[packIndex].GetScenarios())
                    {
                        if (scenario?.Descriptor is not { } descriptor)
                            throw new InvalidOperationException("Scenario planning returned an invalid descriptor.");
                        if (string.IsNullOrWhiteSpace(descriptor.Key.Value) || string.IsNullOrWhiteSpace(descriptor.LayerKey) ||
                            !plannedScenarioIdentities.Add(ScenarioCoverageIdentity(descriptor.LayerKey, descriptor.Key.Value)))
                            throw new InvalidOperationException("Scenario planning returned an empty or ambiguous obligation identity.");
                        scenarioPlans[packIndex].Pending.Enqueue(new PlannedScenario(scenario, descriptor));
                    }
                    scenarioPlans[packIndex].Prepared = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception planningException)
                {
                    planningFailed = true;
                    _logger.LogError("Scenario planning failed with {ExceptionType}", planningException.GetType().Name);
                }
            }
            if (AssuranceProfileCatalog.Resolve(configuration.Assurance.Profile).ProfileId == AssuranceProfileCatalog.Native.ProfileId)
                result.Run.NativeScopeInventory = scenarioPlans.Where(plan => plan.Descriptor.ExtensionId == null)
                    .SelectMany(plan => plan.Pending.Where(scenario =>
                        (scenario.Descriptor.Lane ?? plan.Descriptor.Lane ?? EvaluationLane.Baseline) == EvaluationLane.Baseline))
                    .Select(scenario => new NativeScopeIdentity(scenario.Descriptor.LayerKey, scenario.Descriptor.Key.Value)).ToArray();
            if (planningFailed) throw new InvalidOperationException("Scenario planning did not complete.");

            configuration.Validation ??= new ValidationConfig();
            configuration.Validation.Categories ??= new ValidationScenarios();
            var categories = configuration.Validation.Categories;
            categories.ProtocolCompliance.ModernDiscovery = session.ModernDiscovery?.Payload;
            categories.ProtocolCompliance.AdmittedExecutionMode = configuration.Execution?.Mode ?? ExecutionMode.Safe;

            if (session.AuthDiscovery != null)
            {
                categories.ToolTesting.PreDiscoveredAuth = session.AuthDiscovery;
            }

            foreach (var log in session.SessionLogs)
            {
                result.ExecutionLogs.Add(log);
            }

            _logger.LogInformation("Checking Protocol Compliance Config: {Enabled}", categories.ProtocolCompliance.TestJsonRpcCompliance);
            Func<Task<CategoryOutcome<ComplianceTestResult>?>> collectProtocol = () => categories.ProtocolCompliance.TestJsonRpcCompliance
                ? ExecuteCategoryAsync(
                    "Protocol compliance validation",
                    ct => _protocolValidator.ValidateJsonRpcComplianceAsync(configuration.Server, categories.ProtocolCompliance, ct),
                    ex => new ComplianceTestResult { Status = TestStatus.Error, Score = ScoringConstants.ScoreMinimum, Message = ex.Message },
                    cancellationToken)
                : Task.FromResult<CategoryOutcome<ComplianceTestResult>?>(null);
            Func<Task<CategoryOutcome<ToolTestResult>?>> collectTools = () => categories.ToolTesting.TestToolDiscovery
                ? ExecuteCategoryAsync(
                    "Tool validation",
                    ct => _toolValidator.ValidateToolDiscoveryAsync(configuration.Server, categories.ToolTesting, ct),
                    ex => new ToolTestResult { Status = TestStatus.Error, Score = ScoringConstants.ScoreMinimum, Message = ex.Message },
                    cancellationToken)
                : Task.FromResult<CategoryOutcome<ToolTestResult>?>(null);
            Func<Task<CategoryOutcome<ResourceTestResult>?>> collectResources = () => categories.ResourceTesting.TestResourceDiscovery
                ? ExecuteCategoryAsync(
                    "Resource validation",
                    ct => _resourceValidator.ValidateResourceDiscoveryAsync(configuration.Server, categories.ResourceTesting, ct),
                    ex => new ResourceTestResult { Status = TestStatus.Error, Score = ScoringConstants.ScoreMinimum, Message = ex.Message },
                    cancellationToken)
                : Task.FromResult<CategoryOutcome<ResourceTestResult>?>(null);
            Func<Task<CategoryOutcome<PromptTestResult>?>> collectPrompts = () => categories.PromptTesting.TestPromptDiscovery
                ? ExecuteCategoryAsync(
                    "Prompt validation",
                    ct => _promptValidator.ValidatePromptDiscoveryAsync(configuration.Server, categories.PromptTesting, ct),
                    ex => new PromptTestResult { Status = TestStatus.Error, Score = ScoringConstants.ScoreMinimum, Message = ex.Message },
                    cancellationToken)
                : Task.FromResult<CategoryOutcome<PromptTestResult>?>(null);
            Func<Task<CategoryOutcome<SecurityTestResult>?>> collectSecurity = () => categories.SecurityTesting.TestInputValidation
                ? ExecuteCategoryAsync(
                    "Security testing",
                    ct => _securityValidator.PerformSecurityAssessmentAsync(configuration.Server, categories.SecurityTesting, ct),
                    ex => new SecurityTestResult { Status = TestStatus.Error, Score = ScoringConstants.ScoreMinimum, Message = ex.Message },
                    cancellationToken)
                : Task.FromResult<CategoryOutcome<SecurityTestResult>?>(null);

            if (ShouldCollectCategoriesInParallel(configuration))
            {
                using (ValidationObservability.MeasureStage("validation.categories"))
                {
                    var protocolTask = collectProtocol();
                    var toolTask = collectTools();
                    var resourceTask = collectResources();
                    var promptTask = collectPrompts();
                    var securityTask = collectSecurity();
                    try
                    {
                        await Task.WhenAll(protocolTask, toolTask, resourceTask, promptTask, securityTask);
                    }
                    finally
                    {
                        ApplyCompletedCategory(protocolTask, value => result.ProtocolCompliance = value, result);
                        ApplyCompletedCategory(toolTask, value => result.ToolValidation = value, result);
                        ApplyCompletedCategory(resourceTask, value => result.ResourceTesting = value, result);
                        ApplyCompletedCategory(promptTask, value => result.PromptTesting = value, result);
                        ApplyCompletedCategory(securityTask, value => result.SecurityTesting = value, result);
                    }
                }
            }
            else
            {
                using (ValidationObservability.MeasureStage("validation.categories"))
                {
                    ApplyCategoryOutcome(await collectProtocol(), value => result.ProtocolCompliance = value, result);
                    ApplyCategoryOutcome(await collectTools(), value => result.ToolValidation = value, result);
                    ApplyCategoryOutcome(await collectResources(), value => result.ResourceTesting = value, result);
                    ApplyCategoryOutcome(await collectPrompts(), value => result.PromptTesting = value, result);
                    ApplyCategoryOutcome(await collectSecurity(), value => result.SecurityTesting = value, result);
                }
            }

            if (ValidationCategoryCoverageCatalog.IsErrorHandlingEnabled(categories.ErrorHandling))
            {
                try
                {
                    result.ErrorHandling = await _errorHandlingValidator.ValidateErrorHandlingAsync(
                        configuration.Server,
                        categories.ErrorHandling,
                        cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error-handling validation failed");
                    result.CriticalErrors.Add($"Error-handling validation error: {ex.Message}");
                    result.ErrorHandling = new ErrorHandlingTestResult
                    {
                        Status = TestStatus.Error,
                        Score = ScoringConstants.ScoreMinimum,
                        Message = ex.Message
                    };
                }
            }

            // Performance testing runs after functional validation so load generation
            // cannot cause false negatives in protocol, auth, or capability checks.
            if (categories.PerformanceTesting.HasWork)
            {
                var workloadConcurrency = readWorkload == null ? (int?)null :
                    string.Equals(configuration.Server.Transport, "stdio", StringComparison.OrdinalIgnoreCase) ? 1 :
                    Math.Min(readWorkload.Concurrency, executionConcurrency);
                try
                {
                    if (workloadConcurrency.HasValue)
                        _httpClient.SetConcurrencyLimit(workloadConcurrency.Value);
                    result.PerformanceTesting = categories.PerformanceTesting.HasReadWorkload
                        ? await _performanceValidator.PerformReadWorkloadAsync(configuration.Server,
                            categories.PerformanceTesting, categories.ToolTesting, cancellationToken)
                        : await _performanceValidator.PerformLoadTestingAsync(
                            configuration.Server, categories.PerformanceTesting, cancellationToken);
                    if (result.PerformanceTesting?.ReadWorkload is { } observedWorkload)
                        observedWorkload.EffectiveTransportConcurrency = workloadConcurrency;
                    ValidationCalibration.ApplyPerformanceOutcomeCalibration(configuration.Server, result.PerformanceTesting);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Performance testing failed");
                    result.CriticalErrors.Add($"Performance testing error: {ex.Message}");
                    result.PerformanceTesting = new PerformanceTestResult
                    {
                        Status = TestStatus.Error,
                        MeasurementDisposition = ex is TimeoutException or TaskCanceledException
                            ? PerformanceMeasurementDisposition.TimedOut
                            : PerformanceMeasurementDisposition.Unavailable,
                        Score = ScoringConstants.ScoreMinimum,
                        Message = ex.Message
                    };
                }
                finally
                {
                    if (workloadConcurrency.HasValue)
                        _httpClient.SetConcurrencyLimit(effectiveConcurrency);
                }
            }

            PopulateProtocolDetails(result);
            PopulateAssessmentLayers(result);
            PopulateCoverage(result, categories);
            categoryEvidenceProjected = true;
            using (ValidationObservability.MeasureStage("validation.scenarios"))
            {
                await ExecuteScenarioPacksAsync(result, applicabilityContext, configuration, scenarioPlans, cancellationToken);
                FinalizeScenarioPlans(result, scenarioPlans, cancellationToken.IsCancellationRequested);
                scenarioEvidenceProjected = true;
            }

            // Calculate overall results
            using (ValidationObservability.MeasureStage("validation.scoring"))
            {
                summaryCalculationAttempted = true;
                CalculateOverallResults(result);
            }

            assuranceEvaluationAttempted = true;
            AttachConformance();
            result.Assurance = AssuranceAssessmentEngine.Evaluate(
                result,
                AssuranceProfileCatalog.Resolve(configuration.Assurance.Profile),
                new AssuranceEvaluationContext
                {
                    ExecutionMode = configuration.Execution?.Mode ?? ExecutionMode.Safe,
                    RequiredIdentityControls = request.IdentityControls,
                    RequiredExtensionIds = configuration.Validation.Extensions
                });
            result.OverallStatus = AssuranceAssessmentEngine.DetermineValidationStatus(
                result.Assurance,
                result.CriticalErrors.Count > 0);
            result.Run.TerminationOutcome = result.CriticalErrors.Count > 0 ||
                result.Assurance.Claims.Any(claim => claim.Outcome == AssuranceClaimOutcome.Error)
                ? ValidationOutcome.Error
                : ValidationOutcome.Succeeded;

            // Rewrite hardcoded MCP spec URLs (e.g. /specification/2025-11-25/...) to the
            // protocol version actually negotiated, when that version has an embedded
            // schema bundle. Runs LAST so it covers verdict decisions and evidence
            // observations populated by trust + verdict engines as well as the validator
            // findings/violations themselves.
            try
            {
                var embedded = Mcp.Compliance.Spec.SchemaRegistryProtocolVersions
                    .GetAvailableVersions()
                    .Select(v => v.Value)
                    .ToArray();
                Mcp.Benchmark.Core.Services.SpecReferenceVersionRewriter.Apply(
                    result,
                    result.ProtocolVersion,
                    embedded);
            }
            catch (Exception rewriteEx)
            {
                _logger.LogDebug(rewriteEx, "Spec-reference URL rewrite skipped due to non-fatal error.");
            }

            result.EndTime = DateTime.UtcNow;
            _logger.LogInformation(
                "Validation completed with status {Status}; core {Core}; security {Security}; operations {Operations}",
                result.OverallStatus,
                result.Assurance.Assessments.CoreConformance.Status,
                result.Assurance.Assessments.SecurityAssurance.Status,
                result.Assurance.Assessments.OperationalReadiness.Status);

            _telemetryService.TrackEvent("ValidationCompleted", new Dictionary<string, string>
            {
                { "Status", result.OverallStatus.ToString() },
                { "CoreConformance", result.Assurance.Assessments.CoreConformance.Status.ToString() },
                { "SecurityAssurance", result.Assurance.Assessments.SecurityAssurance.Status.ToString() },
                { "OperationalReadiness", result.Assurance.Assessments.OperationalReadiness.Status.ToString() }
            });

            return CompleteRun();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result.OverallStatus = ValidationStatus.Cancelled;
            result.EndTime = DateTime.UtcNow;
            _logger.LogWarning("Validation was cancelled");
            _telemetryService.TrackEvent("ValidationCancelled");
            return CompleteRun();
        }
        catch (OperationCanceledException ex)
        {
            result.OverallStatus = ValidationStatus.Error;
            result.EndTime = DateTime.UtcNow;
            result.CriticalErrors.Add("Validation framework error: an internal operation timed out or was cancelled without caller cancellation.");
            _logger.LogError(ex, "Validation failed due to internal cancellation");
            _telemetryService.TrackException(ex);
            return CompleteRun();
        }
        catch (Exception ex)
        {
            result.OverallStatus = ValidationStatus.Error;
            result.EndTime = DateTime.UtcNow;
            result.CriticalErrors.Add("Validation framework error: execution or evidence processing failed.");
            _logger.LogError("Validation failed with {ExceptionType}", ex.GetType().Name);
            _telemetryService.TrackEvent("ValidationFrameworkFailed");
            return CompleteRun();
        }
    }

    private async Task<CategoryOutcome<T>?> ExecuteCategoryAsync<T>(
        string categoryName,
        Func<CancellationToken, Task<T>> execute,
        Func<Exception, T> createFailure,
        CancellationToken cancellationToken)
    {
        try
        {
            return new CategoryOutcome<T>(await execute(cancellationToken), null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{CategoryName} failed", categoryName);
            return new CategoryOutcome<T>(createFailure(ex), $"{categoryName} error: {ex.Message}");
        }
    }

    private static void ApplyCompletedCategory<T>(Task<CategoryOutcome<T>?> task, Action<T> apply, ValidationResult result)
    {
        if (task.IsCompletedSuccessfully)
            ApplyCategoryOutcome(task.Result, apply, result);
    }

    private static void ApplyCategoryOutcome<T>(
        CategoryOutcome<T>? outcome,
        Action<T> apply,
        ValidationResult result)
    {
        if (outcome == null)
        {
            return;
        }

        apply(outcome.Value);
        if (!string.IsNullOrWhiteSpace(outcome.CriticalError))
        {
            result.CriticalErrors.Add(outcome.CriticalError);
        }
    }

    private sealed record CategoryOutcome<T>(T Value, string? CriticalError);

    private static bool ShouldCollectCategoriesInParallel(McpValidatorConfiguration configuration)
    {
        return configuration.TestExecution?.EnableParallelExecution == true &&
               !string.Equals(configuration.Server.Transport, "stdio", StringComparison.OrdinalIgnoreCase);
    }

    private void ConfigureTransportPolicy(McpServerConfig serverConfig, ExecutionPolicy? executionPolicy, bool force = false)
    {
        if (!force && _httpClient.IsExecutionPolicyConfigured)
        {
            return;
        }

        var policy = executionPolicy?.Clone() ?? new ExecutionPolicy();
        if (Uri.TryCreate(serverConfig.Endpoint, UriKind.Absolute, out var endpointUri))
        {
            if (policy.AllowedHosts.Count == 0)
            {
                policy.AllowedHosts.Add(NetworkTargetPolicy.NormalizeHost(endpointUri.IdnHost));
            }

            if (policy.AllowedOrigins.Count == 0)
            {
                policy.AllowedOrigins.Add(NetworkTargetPolicy.NormalizeOrigin(endpointUri));
                foreach (var host in policy.AllowedHosts.Where(host => !string.Equals(host, endpointUri.IdnHost, StringComparison.OrdinalIgnoreCase)))
                {
                    policy.AllowedOrigins.Add(NetworkTargetPolicy.CreateHttpsOrigin(host));
                }
            }
        }

        _httpClient.ConfigureExecutionPolicy(policy);
    }

    private static void PropagateCapabilitySnapshot(McpValidatorConfiguration configuration, TransportResult<CapabilitySummary> snapshot)
    {
        var categories = configuration.Validation?.Categories;
        if (categories == null)
        {
            return;
        }

        if (categories.ToolTesting != null)
        {
            categories.ToolTesting.CapabilitySnapshot = snapshot;
        }

        if (categories.ResourceTesting != null)
        {
            categories.ResourceTesting.CapabilitySnapshot = snapshot;
        }

        if (categories.PromptTesting != null)
        {
            categories.PromptTesting.CapabilitySnapshot = snapshot;
        }
    }

    private void PopulateAppliedPacks(ValidationResult result, ValidationApplicabilityContext applicabilityContext)
    {
        AddAppliedPacks(
            result.Evidence.AppliedPacks,
            _protocolFeaturePackRegistry.Resolve(applicabilityContext)
                .Select(pack => pack.Descriptor));

        AddAppliedPacks(
            result.Evidence.AppliedPacks,
            _scenarioPackRegistry.Resolve(applicabilityContext)
                .Select(pack => pack.Descriptor));

        AddAppliedPacks(
            result.Evidence.AppliedPacks,
            _protocolRuleRegistry.GetPacks()
                .Where(pack => ValidationPackApplicabilityMatcher.Matches(pack.Applicability, applicabilityContext))
                .Select(pack => pack.Descriptor));
    }

    private static void AddAppliedPacks(ICollection<ValidationPackDescriptor> target, IEnumerable<ValidationPackDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (target.Any(existing => existing.Key.Equals(descriptor.Key) && existing.Revision.Equals(descriptor.Revision)))
            {
                continue;
            }

            target.Add(descriptor);
        }
    }

    private static void PopulateAssessmentLayers(ValidationResult result)
    {
        result.Assessments.Layers.Clear();

        AddLayer(result.Assessments.Layers, "protocol-core", "Protocol Compliance", result.ProtocolCompliance);
        AddLayer(result.Assessments.Layers, "tool-surface", "Tool Validation", result.ToolValidation);
        AddLayer(result.Assessments.Layers, "resource-surface", "Resource Validation", result.ResourceTesting);
        AddLayer(result.Assessments.Layers, "prompt-surface", "Prompt Validation", result.PromptTesting);
        AddLayer(result.Assessments.Layers, "security-boundaries", "Security Assessment", result.SecurityTesting);
        AddLayer(result.Assessments.Layers, "performance", "Performance Testing", result.PerformanceTesting);
        AddLayer(result.Assessments.Layers, "error-handling", "Error Handling", result.ErrorHandling);
    }

    private static void AddLayer(ICollection<ValidationLayerResult> layers, string layerId, string displayName, TestResultBase? testResult)
    {
        if (testResult == null)
        {
            return;
        }

        layers.Add(new ValidationLayerResult
        {
            LayerId = layerId,
            DisplayName = displayName,
            Status = testResult.Status,
            Summary = testResult.Message,
            Findings = testResult.Findings.ToList()
        });
    }

    private ValidatorProcessResourceSnapshot? CaptureProcessResources()
    {
        try { return _processResourceSampler.Capture(); }
        catch (Exception exception)
        {
            _logger.LogDebug("Validator process resource observation unavailable ({ExceptionType}).", exception.GetType().Name);
            return null;
        }
    }

    private static void PopulateCoverage(ValidationResult result, ValidationScenarios categories, ValidationStatus? terminalStatus = null)
    {
        result.Evidence.Coverage.Clear();

        foreach (var category in ValidationCategoryCoverageCatalog.Get(categories, result))
            AddCoverage(result.Evidence.Coverage, category.LayerId, category.Scope, category.Enabled, category.Result, terminalStatus);
    }

    private static void AddCoverage(
        ICollection<ValidationCoverageDeclaration> coverage,
        string layerId,
        string scope,
        bool enabled,
        TestResultBase? testResult,
        ValidationStatus? terminalStatus)
    {
        if (!enabled)
        {
            coverage.Add(new ValidationCoverageDeclaration
            {
                LayerId = layerId,
                Scope = scope,
                Status = ValidationCoverageStatus.Skipped,
                ObservedOutcome = ValidationOutcome.Skipped,
                Blocker = ValidationEvidenceBlocker.ConfigDisabled,
                Confidence = EvidenceConfidenceLevel.Low,
                Reason = "Validation category disabled by configuration."
            });
            return;
        }

        if (testResult == null)
        {
            coverage.Add(new ValidationCoverageDeclaration
            {
                LayerId = layerId,
                Scope = scope,
                Status = terminalStatus == ValidationStatus.Cancelled ? ValidationCoverageStatus.Blocked : ValidationCoverageStatus.Unavailable,
                ObservedOutcome = terminalStatus == ValidationStatus.Cancelled ? ValidationOutcome.Cancelled : ValidationOutcome.Unavailable,
                Blocker = terminalStatus.HasValue ? ValidationEvidenceBlocker.None : ValidationEvidenceBlocker.Unimplemented,
                Confidence = EvidenceConfidenceLevel.None,
                Reason = terminalStatus.HasValue
                    ? "Run ended before this enabled category produced evidence."
                    : "Validation category did not produce a result."
            });
            return;
        }

        coverage.Add(ValidationCoverageFactory.FromTestStatus(
            layerId,
            scope,
            testResult.Status,
            testResult.Message));
    }

    private sealed record PlannedScenario(IValidationScenario Scenario, ValidationScenarioDescriptor Descriptor);

    private sealed record EmittedScenarioCoverage(
        ValidationCoverageDeclaration Coverage, ICollection<ValidationCoverageDeclaration> Destination,
        ValidationPackDescriptor Pack, ValidationScenarioDescriptor Scenario);

    private static (string Layer, string Scope) ScenarioCoverageIdentity(string layer, string scope) =>
        (layer.ToUpperInvariant(), scope.ToUpperInvariant());

    private sealed class ScenarioPackExecutionPlan(ValidationPackDescriptor descriptor)
    {
        public ValidationPackDescriptor Descriptor { get; } = descriptor;
        public Queue<PlannedScenario> Pending { get; } = new();
        public bool Prepared { get; set; }
        public bool Finalized { get; set; }
        public List<ValidationCoverageDeclaration> ExtensionCoverage { get; } = [];
        public List<ValidationFinding> ExtensionFindings { get; } = [];
    }

    private async Task ExecuteScenarioPacksAsync(
        ValidationResult result,
        ValidationApplicabilityContext applicabilityContext,
        McpValidatorConfiguration configuration,
        IReadOnlyList<ScenarioPackExecutionPlan> plans,
        CancellationToken cancellationToken)
    {
        result.Assessments.Scenarios.Clear();
        result.Assessments.Extensions.Clear();
        result.Evidence.Observations.Clear();
        var reservedScopes = plans.SelectMany(plan => plan.Pending).ToDictionary(
            scenario => ScenarioCoverageIdentity(scenario.Descriptor.LayerKey, scenario.Descriptor.Key.Value));
        var categoryScopes = result.Evidence.Coverage.Select(item => ScenarioCoverageIdentity(item.LayerId, item.Scope)).ToHashSet();
        var emittedScopes = new Dictionary<(string Layer, string Scope), EmittedScenarioCoverage>();

        var scenarioContext = new ValidationScenarioContext
        {
            ServerConfig = result.ServerConfig,
            ApplicabilityContext = applicabilityContext,
            ValidationConfiguration = configuration,
            ValidationResult = result
        };

        foreach (var plan in plans)
        {
            while (plan.Pending.TryPeek(out var scenario))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var execution = await scenario.Scenario.ExecuteAsync(scenarioContext, cancellationToken);
                if (execution?.Scenario?.Findings == null || execution.Coverage == null || execution.Observations == null ||
                    execution.Coverage.Count == 0 ||
                    execution.Scenario.Findings.Any(finding => finding == null) ||
                    execution.Coverage.Any(coverage => coverage == null || !Enum.IsDefined(coverage.Status)) ||
                    execution.Observations.Any(observation => observation == null))
                    throw new InvalidOperationException("Scenario returned malformed evidence.");
                var containerLane = plan.Descriptor.ExtensionId == null ? EvaluationLane.Baseline : EvaluationLane.ExtensionReadiness;
                var expectedLane = scenario.Descriptor.Lane ?? plan.Descriptor.Lane ?? containerLane;
                var coverageIdentities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.Equals(execution.Scenario.ScenarioId, scenario.Descriptor.Key.Value, StringComparison.Ordinal) ||
                    !execution.Coverage.Any(coverage => string.Equals(coverage.Scope, scenario.Descriptor.Key.Value, StringComparison.Ordinal)) ||
                    execution.Coverage.Any(coverage =>
                        !string.Equals(coverage.LayerId, scenario.Descriptor.LayerKey, StringComparison.Ordinal) ||
                        (coverage.Lane ?? containerLane) != expectedLane ||
                        string.IsNullOrWhiteSpace(coverage.Scope) || !coverageIdentities.Add(coverage.Scope) ||
                        categoryScopes.Contains(ScenarioCoverageIdentity(coverage.LayerId, coverage.Scope)) ||
                        reservedScopes.TryGetValue(ScenarioCoverageIdentity(coverage.LayerId, coverage.Scope), out var owner) &&
                            !ReferenceEquals(owner, scenario)))
                    throw new InvalidOperationException("Scenario evidence does not account for its planned obligation identity and lane.");
                var collisions = execution.Coverage.Select(item => ScenarioCoverageIdentity(item.LayerId, item.Scope))
                    .Where(emittedScopes.ContainsKey).ToArray();
                if (collisions.Length > 0)
                {
                    foreach (var identity in collisions)
                    {
                        var existing = emittedScopes[identity];
                        var incoming = execution.Coverage.Single(item => ScenarioCoverageIdentity(item.LayerId, item.Scope) == identity);
                        AddObservations(result.Evidence.Observations,
                        [
                            CreateCoverageConflictObservation(existing.Coverage, existing.Pack, existing.Scenario),
                            CreateCoverageConflictObservation(incoming, plan.Descriptor, scenario.Descriptor)
                        ]);
                        existing.Destination.Remove(existing.Coverage);
                        existing.Destination.Add(new ValidationCoverageDeclaration
                        {
                            LayerId = existing.Coverage.LayerId, Scope = existing.Coverage.Scope,
                            Lane = existing.Coverage.Lane, Origin = existing.Coverage.Origin, ProbeContext = existing.Coverage.ProbeContext,
                            Status = ValidationCoverageStatus.Blocked, ObservedOutcome = ValidationOutcome.Blocked,
                            Confidence = EvidenceConfidenceLevel.None,
                            Reason = "Multiple scenarios claimed this coverage identity; no positive evidence credit is retained."
                        });
                    }
                    throw new InvalidOperationException("Scenario results contain conflicting coverage ownership.");
                }
                ICollection<ValidationCoverageDeclaration> destination = plan.Descriptor.ExtensionId == null
                    ? result.Evidence.Coverage : plan.ExtensionCoverage;
                foreach (var item in execution.Coverage)
                    emittedScopes.Add(ScenarioCoverageIdentity(item.LayerId, item.Scope),
                        new EmittedScenarioCoverage(item, destination, plan.Descriptor, scenario.Descriptor));
                result.Assessments.Scenarios.Add(execution.Scenario);
                if (plan.Descriptor.ExtensionId == null)
                {
                    AddCoverageDeclarations(result.Evidence.Coverage, execution.Coverage);
                }
                else
                {
                    plan.ExtensionCoverage.AddRange(execution.Coverage);
                    plan.ExtensionFindings.AddRange(execution.Scenario.Findings);
                }
                AddObservations(result.Evidence.Observations, execution.Observations);
                plan.Pending.Dequeue();
            }
        }
    }

    private static void FinalizeScenarioPlans(ValidationResult result, IReadOnlyList<ScenarioPackExecutionPlan> plans, bool cancelled)
    {
        foreach (var plan in plans)
        {
            if (plan.Finalized) continue;
            if (!plan.Prepared)
            {
                var planningGap = CreatePendingScenarioCoverage(plan.Descriptor.Key.Value, plan.Descriptor.Key.Value, cancelled,
                    "Scenario inventory could not be completed; remaining scenario identities are unavailable.", plan.Descriptor.Lane);
                if (plan.Descriptor.ExtensionId == null) AddCoverageDeclarations(result.Evidence.Coverage, [planningGap]);
                else plan.ExtensionCoverage.Add(planningGap);
            }
            foreach (var pending in plan.Pending)
            {
                if (pending.Descriptor.LayerKey is SavedAssessmentPlans.LayerId or ReadOperationWorkloads.LayerId)
                {
                    var observed = pending.Descriptor.LayerKey == SavedAssessmentPlans.LayerId
                        ? SavedAssessmentScenarioPack.Project(pending.Descriptor, result, cancelled)
                        : ReadWorkloadScenarioPack.Project(pending.Descriptor, result, cancelled);
                    result.Assessments.Scenarios.Add(observed.Scenario);
                    AddCoverageDeclarations(result.Evidence.Coverage, observed.Coverage);
                    AddObservations(result.Evidence.Observations, observed.Observations);
                    continue;
                }
                var gap = CreatePendingScenarioCoverage(pending.Descriptor.LayerKey, pending.Descriptor.Key.Value, cancelled,
                    "Scenario execution ended before this planned scenario produced complete evidence.", pending.Descriptor.Lane ?? plan.Descriptor.Lane);
                if (plan.Descriptor.ExtensionId == null) AddCoverageDeclarations(result.Evidence.Coverage, [gap]);
                else plan.ExtensionCoverage.Add(gap);
            }
            if (plan.Descriptor.ExtensionId != null)
            {
                result.Assessments.Extensions.Add(BuildExtensionAssessment(
                    plan.Descriptor,
                    plan.ExtensionCoverage,
                    plan.ExtensionFindings));
            }
                    plan.Finalized = true;
        }
    }

    private static ValidationCoverageDeclaration CreatePendingScenarioCoverage(string layerId, string scope, bool cancelled, string reason, EvaluationLane? lane = null) => new()
    {
        Lane = lane,
        LayerId = layerId,
        Scope = scope,
        Status = cancelled ? ValidationCoverageStatus.Blocked : ValidationCoverageStatus.Unavailable,
        ObservedOutcome = cancelled ? ValidationOutcome.Cancelled : ValidationOutcome.Unavailable,
        Confidence = EvidenceConfidenceLevel.None,
        Reason = reason
    };

    private static ExtensionAssessment BuildExtensionAssessment(
        ValidationPackDescriptor descriptor,
        IReadOnlyList<ValidationCoverageDeclaration> coverage,
        IReadOnlyList<ValidationFinding> findings)
    {
        var summary = ValidationEvidenceSummarizer.Summarize(coverage);
        var hasFailure = coverage.Any(item => item.Status == ValidationCoverageStatus.Covered && item.ObservedOutcome == ValidationOutcome.Failed);
        var hasReviewSignal = coverage.Count == 0 || findings.Any(finding => finding.Severity >= ValidationFindingSeverity.Medium) ||
            coverage.Any(ValidationEvidenceSummarizer.IsEvidenceDebt);
        var verdict = descriptor.ExtensionStage switch
        {
            ExtensionLifecycleStage.Beta or ExtensionLifecycleStage.Experimental =>
                hasFailure || hasReviewSignal ? ValidationVerdict.ReviewRequired : ValidationVerdict.ConditionallyAcceptable,
            _ => hasFailure
                ? ValidationVerdict.Reject
                : hasReviewSignal
                    ? ValidationVerdict.ReviewRequired
                    : ValidationVerdict.Trusted
        };

        return new ExtensionAssessment
        {
            ExtensionId = descriptor.ExtensionId!,
            Stage = descriptor.ExtensionStage ?? ExtensionLifecycleStage.Experimental,
            SpecificationRevision = descriptor.SpecificationRevision ?? "unknown",
            SpecificationSha256 = descriptor.SpecificationSha256 ?? new string('0', 64),
            Verdict = verdict,
            EvidenceSummary = summary,
            Coverage = coverage.ToArray(),
            Findings = findings
                .DistinctBy(finding => (finding.RuleId, finding.Component, finding.Summary))
                .ToArray()
        };
    }

    private static ValidationObservation CreateCoverageConflictObservation(
        ValidationCoverageDeclaration coverage, ValidationPackDescriptor pack, ValidationScenarioDescriptor scenario)
    {
        var observation = new ValidationObservation
        {
            Id = "coverage-conflict-" + CanonicalJsonDigest.ComputeObject(new
            {
                Pack = pack.Key.Value, Scenario = scenario.Key.Value, coverage.LayerId, coverage.Scope
            }),
            LayerId = coverage.LayerId, Component = "scenario-framework", ObservationKind = ValidationObservation.CoverageConflictKind,
            ScenarioId = scenario.Key.Value, Lane = coverage.Lane, Origin = EvidenceOrigin.DeterministicAggregation,
            ProbeContexts = coverage.ProbeContext is { } probe ? [probe] : null,
            Metadata =
            {
                ["attribution"] = "validator-framework", ["creditEligible"] = "false",
                ["packId"] = pack.Key.Value, ["packRevision"] = pack.Revision.Value,
                ["scenarioRevision"] = scenario.Revision.Value, [ValidationObservation.CoverageScopeMetadataKey] = coverage.Scope,
                ["returnedStatus"] = coverage.Status.ToString(), ["returnedConfidence"] = coverage.Confidence.ToString(),
                ["returnedBlocker"] = coverage.Blocker.ToString()
            }
        };
        if (coverage.ObservedOutcome is { } outcome) observation.Metadata["returnedOutcome"] = outcome.ToString();
        if (coverage.Reason is { } reason) observation.Metadata["returnedReason"] = reason;
        if (coverage.Lane is { } lane) observation.Metadata["returnedLane"] = lane.ToString();
        if (coverage.Origin is { } origin) observation.Metadata["returnedOrigin"] = origin.ToString();
        return observation;
    }

    private static void AddCoverageDeclarations(
        ICollection<ValidationCoverageDeclaration> target,
        IEnumerable<ValidationCoverageDeclaration> declarations)
    {
        foreach (var declaration in declarations)
        {
            if (target.Any(existing =>
                string.Equals(existing.LayerId, declaration.LayerId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Scope, declaration.Scope, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            target.Add(declaration);
        }
    }

    private static void AddObservations(
        ICollection<ValidationObservation> target,
        IEnumerable<ValidationObservation> observations) =>
        ValidationObservationMerger.AddDistinct(target, observations);

    /// <summary>
    /// Performs a quick health check on the MCP server to verify basic connectivity.
    /// </summary>
    /// <param name="serverConfig">The server configuration for connection details.</param>
    /// <param name="cancellationToken">Cancellation token to stop the health check.</param>
    /// <returns>A simple health check result indicating server availability.</returns>
    public async Task<HealthCheckResult> PerformHealthCheckAsync(McpServerConfig serverConfig, CancellationToken cancellationToken = default)
    {
        ConfigureTransportPolicy(serverConfig, executionPolicy: null);
        return await _healthCheckService.PerformHealthCheckAsync(serverConfig, cancellationToken);
    }

    /// <summary>
    /// Discovers the capabilities and features supported by the MCP server.
    /// </summary>
    /// <param name="serverConfig">The server configuration for connection details.</param>
    /// <param name="cancellationToken">Cancellation token to stop the discovery process.</param>
    /// <returns>A detailed report of server capabilities and supported features.</returns>
    public async Task<ServerCapabilities> DiscoverServerCapabilitiesAsync(McpServerConfig serverConfig, CancellationToken cancellationToken = default)
    {
        ConfigureTransportPolicy(serverConfig, executionPolicy: null);
        _logger.LogInformation("Discovering capabilities for target: {Target}", serverConfig.CloneWithoutSecrets().Endpoint);

        try
        {
            // REAL MCP SDK capability discovery implementation

            // Handle STDIO transport
            if (serverConfig.Transport?.ToLower() == "stdio")
            {
                _logger.LogWarning("STDIO transport capability discovery requires process spawning - not implemented in HTTP validator");
                throw new NotSupportedException("STDIO transport capability discovery requires process-based communication, not HTTP");
            }

            if (string.IsNullOrEmpty(serverConfig.Endpoint))
            {
                throw new ArgumentException("No endpoint specified for HTTP transport capability discovery");
            }

            _httpClient.SetProtocolVersion(serverConfig.ProtocolVersion);
            _httpClient.SetAuthentication(serverConfig.Authentication);

            if (ProtocolEraVersions.IsModern(serverConfig.ProtocolVersion))
            {
                var modernConfiguration = new McpValidatorConfiguration
                {
                    Server = serverConfig.CloneForExecution()
                };
                var session = await _sessionBuilder.BuildAsync(modernConfiguration, cancellationToken);
                var discovery = session.ModernDiscovery?.Payload;
                if (discovery?.IsValid != true)
                {
                    if (!ProtocolEraVersions.IsModern(session.ProtocolVersion))
                    {
                        return BuildLegacyDiscoveredCapabilities(serverConfig, session);
                    }

                    throw new InvalidOperationException(
                        session.ModernDiscovery?.Error ?? "Modern server/discover evidence is unavailable or invalid.");
                }

                var modernCapabilityPayload = session.CapabilitySnapshot?.Payload;
                return new ServerCapabilities
                {
                    ProtocolVersion = session.ProtocolVersion ?? serverConfig.ProtocolVersion ?? "Unknown",
                    Implementation = new ServerImplementation
                    {
                        Name = "Unknown Server",
                        Version = "Unknown",
                        Description = discovery.Instructions ?? "Discovered through modern server/discover."
                    },
                    SupportedTransports = [serverConfig.Transport ?? "http"],
                    SupportedTools = ExtractObservedTools(modernCapabilityPayload?.ToolListResponse, serverConfig, session.EffectiveServer),
                    SupportedResources = ExtractObservedResources(modernCapabilityPayload?.ResourceListResponse),
                    SupportedPrompts = ExtractObservedPrompts(modernCapabilityPayload?.PromptListResponse),
                    AdditionalCapabilities = BuildDiscoveryMetadata(discovery.CapabilityNames, modernCapabilityPayload)
                };
            }

            // REAL HTTP transport capability discovery using MCP initialize
            _logger.LogDebug("Performing REAL MCP capability discovery via initialize and capability validation");
            var initResult = await _httpClient.ValidateInitializeAsync(serverConfig.Endpoint, cancellationToken);

            if (!initResult.IsSuccessful)
            {
                throw new InvalidOperationException($"Failed to initialize MCP server for capability discovery: {initResult.Error}");
            }

            var initPayload = initResult.Payload;

            // REAL capability validation
            var capabilityResult = await _httpClient.ValidateCapabilitiesAsync(serverConfig.Endpoint, cancellationToken);
            var capabilityPayload = capabilityResult.Payload;

            var capabilities = new ServerCapabilities
            {
                ProtocolVersion = initPayload?.ProtocolVersion ?? "Unknown",
                Implementation = new ServerImplementation
                {
                    Name = initPayload?.ServerInfo?.Name ?? "Unknown Server",
                    Version = initPayload?.ServerInfo?.Version ?? "Unknown",
                    Description = "Discovered via REAL MCP protocol communication"
                },
                SupportedTransports = new List<string> { serverConfig.Transport ?? "http" },
                SupportedTools = ExtractObservedTools(capabilityPayload?.ToolListResponse, serverConfig),
                SupportedResources = ExtractObservedResources(capabilityPayload?.ResourceListResponse),
                SupportedPrompts = ExtractObservedPrompts(capabilityPayload?.PromptListResponse),
                AdditionalCapabilities = BuildDiscoveryMetadata(
                    capabilityPayload?.AdvertisedCapabilities ?? [],
                    capabilityPayload)
            };

            _logger.LogInformation(
                "Capability discovery completed with {Tools} tools, {Resources} resources, and {Prompts} prompts observed",
                capabilities.SupportedTools.Count,
                capabilities.SupportedResources.Count,
                capabilities.SupportedPrompts.Count);

            return capabilities;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Capability discovery failed");
            throw;
        }
    }

    private static ServerCapabilities BuildLegacyDiscoveredCapabilities(
        McpServerConfig serverConfig,
        ValidationSessionContext session)
    {
        var initialize = session.InitializationHandshake?.Payload;
        var capabilityPayload = session.CapabilitySnapshot?.Payload;
        return new ServerCapabilities
        {
            ProtocolVersion = session.ProtocolVersion ?? initialize?.ProtocolVersion ?? "Unknown",
            Implementation = new ServerImplementation
            {
                Name = initialize?.ServerInfo?.Name ?? "Unknown Server",
                Version = initialize?.ServerInfo?.Version ?? "Unknown",
                Description = "Discovered through negotiated legacy initialize and list capabilities."
            },
            SupportedTransports = [serverConfig.Transport ?? "http"],
            SupportedTools = ExtractObservedTools(capabilityPayload?.ToolListResponse, serverConfig, session.EffectiveServer),
            SupportedResources = ExtractObservedResources(capabilityPayload?.ResourceListResponse),
            SupportedPrompts = ExtractObservedPrompts(capabilityPayload?.PromptListResponse),
            AdditionalCapabilities = BuildDiscoveryMetadata(
                capabilityPayload?.AdvertisedCapabilities ?? [],
                capabilityPayload)
        };
    }

    private static List<ToolCapability> ExtractObservedTools(JsonRpcResponse? response, McpServerConfig server,
        McpServerConfig? effectiveServer = null)
    {
        var canRetain = Http.McpAuthenticationHelper.CreatePrivateValueRetentionGuard(server);
        var canRetainEffective = effectiveServer == null ? canRetain :
            Http.McpAuthenticationHelper.CreatePrivateValueRetentionGuard(effectiveServer);
        return ExtractObservedItems(response, "tools", "name").Select(item =>
        {
            var tool = new ToolCapability { Name = item.Identity, Description = item.Description };
            tool.InputSchema = RetainMetadata("inputSchema");
            tool.OutputSchema = RetainMetadata("outputSchema");
            tool.Annotations = RetainMetadata("annotations");
            return tool;

            Dictionary<string, object>? RetainMetadata(string name)
            {
                if (!item.ToolMetadata.TryGetProperty(name, out var value))
                {
                    tool.MetadataAvailability[name] = DiscoveryMetadataDisposition.Missing;
                    return null;
                }
                if (value.ValueKind != JsonValueKind.Object)
                {
                    tool.MetadataAvailability[name] = DiscoveryMetadataDisposition.InvalidShape;
                    return null;
                }
                if (!canRetain(value) || !canRetainEffective(value))
                {
                    tool.MetadataAvailability[name] = DiscoveryMetadataDisposition.Withheld;
                    return null;
                }
                tool.MetadataAvailability[name] = DiscoveryMetadataDisposition.Observed;
                return value.EnumerateObject().ToDictionary(property => property.Name,
                    property => (object)property.Value.Clone(), StringComparer.Ordinal);
            }
        }).ToList();
    }

    private static List<ResourceCapability> ExtractObservedResources(JsonRpcResponse? response) =>
        ExtractObservedItems(response, "resources", "uri")
            .Select(item => new ResourceCapability
            {
                UriPattern = item.Identity,
                Description = item.Description,
                SupportedMimeTypes = item.MimeType == null ? [] : [item.MimeType]
            })
            .ToList();

    private static List<PromptCapability> ExtractObservedPrompts(JsonRpcResponse? response) =>
        ExtractObservedItems(response, "prompts", "name")
            .Select(item => new PromptCapability
            {
                Name = item.Identity,
                Description = item.Description
            })
            .ToList();

    private static IReadOnlyList<ObservedDiscoveryItem> ExtractObservedItems(
        JsonRpcResponse? response,
        string collectionName,
        string identityProperty)
    {
        if (string.IsNullOrWhiteSpace(response?.RawJson)) return [];
        if (response.RawJson.Length > ExecutionPolicyDefaults.MaximumResponseBytes ||
            System.Text.Encoding.UTF8.GetByteCount(response.RawJson) > ExecutionPolicyDefaults.MaximumResponseBytes)
            throw new InvalidOperationException("Discovery response exceeded the maximum retained payload size.");
        try
        {
            using var document = JsonDocument.Parse(response.RawJson, new JsonDocumentOptions
            {
                MaxDepth = 64,
                AllowDuplicateProperties = false,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });
            if (!document.RootElement.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty(collectionName, out var collection) ||
                collection.ValueKind != JsonValueKind.Array)
                return [];
            return collection.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty(identityProperty, out var identity) &&
                    identity.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(identity.GetString()))
                .Select(item => new ObservedDiscoveryItem(
                    item.GetProperty(identityProperty).GetString()!,
                    item.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String
                        ? description.GetString()
                        : null,
                    item.TryGetProperty("mimeType", out var mimeType) && mimeType.ValueKind == JsonValueKind.String
                        ? mimeType.GetString()
                        : null,
                    collectionName == "tools" ? item.Clone() : default))
                .GroupBy(item => item.Identity, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(item => item.Identity, StringComparer.Ordinal)
                .ToArray();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Discovery response contains invalid, duplicate or excessively nested JSON.");
        }
    }

    private static Dictionary<string, object> BuildDiscoveryMetadata(
        IEnumerable<string> advertisedCapabilities,
        CapabilitySummary? summary)
    {
        var advertised = advertisedCapabilities.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["advertisedCapabilities"] = advertised,
            ["toolListingSucceeded"] = summary?.ToolListingSucceeded == true,
            ["resourceListingSucceeded"] = summary?.ResourceListingSucceeded == true,
            ["promptListingSucceeded"] = summary?.PromptListingSucceeded == true,
            ["observedToolCount"] = summary?.DiscoveredToolsCount ?? 0,
            ["observedResourceCount"] = summary?.DiscoveredResourcesCount ?? 0,
            ["observedPromptCount"] = summary?.DiscoveredPromptsCount ?? 0
        };
    }

    private sealed record ObservedDiscoveryItem(string Identity, string? Description, string? MimeType, JsonElement ToolMetadata);

    /// <summary>
    /// Validates specific aspects of the MCP server based on the provided test categories.
    /// </summary>
    /// <param name="serverConfig">The server configuration for connection details.</param>
    /// <param name="testCategories">The specific test categories to execute.</param>
    /// <param name="cancellationToken">Cancellation token to stop the validation process.</param>
    /// <returns>Validation results for the specified test categories.</returns>
    public async Task<ValidationResult> ValidateSpecificAspectsAsync(McpServerConfig serverConfig, IEnumerable<TestCategory> testCategories, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Validating specific aspects for target: {Target}", serverConfig.CloneWithoutSecrets().Endpoint);

        // Create a focused configuration based on the specified categories
        var configuration = new McpValidatorConfiguration
        {
            Server = serverConfig
        };

        // Enable only the specified test categories
        var categorySet = new HashSet<TestCategory>(testCategories);

        configuration.Validation.Categories.ProtocolCompliance.TestJsonRpcCompliance = categorySet.Contains(TestCategory.ProtocolCompliance);
        configuration.Validation.Categories.ToolTesting.TestToolDiscovery = categorySet.Contains(TestCategory.ToolValidation);
        configuration.Validation.Categories.SecurityTesting.TestInputValidation = categorySet.Contains(TestCategory.SecurityTesting);
        configuration.Validation.Categories.PerformanceTesting.TestConcurrentRequests = categorySet.Contains(TestCategory.PerformanceTesting);

        return await ValidateServerAsync(configuration, cancellationToken);
    }

    private void PopulateProtocolDetails(ValidationResult result)
    {
        if (result.ProtocolCompliance == null)
        {
            return;
        }

        var compliance = result.ProtocolCompliance;

        if (result.InitializationHandshake is { } handshake)
        {
            var initialization = compliance.Initialization ?? new InitializationTestResult();
            initialization.HandshakeSuccessful = handshake.IsSuccessful;
            initialization.InitializationTimeMs = handshake.Transport.Duration.TotalMilliseconds;
            initialization.ServerInfoProvided = !string.IsNullOrWhiteSpace(handshake.Payload?.ServerInfo?.Name);
            initialization.ClientInfoAccepted = handshake.Payload != null;
            if (!handshake.IsSuccessful && !string.IsNullOrWhiteSpace(handshake.Error))
            {
                initialization.InitializationErrors.Add(handshake.Error);
            }
            compliance.Initialization = initialization;
        }

        var advertisedCapabilities = CapabilitySnapshotUtils
            .ExtractAdvertisedCapabilities(result.InitializationHandshake?.Payload)
            .ToList();
        var capabilityDeclarationsAvailable = CapabilitySnapshotUtils.HasCapabilityDeclarations(result.InitializationHandshake?.Payload);

        if (result.CapabilitySnapshot?.Payload is { } snapshot)
        {
            if (snapshot.CapabilityDeclarationsAvailable)
            {
                advertisedCapabilities = snapshot.AdvertisedCapabilities.ToList();
                capabilityDeclarationsAvailable = true;
            }

            var capability = compliance.CapabilityNegotiation ?? new CapabilityTestResult();
            var implementedCapabilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (snapshot.ToolListingSucceeded) implementedCapabilities.Add(McpSpecConstants.Capabilities.Tools);
            if (snapshot.ResourceListingSucceeded) implementedCapabilities.Add(McpSpecConstants.Capabilities.Resources);
            if (snapshot.PromptListingSucceeded) implementedCapabilities.Add(McpSpecConstants.Capabilities.Prompts);
            AddOptionalImplementedCapabilities(implementedCapabilities, compliance.Findings);

            capability.CapabilityExchangeSuccessful = capabilityDeclarationsAvailable || implementedCapabilities.Any();
            capability.CapabilityComplianceScore = snapshot.Score;
            capability.ImplementedCapabilities = implementedCapabilities
                .OrderBy(static value => value, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (capabilityDeclarationsAvailable || advertisedCapabilities.Any())
            {
                capability.AdvertisedCapabilities = advertisedCapabilities;
                capability.MissingCapabilities = advertisedCapabilities
                    .Where(static capability => !capability.Contains('.', StringComparison.Ordinal))
                    .Except(implementedCapabilities, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            compliance.CapabilityNegotiation = capability;
        }
        else if (compliance.Findings.Any())
        {
            var optionalCapabilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddOptionalImplementedCapabilities(optionalCapabilities, compliance.Findings);

            if (optionalCapabilities.Any() || advertisedCapabilities.Any() || capabilityDeclarationsAvailable)
            {
                compliance.CapabilityNegotiation = new CapabilityTestResult
                {
                    AdvertisedCapabilities = advertisedCapabilities,
                    ImplementedCapabilities = optionalCapabilities
                        .OrderBy(static value => value, StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    MissingCapabilities = advertisedCapabilities
                        .Where(static capability => !capability.Contains('.', StringComparison.Ordinal))
                        .Except(optionalCapabilities, StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    CapabilityExchangeSuccessful = capabilityDeclarationsAvailable || optionalCapabilities.Any()
                };
            }
        }
        else if ((advertisedCapabilities.Any() || capabilityDeclarationsAvailable) && compliance.CapabilityNegotiation == null)
        {
            compliance.CapabilityNegotiation = new CapabilityTestResult
            {
                AdvertisedCapabilities = advertisedCapabilities,
                CapabilityExchangeSuccessful = capabilityDeclarationsAvailable
            };
        }
    }

    private static void AddOptionalImplementedCapabilities(ISet<string> implementedCapabilities, IEnumerable<ValidationFinding> findings)
    {
        foreach (var finding in findings)
        {
            if (!string.Equals(finding.Metadata.GetValueOrDefault("supported"), "true", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var capability = finding.Metadata.GetValueOrDefault("capability");
            if (!string.IsNullOrWhiteSpace(capability))
            {
                implementedCapabilities.Add(capability);
            }
        }
    }

    /// <summary>
    /// Calculates overall validation results and compliance scores.
    /// </summary>
    /// <param name="result">The validation result to calculate scores for.</param>
    private void CalculateOverallResults(ValidationResult result)
    {
        var totalTests = 0;
        var passedTests = 0;
        var failedTests = 0;
        var skippedTests = 0;
        var authRequiredTests = 0;
        var inconclusiveTests = 0;

        // Aggregate protocol compliance results
        if (result.ProtocolCompliance != null)
        {
            totalTests += 1;
            if (result.ProtocolCompliance.Status == TestStatus.Passed) passedTests++;
            else if (result.ProtocolCompliance.Status == TestStatus.Failed) failedTests++;
            else if (result.ProtocolCompliance.Status == TestStatus.Skipped) skippedTests++;
            else if (result.ProtocolCompliance.Status == TestStatus.AuthRequired) authRequiredTests++;
            else if (result.ProtocolCompliance.Status == TestStatus.Inconclusive) inconclusiveTests++;
        }

        // Aggregate tool validation results
        if (result.ToolValidation != null)
        {
            var discoveredTools = result.ToolValidation.DiscoveredToolNames.ToHashSet(StringComparer.Ordinal);
            var recordedTools = result.ToolValidation.ToolResults.Where(tool => discoveredTools.Contains(tool.ToolName)).ToArray();
            AddCatalogOutcomes(result.ToolValidation.ToolsDiscovered, recordedTools.Select(tool => tool.Status), result.ToolValidation.Status);
        }

        if (result.ResourceTesting is { } resources)
            AddCatalogOutcomes(resources.ResourcesDiscovered, resources.ResourceResults.Select(resource => resource.Status), resources.Status);
        if (result.PromptTesting is { } prompts)
            AddCatalogOutcomes(prompts.PromptsDiscovered, prompts.PromptResults.Select(prompt => prompt.Status), prompts.Status);

        void AddCatalogOutcomes(int discovered, IEnumerable<TestStatus> statuses, TestStatus catalogStatus)
        {
            var observed = statuses.ToArray();
            if (observed.Length == 0 && discovered == 0) observed = [catalogStatus];
            totalTests += Math.Max(discovered, observed.Length);
            passedTests += observed.Count(status => status == TestStatus.Passed);
            failedTests += observed.Count(status => status == TestStatus.Failed);
            skippedTests += observed.Count(status => status == TestStatus.Skipped);
            authRequiredTests += observed.Count(status => status == TestStatus.AuthRequired);
            inconclusiveTests += observed.Count(status => status == TestStatus.Inconclusive);
        }

        // Aggregate security testing results
        if (result.SecurityTesting != null)
        {
            totalTests += 1;
            if (result.SecurityTesting.Status == TestStatus.Passed) passedTests++;
            else if (result.SecurityTesting.Status == TestStatus.Failed) failedTests++;
            else if (result.SecurityTesting.Status == TestStatus.Skipped) skippedTests++;
            else if (result.SecurityTesting.Status == TestStatus.AuthRequired) authRequiredTests++;
            else if (result.SecurityTesting.Status == TestStatus.Inconclusive) inconclusiveTests++;
        }

        // Aggregate performance testing results
        if (result.PerformanceTesting != null)
        {
            totalTests += 1;
            if (result.PerformanceTesting.Status == TestStatus.Passed) passedTests++;
            else if (result.PerformanceTesting.Status == TestStatus.Failed) failedTests++;
            else if (result.PerformanceTesting.Status == TestStatus.Skipped) skippedTests++;
            else if (result.PerformanceTesting.Status == TestStatus.AuthRequired) authRequiredTests++;
            else if (result.PerformanceTesting.Status == TestStatus.Inconclusive) inconclusiveTests++;
        }

        if (result.ErrorHandling != null)
        {
            totalTests += 1;
            if (result.ErrorHandling.Status == TestStatus.Passed) passedTests++;
            else if (result.ErrorHandling.Status == TestStatus.Failed) failedTests++;
            else if (result.ErrorHandling.Status == TestStatus.Skipped) skippedTests++;
            else if (result.ErrorHandling.Status == TestStatus.AuthRequired) authRequiredTests++;
            else if (result.ErrorHandling.Status == TestStatus.Inconclusive) inconclusiveTests++;
        }

        // Update summary statistics
        result.Summary.TotalTests = totalTests;
        result.Summary.PassedTests = passedTests;
        result.Summary.FailedTests = failedTests;
        result.Summary.SkippedTests = skippedTests;
        result.Summary.AuthRequiredTests = authRequiredTests;
        result.Summary.InconclusiveTests = inconclusiveTests;
        result.Summary.CriticalIssues = result.CriticalErrors.Count;

        // Use the scoring strategy to calculate the score and status
        var scoringResult = _scoringStrategy.CalculateScore(result);

        result.ComplianceScore = scoringResult.OverallScore;
        result.OverallStatus = scoringResult.Status;
        result.ScoringNotes = scoringResult.ScoringNotes;
        result.ScoringDetails = scoringResult;
        result.Summary.CoverageRatio = scoringResult.CoverageRatio;
        result.Summary.EvidenceConfidenceRatio = scoringResult.EvidenceSummary.EvidenceConfidenceRatio;

        // Generate recommendations based on results
        GenerateRecommendations(result);
        result.Recommendations = result.Recommendations
            .Where(recommendation => !string.IsNullOrWhiteSpace(recommendation))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Generates recommendations based on validation results.
    /// </summary>
    /// <param name="result">The validation result to generate recommendations for.</param>
    private void GenerateRecommendations(ValidationResult result)
    {
        var recommendations = new List<string>();

        recommendations.AddRange(BuildProtocolRecommendations(result));
        recommendations.AddRange(BuildSecurityRecommendations(result));
        recommendations.AddRange(BuildPerformanceRecommendations(result));
        recommendations.AddRange(BuildCatalogFindingRecommendations(result));

        result.Recommendations.AddRange(recommendations
            .Where(recommendation => !string.IsNullOrWhiteSpace(recommendation))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6));
    }

    private static IEnumerable<string> BuildProtocolRecommendations(ValidationResult result)
    {
        if (result.ProtocolCompliance?.Violations?.Any() != true)
        {
            return Array.Empty<string>();
        }

        return result.ProtocolCompliance.Violations
            .Where(violation => !string.IsNullOrWhiteSpace(violation.Recommendation))
            .OrderByDescending(violation => violation.Severity)
            .Select(violation => PrefixRecommendation(
                ValidationRuleSourceClassifier.GetLabel(violation),
                violation.Recommendation!));
    }

    private static IEnumerable<string> BuildSecurityRecommendations(ValidationResult result)
    {
        if (result.SecurityTesting?.Vulnerabilities?.Any() != true)
        {
            return Array.Empty<string>();
        }

        return result.SecurityTesting.Vulnerabilities
            .Where(vulnerability => !string.IsNullOrWhiteSpace(vulnerability.Remediation))
            .OrderByDescending(vulnerability => vulnerability.Severity)
            .Select(vulnerability => PrefixRecommendation("security", vulnerability.Remediation!));
    }

    private static IEnumerable<string> BuildPerformanceRecommendations(ValidationResult result)
    {
        if (result.PerformanceTesting == null)
        {
            return Array.Empty<string>();
        }

        var performance = result.PerformanceTesting;
        if (!PerformanceMeasurementEvaluator.HasObservedMetrics(performance))
        {
            var reason = PerformanceMeasurementEvaluator.GetUnavailableReason(
                performance,
                "Performance measurements were not captured before the run ended.");

            return new[]
            {
                PrefixRecommendation("operational", $"Investigate why the performance probe ended without captured measurements ({reason}) before treating runtime behavior as representative.")
            };
        }

        return performance.Findings
            .Where(finding => finding.Severity > ValidationFindingSeverity.Info && !string.IsNullOrWhiteSpace(finding.Recommendation))
            .OrderByDescending(finding => finding.Severity)
            .Select(finding => PrefixRecommendation(finding.EffectiveSourceLabel, finding.Recommendation!));
    }

    private static IEnumerable<string> BuildCatalogFindingRecommendations(ValidationResult result)
    {
        var recommendations = new List<string>();

        recommendations.AddRange(BuildFindingCoverageRecommendations(
            result.ToolValidation?.ToolResults.SelectMany(tool => tool.Findings)
                .Concat(result.ToolValidation?.Findings ?? Enumerable.Empty<ValidationFinding>()),
            ValidationFindingAggregator.GetToolCatalogSize(result.ToolValidation),
            "tool"));

        recommendations.AddRange(BuildFindingCoverageRecommendations(
            result.PromptTesting?.PromptResults.SelectMany(prompt => prompt.Findings)
                .Concat(result.PromptTesting?.Findings ?? Enumerable.Empty<ValidationFinding>()),
            GetPromptCatalogSize(result.PromptTesting),
            "prompt"));

        recommendations.AddRange(BuildFindingCoverageRecommendations(
            result.ResourceTesting?.ResourceResults.SelectMany(resource => resource.Findings)
                .Concat(result.ResourceTesting?.Findings ?? Enumerable.Empty<ValidationFinding>()),
            GetResourceCatalogSize(result.ResourceTesting),
            "resource"));

        return recommendations;
    }

    private static IEnumerable<string> BuildFindingCoverageRecommendations(IEnumerable<ValidationFinding>? findings, int totalComponents, string componentLabel)
    {
        if (findings == null)
        {
            return Array.Empty<string>();
        }

        return ValidationFindingAggregator.SummarizeFindingsByRule(findings, totalComponents)
            .Where(rollup =>
                rollup.Severity > ValidationFindingSeverity.Info &&
                !string.IsNullOrWhiteSpace(rollup.Recommendation))
            .Select(rollup => PrefixRecommendation(
                rollup.SourceLabel,
                AppendCoverageScope(rollup.Recommendation!, rollup.AffectedComponents, rollup.TotalComponents, componentLabel)));
    }

    private static string AppendCoverageScope(string recommendation, int affectedComponents, int totalComponents, string componentLabel)
    {
        if (affectedComponents <= 0)
        {
            return recommendation;
        }

        var normalized = TrimSentence(recommendation);
        var noun = affectedComponents == 1 ? componentLabel : componentLabel + "s";
        if (totalComponents <= 0)
        {
            return $"{normalized} Gap affects {affectedComponents} {noun}.";
        }

        return $"{normalized} Gap affects {affectedComponents}/{totalComponents} {noun}.";
    }

    private static int GetPromptCatalogSize(PromptTestResult? promptTesting)
    {
        if (promptTesting == null)
        {
            return 0;
        }

        return promptTesting.PromptsDiscovered > 0
            ? promptTesting.PromptsDiscovered
            : promptTesting.PromptResults.Select(prompt => prompt.PromptName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
    }

    private static int GetResourceCatalogSize(ResourceTestResult? resourceTesting)
    {
        if (resourceTesting == null)
        {
            return 0;
        }

        return resourceTesting.ResourcesDiscovered > 0
            ? resourceTesting.ResourcesDiscovered
            : resourceTesting.ResourceResults.Select(resource => resource.ResourceUri)
                .Where(uri => !string.IsNullOrWhiteSpace(uri))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
    }

    private static string PrefixRecommendation(string authority, string recommendation)
    {
        var prefix = string.IsNullOrWhiteSpace(authority)
            ? "Action"
            : char.ToUpperInvariant(authority[0]) + authority[1..].ToLowerInvariant();

        return $"{prefix}: {TrimSentence(recommendation)}";
    }

    private static string TrimSentence(string text)
    {
        return text.Trim().TrimEnd('.');
    }
}
