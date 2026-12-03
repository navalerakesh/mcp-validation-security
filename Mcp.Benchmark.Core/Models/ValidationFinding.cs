namespace Mcp.Benchmark.Core.Models;

public class ValidationFinding
{
    public string RuleId { get; set; } = string.Empty;

    public string Category { get; set; } = string.Empty;

    public string Component { get; set; } = string.Empty;

    public ValidationFindingSeverity Severity { get; set; } = ValidationFindingSeverity.Medium;

    public string Summary { get; set; } = string.Empty;

    public string? Recommendation { get; set; }

    public ValidationRuleSource Source { get; set; } = ValidationRuleSource.Unspecified;

    public string? SpecReference { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ProtocolRuleRequirement? Requirement { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RequirementRevision { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ValidationOutcome? ObservedOutcome { get; set; }

    public Dictionary<string, string> Metadata { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? Score { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExcludedFromAggregate { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ImpactArea>? ImpactAreas { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GateOutcome? GateOverride { get; set; }

    public ValidationRuleSource EffectiveSource => ValidationRuleSourceClassifier.GetSource(this);

    public string EffectiveSourceLabel => ValidationRuleSourceClassifier.GetLabel(this);

    public string? EffectiveSpecReference => ValidationRuleSourceClassifier.GetSpecReference(this);
}

public enum ValidationRuleSource
{
    Unspecified = 0,
    Spec = 1,
    Guideline = 2,
    Heuristic = 3
}

public enum ValidationFindingSeverity
{
    Info = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4
}

public static class ValidationFindingRuleIds
{
    public const string CatalogVersion = "2026-12-02.2";

    private static readonly IReadOnlyDictionary<string, string> VersionedRules = BuildVersionedRules();

    public static IReadOnlyDictionary<string, string> GetVersionedRules() => VersionedRules;

    private static IReadOnlyDictionary<string, string> BuildVersionedRules() =>
        typeof(ValidationFindingRuleIds)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && !field.IsInitOnly && field.FieldType == typeof(string) && field.Name != nameof(CatalogVersion))
            .Select(field => field.GetRawConstantValue() as string)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToDictionary(value => value!, _ => CatalogVersion, StringComparer.Ordinal);

    public const string PerformanceAuthRequiredAdvisory = "MCP.GUIDELINE.PERFORMANCE.AUTH_REQUIRED_ADVISORY";
    public const string PerformanceRecalibratedAfterTransientLimits = "MCP.GUIDELINE.PERFORMANCE.RECALIBRATED_AFTER_TRANSIENT_LIMITS";
    public const string PerformancePublicRemoteAdvisory = "MCP.GUIDELINE.PERFORMANCE.PUBLIC_REMOTE_ADVISORY";
    public const string PerformancePublicRemoteTimeoutAdvisory = "MCP.GUIDELINE.PERFORMANCE.PUBLIC_REMOTE_TIMEOUT_ADVISORY";
    public const string PerformancePublicRemoteRampUp = "MCP.GUIDELINE.PERFORMANCE.PUBLIC_REMOTE_RAMP_UP";
    public const string PerformancePressureSignalsObserved = "MCP.GUIDELINE.PERFORMANCE.PRESSURE_SIGNALS_OBSERVED";
    public const string PerformanceResponseTimeThreshold = "MCP.POLICY.PERFORMANCE.RESPONSE_TIME_THRESHOLD";
    public const string PerformanceCatalogOperationFailed = "MCP.POLICY.PERFORMANCE.CATALOG_OPERATION_FAILED";
    public const string PerformanceMeasurementIntegrity = "MCP.POLICY.PERFORMANCE.MEASUREMENT_INTEGRITY";
    public const string ToolPositiveOperationFailed = "MCP.POLICY.TOOL.POSITIVE_OPERATION_FAILED";
    public const string ProtocolActiveProbesNotRun = "MCP.GUIDELINE.COVERAGE.PROTOCOL_ACTIVE_PROBES_NOT_RUN";

    public const string AuthWwwAuthenticateMissing = "MCP.AUTH.WWW_AUTHENTICATE_MISSING";
    public const string AuthProtectedResourceMetadataMissing = "MCP.AUTH.PROTECTED_RESOURCE_METADATA_MISSING";
    public const string AuthProtectedResourceMetadataInvalid = "MCP.AUTH.PROTECTED_RESOURCE_METADATA_INVALID";
    public const string AuthProtectedResourceMetadataFetchFailed = "MCP.AUTH.PROTECTED_RESOURCE_METADATA_FETCH_FAILED";
    public const string AuthAuthorizationServersMissing = "MCP.AUTH.AUTHORIZATION_SERVERS_MISSING";
    public const string AuthAuthorizationServerInsecure = "MCP.AUTH.AUTHORIZATION_SERVER_INSECURE";
    public const string AuthAuthorizationServerMetadataUnavailable = "MCP.AUTH.AUTHORIZATION_SERVER_METADATA_UNAVAILABLE";
    public const string AuthAuthorizationServerIssuerMismatch = "MCP.AUTH.AUTHORIZATION_SERVER_ISSUER_MISMATCH";
    public const string AuthAuthorizationEndpointInsecure = "MCP.AUTH.AUTHORIZATION_ENDPOINT_INSECURE";
    public const string AuthTokenEndpointInsecure = "MCP.AUTH.TOKEN_ENDPOINT_INSECURE";
    public const string AuthPkceS256Missing = "MCP.AUTH.PKCE_S256_MISSING";
    public const string AuthMetadataBlockedByPolicy = "MCP.COVERAGE.AUTH.METADATA_BLOCKED_BY_POLICY";
    public const string AuthClientRegistrationInvalid = "MCP.AUTH.CLIENT_REGISTRATION_INVALID";
    public const string AuthClientRegistrationMetadataUnavailable = "MCP.AUTH.CLIENT_REGISTRATION_METADATA_UNAVAILABLE";
    public const string AuthLegacyDynamicRegistrationDeclared = "MCP.AUTH.LEGACY_DYNAMIC_REGISTRATION_DECLARED";
    public const string AuthEnterpriseManagedAuthorizationInvalid = "MCP.AUTH.ENTERPRISE_MANAGED_AUTHORIZATION_INVALID";
    public const string AuthInsufficientScopeChallengeInvalid = "MCP.AUTH.INSUFFICIENT_SCOPE_CHALLENGE_INVALID";
    public const string AuthClientMetadataDocumentUnsupported = "MCP.AUTH.CLIENT_METADATA_DOCUMENT_UNSUPPORTED";
    public const string AuthAuthorizationHeaderMissing = "MCP.AUTH.AUTHORIZATION_HEADER_MISSING";
    public const string AuthBearerHeaderUnsupported = "MCP.AUTH.BEARER_HEADER_UNSUPPORTED";
    public const string AuthQueryTokenAccepted = "MCP.AUTH.QUERY_TOKEN_ACCEPTED";
    public const string AuthInvalidTokenStatus = "MCP.AUTH.INVALID_TOKEN_STATUS";
    public const string AuthInvalidTokenAccepted = "MCP.AUTH.INVALID_TOKEN_ACCEPTED";
    public const string AuthWrongAudienceAccepted = "MCP.AUTH.WRONG_AUDIENCE_ACCEPTED";
    public const string AuthTokenPassthroughRisk = "MCP.AUTH.TOKEN_PASSTHROUGH_RISK";
    public const string AuthResourceIndicatorMissing = "MCP.AUTH.RESOURCE_INDICATOR_MISSING";
    /// <summary>
    /// Protected resource metadata document advertises a `resource` URI that does not match the
    /// MCP server endpoint clients are connecting to. Per MCP Authorization §2.5.1.1 + RFC 8707
    /// §2, clients MUST send the canonical server URI in OAuth `resource` parameter — if the
    /// server's declared canonical URI differs from its actual endpoint, audience validation will
    /// reject every legitimate token.
    /// </summary>
    public const string AuthResourceIndicatorMismatch = "MCP.AUTH.RESOURCE_INDICATOR_MISMATCH";

    public const string AiClientCapabilityAdvertisedByServer = "MCP.AI.CLIENT_CAPABILITY_ADVERTISED_BY_SERVER";
    public const string AiSamplingHumanReviewAdvisory = "MCP.AI.SAMPLING.HUMAN_REVIEW_ADVISORY";
    public const string AiRootsBoundaryAdvisory = "MCP.AI.ROOTS.BOUNDARY_ADVISORY";
    public const string AiElicitationConsentAdvisory = "MCP.AI.ELICITATION.CONSENT_ADVISORY";
    public const string AiTasksIsolationAdvisory = "MCP.AI.TASKS.ISOLATION_ADVISORY";
    public const string AiTaskSupportWithoutCapability = "MCP.AI.TASKS.TOOL_SUPPORT_WITHOUT_CAPABILITY";
    public const string ModernExtensionNegotiated = "MCP.MODERN.EXTENSION.NEGOTIATED";
    public const string ModernTasksExtensionNegotiated = "MCP.MODERN.EXTENSION.TASKS_NEGOTIATED";
    public const string AppsToolMetadataMalformed = "MCP.APPS.TOOL.METADATA_MALFORMED";
    public const string AppsResourceUriInvalid = "MCP.APPS.TOOL.RESOURCE_URI_INVALID";
    public const string AppsVisibilityInvalid = "MCP.APPS.TOOL.VISIBILITY_INVALID";
    public const string AppsDeprecatedResourceUri = "MCP.APPS.TOOL.DEPRECATED_RESOURCE_URI";
    public const string AppsFallbackDescriptionMissing = "MCP.APPS.TOOL.FALLBACK_DESCRIPTION_MISSING";
    public const string AppsResourceMimeTypeInvalid = "MCP.APPS.RESOURCE.MIME_TYPE_INVALID";
    public const string AppsCapabilitySettingsInvalid = "MCP.APPS.CAPABILITY.SETTINGS_INVALID";
    public const string AppsResourceReadInvalid = "MCP.APPS.RESOURCE.READ_INVALID";
    public const string AppsCspOriginInvalid = "MCP.APPS.RESOURCE.CSP_ORIGIN_INVALID";
    public const string AppsCspUndeclaredOrigin = "MCP.APPS.RESOURCE.CSP_ORIGIN_UNDECLARED";
    public const string AppsDangerousHtmlContent = "MCP.APPS.RESOURCE.DANGEROUS_HTML_CONTENT";
    public const string AppsPermissionRisk = "MCP.APPS.RESOURCE.PERMISSION_RISK";
    public const string SkillsListResultInvalid = "MCP.SKILLS.LIST.RESULT_INVALID";
    public const string SkillsCacheMetadataMissing = "MCP.SKILLS.LIST.CACHE_METADATA_MISSING";
    public const string SkillsUriInvalid = "MCP.SKILLS.ENTRY.URI_INVALID";
    public const string SkillsFrontmatterInvalid = "MCP.SKILLS.ENTRY.FRONTMATTER_INVALID";
    public const string SkillsNameUriMismatch = "MCP.SKILLS.ENTRY.NAME_URI_MISMATCH";
    public const string SkillsManifestInvalid = "MCP.SKILLS.ENTRY.MANIFEST_INVALID";
    public const string SkillsManifestLimitExceeded = "MCP.SKILLS.ENTRY.MANIFEST_LIMIT_EXCEEDED";
    public const string SkillsDynamicManifestRisk = "MCP.SKILLS.ENTRY.DYNAMIC_MANIFEST_RISK";
    public const string SkillsRiskBearingFrontmatter = "MCP.SKILLS.ENTRY.RISK_BEARING_FRONTMATTER";
    public const string SkillsNameCollision = "MCP.SKILLS.CATALOG.NAME_COLLISION";
    public const string SkillsCapabilitySettingsInvalid = "MCP.SKILLS.CAPABILITY.SETTINGS_INVALID";
    public const string SkillsContentIntegrityMismatch = "MCP.SKILLS.CONTENT.INTEGRITY_MISMATCH";
    public const string SkillsContentReadInvalid = "MCP.SKILLS.CONTENT.READ_INVALID";
    public const string SkillsFrontmatterMismatch = "MCP.SKILLS.CONTENT.FRONTMATTER_MISMATCH";
    public const string SkillsPromptInjectionRisk = "MCP.SKILLS.CONTENT.PROMPT_INJECTION_RISK";
    public const string SkillsSecretRequestRisk = "MCP.SKILLS.CONTENT.SECRET_REQUEST_RISK";
    public const string SkillsCodeExecutionRisk = "MCP.SKILLS.CONTENT.CODE_EXECUTION_RISK";
    public const string ProtocolFeatureDeprecated = "MCP.PROTOCOL.FEATURE.DEPRECATED";
    public const string ProtocolFeatureRemoved = "MCP.PROTOCOL.FEATURE.REMOVED";

    public const string ToolGuidelineDisplayTitleMissing = "MCP.GUIDELINE.TOOL.DISPLAY_TITLE_MISSING";
    public const string ToolGuidelineReadOnlyHintMissing = "MCP.GUIDELINE.TOOL.READONLY_HINT_MISSING";
    public const string ToolGuidelineDestructiveHintMissing = "MCP.GUIDELINE.TOOL.DESTRUCTIVE_HINT_MISSING";
    public const string ToolGuidelineOpenWorldHintMissing = "MCP.GUIDELINE.TOOL.OPENWORLD_HINT_MISSING";
    public const string ToolGuidelineIdempotentHintMissing = "MCP.GUIDELINE.TOOL.IDEMPOTENT_HINT_MISSING";
    public const string ToolGuidelineHintConflict = "MCP.GUIDELINE.TOOL.HINT_CONFLICT";
    public const string ToolListPaginationRecommended = "MCP.GUIDELINE.TOOL.PAGINATION_RECOMMENDED";
    public const string ToolListCursorLoopDetected = "AI.TOOL.PAGINATION.CURSOR_LOOP_DETECTED";
    public const string ToolDestructiveConfirmationGuidanceMissing = "AI.TOOL.SAFETY.CONFIRMATION_GUIDANCE_MISSING";
    public const string ToolNameInvalid = "MCP.TOOL.LIST.NAME_INVALID";
    public const string ToolListItemInvalid = "MCP.TOOL.LIST.ITEM_INVALID";
    // Format constraints from MCP spec §5.1.1 are SHOULDs (1-128 chars, A-Z/a-z/0-9/_-./, etc.),
    // not MUSTs. Use this rule for whitespace/control-character/format issues; reserve
    // ToolNameInvalid for the schema-required missing/empty case.
    public const string ToolNameFormatGuideline = "MCP.GUIDELINE.TOOL.NAME_FORMAT";
    public const string ToolInputSchemaMissing = "MCP.TOOL.LIST.INPUT_SCHEMA_MISSING";
    public const string ToolInputSchemaInvalid = "MCP.TOOL.LIST.INPUT_SCHEMA_INVALID";
    public const string ToolInputSchemaRootTypeInvalid = "MCP.TOOL.LIST.INPUT_SCHEMA_ROOT_TYPE_INVALID";
    public const string ToolOutputSchemaInvalid = "MCP.TOOL.LIST.OUTPUT_SCHEMA_INVALID";
    public const string ToolOutputSchemaRootTypeInvalid = "MCP.TOOL.LIST.OUTPUT_SCHEMA_ROOT_TYPE_INVALID";
    public const string ToolIconInvalid = "MCP.TOOL.LIST.ICON_INVALID";
    public const string ToolExecutionTaskSupportInvalid = "MCP.TOOL.LIST.EXECUTION_TASK_SUPPORT_INVALID";

    public const string ToolCallMissingResultObject = "MCP.TOOL.CALL.RESULT_OBJECT_MISSING";
    public const string ToolCallMissingContentArray = "MCP.TOOL.CALL.CONTENT_ARRAY_MISSING";
    public const string ToolCallContentNotArray = "MCP.TOOL.CALL.CONTENT_NOT_ARRAY";
    public const string ToolCallContentMissingType = "MCP.TOOL.CALL.CONTENT_TYPE_MISSING";
    public const string ToolCallContentInvalidType = "MCP.TOOL.CALL.CONTENT_TYPE_INVALID";
    public const string ToolCallContentMissingText = "MCP.TOOL.CALL.TEXT_CONTENT_TEXT_MISSING";
    public const string ToolCallContentMissingImageData = "MCP.TOOL.CALL.IMAGE_CONTENT_FIELDS_MISSING";
    public const string ToolCallContentMissingAudioData = "MCP.TOOL.CALL.AUDIO_CONTENT_FIELDS_MISSING";
    public const string ToolCallContentMissingResource = "MCP.TOOL.CALL.RESOURCE_CONTENT_MISSING";
    public const string ToolCallMissingIsError = "MCP.TOOL.CALL.ISERROR_MISSING";
    public const string ToolCallResponseValidationFailed = "MCP.TOOL.CALL.RESPONSE_VALIDATION_FAILED";
    public const string ToolCallStructuredContentMissing = "MCP.TOOL.CALL.STRUCTURED_CONTENT_MISSING";
    public const string ToolCallStructuredContentInvalid = "MCP.TOOL.CALL.STRUCTURED_CONTENT_INVALID";
    public const string ToolCallStructuredContentSchemaMismatch = "MCP.TOOL.CALL.STRUCTURED_CONTENT_SCHEMA_MISMATCH";
    public const string ToolLlmFriendliness = "AI.TOOL.ERROR.LLM_FRIENDLINESS";
    public const string AiReadinessMissingParameterDescriptions = "AI.TOOL.SCHEMA.PARAMETER_DESCRIPTION_MISSING";
    public const string AiReadinessVagueStringSchema = "AI.TOOL.SCHEMA.STRING_CONSTRAINT_MISSING";
    public const string AiReadinessRequiredArraySchema = "AI.TOOL.SCHEMA.REQUIRED_ARRAY_SHAPE_MISSING";
    public const string AiReadinessEnumCoverageMissing = "AI.TOOL.SCHEMA.ENUM_COVERAGE_MISSING";
    public const string AiReadinessFormatHintMissing = "AI.TOOL.SCHEMA.FORMAT_HINT_MISSING";
    public const string AiReadinessTokenBudgetExceeded = "AI.TOOL.SCHEMA.TOKEN_BUDGET_EXCEEDED";
    public const string AiReadinessTokenBudgetWarning = "AI.TOOL.SCHEMA.TOKEN_BUDGET_WARNING";
    public const string ResourceMissingUri = "MCP.RESOURCE.LIST.URI_MISSING";
    public const string ResourceListItemInvalid = "MCP.RESOURCE.LIST.ITEM_INVALID";
    public const string ResourceCatalogTruncated = "MCP.COVERAGE.RESOURCE.CATALOG_TRUNCATED";
    public const string ResourceMissingName = "MCP.RESOURCE.LIST.NAME_MISSING";
    public const string ResourceGuidelineMimeTypeMissing = "MCP.GUIDELINE.RESOURCE.MIMETYPE_MISSING";
    public const string ResourceUriSchemeUnclear = "AI.RESOURCE.URI_SCHEME_UNCLEAR";
    public const string ResourceAnnotationInvalid = "MCP.RESOURCE.ANNOTATION_INVALID";
    public const string ResourceReadBlobInvalidBase64 = "MCP.RESOURCE.READ.BLOB_BASE64_INVALID";
    public const string ResourceReadContentUriMismatch = "MCP.RESOURCE.READ.CONTENT_URI_MISMATCH";
    public const string ResourceAccessControlAdvisory = "AI.RESOURCE.ACCESS_CONTROL_ADVISORY";
    public const string ResourceTemplateBoundaryGuidanceMissing = "AI.RESOURCE_TEMPLATE.BOUNDARY_GUIDANCE_MISSING";
    public const string ResourceReadMissingContentArray = "MCP.RESOURCE.READ.CONTENT_ARRAY_MISSING";
    public const string ResourceReadMissingContentUri = "MCP.RESOURCE.READ.CONTENT_URI_MISSING";
    public const string ResourceReadMissingTextOrBlob = "MCP.RESOURCE.READ.CONTENT_PAYLOAD_MISSING";
    public const string ResourceSubscribeAdvertisedButUnsupported = "MCP.RESOURCE.SUBSCRIBE.ADVERTISED_BUT_UNSUPPORTED";
    public const string ResourceTemplateMissingUriTemplate = "MCP.RESOURCE_TEMPLATE.URITEMPLATE_MISSING";
    public const string ResourceTemplateListItemInvalid = "MCP.RESOURCE_TEMPLATE.LIST.ITEM_INVALID";
    public const string ResourceTemplateRequiredNameMissing = "MCP.RESOURCE_TEMPLATE.LIST.NAME_MISSING";
    public const string ResourceTemplateNameMissing = "MCP.GUIDELINE.RESOURCE_TEMPLATE.NAME_MISSING";
    public const string ResourceTemplateDescriptionMissing = "MCP.GUIDELINE.RESOURCE_TEMPLATE.DESCRIPTION_MISSING";
    public const string PromptGuidelineDescriptionMissing = "MCP.GUIDELINE.PROMPT.DESCRIPTION_MISSING";
    public const string PromptGuidelineArgumentDescriptionMissing = "MCP.GUIDELINE.PROMPT.ARGUMENT_DESCRIPTION_MISSING";
    public const string PromptArgumentComplexityGuidanceMissing = "AI.PROMPT.ARGUMENTS.COMPLEXITY_GUIDANCE_MISSING";
    public const string PromptSafetyGuidanceMissing = "AI.PROMPT.SAFETY.CONFIRMATION_GUIDANCE_MISSING";
    public const string PromptInjectionGuidanceMissing = "AI.PROMPT.ARGUMENTS.INJECTION_GUARDRAIL_MISSING";
    public const string PromptInputOutputValidationAdvisory = "AI.PROMPT.INPUT_OUTPUT_VALIDATION_ADVISORY";
    public const string PromptEmbeddedResourceSafetyAdvisory = "AI.PROMPT.EMBEDDED_RESOURCE.SAFETY_ADVISORY";
    public const string PromptAnnotationInvalid = "MCP.PROMPT.ANNOTATION_INVALID";
    public const string PromptContentBlobInvalidBase64 = "MCP.PROMPT.GET.CONTENT_BLOB_BASE64_INVALID";
    public const string PromptEmbeddedResourceInvalid = "MCP.PROMPT.GET.EMBEDDED_RESOURCE_INVALID";
    public const string OptionalCapabilityRootsSupported = "MCP.GUIDELINE.CAPABILITY.ROOTS_SUPPORTED";
    public const string OptionalCapabilityLoggingSupported = "MCP.GUIDELINE.CAPABILITY.LOGGING_SUPPORTED";
    public const string OptionalCapabilitySamplingSupported = "MCP.GUIDELINE.CAPABILITY.SAMPLING_SUPPORTED";
    public const string OptionalCapabilityCompletionsSupported = "MCP.GUIDELINE.CAPABILITY.COMPLETIONS_SUPPORTED";
    public const string OptionalCapabilityLoggingDeclaredButUnsupported = "MCP.GUIDELINE.CAPABILITY.LOGGING_DECLARED_BUT_UNSUPPORTED";
    public const string OptionalCapabilityLoggingSupportedButUndeclared = "MCP.GUIDELINE.CAPABILITY.LOGGING_SUPPORTED_BUT_UNDECLARED";
    public const string OptionalCapabilityCompletionsDeclaredButUnsupported = "MCP.GUIDELINE.CAPABILITY.COMPLETIONS_DECLARED_BUT_UNSUPPORTED";
    public const string OptionalCapabilityCompletionsSupportedButUndeclared = "MCP.GUIDELINE.CAPABILITY.COMPLETIONS_SUPPORTED_BUT_UNDECLARED";
    public const string PromptMissingName = "MCP.PROMPT.LIST.NAME_MISSING";
    public const string PromptListItemInvalid = "MCP.PROMPT.LIST.ITEM_INVALID";
    public const string PromptArgumentsNotArray = "MCP.PROMPT.LIST.ARGUMENTS_NOT_ARRAY";
    public const string PromptArgumentMissingName = "MCP.PROMPT.LIST.ARGUMENT_NAME_MISSING";
    public const string PromptGetMissingMessagesArray = "MCP.PROMPT.GET.MESSAGES_MISSING";
    public const string PromptGetResultInvalid = "MCP.PROMPT.GET.RESULT_INVALID";
    public const string PromptMessageMissingRole = "MCP.PROMPT.GET.MESSAGE_ROLE_MISSING";
    public const string PromptMessageInvalidRole = "MCP.PROMPT.GET.MESSAGE_ROLE_INVALID";
    public const string PromptMessageMissingContent = "MCP.PROMPT.GET.MESSAGE_CONTENT_MISSING";
    public const string PromptContentMissingType = "MCP.PROMPT.GET.CONTENT_TYPE_MISSING";
}

public sealed class ValidationRuleDescriptor
{
    public required string RuleId { get; init; }

    public required ValidationRuleSource Source { get; init; }

    public string? SpecReference { get; init; }
}

public static class ValidationRuleCatalog
{
    private static readonly Dictionary<string, ValidationRuleDescriptor> Descriptors = BuildDescriptors();

    public static ValidationRuleDescriptor? Find(string? ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return null;
        }

        return Descriptors.TryGetValue(ruleId, out var descriptor) ? descriptor : null;
    }

    private static Dictionary<string, ValidationRuleDescriptor> BuildDescriptors()
    {
        var descriptors = new Dictionary<string, ValidationRuleDescriptor>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in McpGuidelineRulePack.GetAll())
        {
            descriptors[rule.RuleId] = GuidelineRule(rule.RuleId);
        }

        descriptors[ValidationFindingRuleIds.ToolListCursorLoopDetected] = HeuristicRule(ValidationFindingRuleIds.ToolListCursorLoopDetected);
        descriptors[ValidationFindingRuleIds.ToolDestructiveConfirmationGuidanceMissing] = HeuristicRule(ValidationFindingRuleIds.ToolDestructiveConfirmationGuidanceMissing);

        descriptors[ValidationFindingRuleIds.ToolNameInvalid] = SpecRule(ValidationFindingRuleIds.ToolNameInvalid);
        descriptors[ValidationFindingRuleIds.ToolListItemInvalid] = SpecRule(ValidationFindingRuleIds.ToolListItemInvalid);
        descriptors[ValidationFindingRuleIds.ToolNameFormatGuideline] = GuidelineRule(ValidationFindingRuleIds.ToolNameFormatGuideline);
        descriptors[ValidationFindingRuleIds.ToolPositiveOperationFailed] = GuidelineRule(ValidationFindingRuleIds.ToolPositiveOperationFailed);
        descriptors[ValidationFindingRuleIds.ToolInputSchemaMissing] = SpecRule(ValidationFindingRuleIds.ToolInputSchemaMissing);
        descriptors[ValidationFindingRuleIds.ToolInputSchemaInvalid] = SpecRule(ValidationFindingRuleIds.ToolInputSchemaInvalid);
        descriptors[ValidationFindingRuleIds.ToolInputSchemaRootTypeInvalid] = SpecRule(ValidationFindingRuleIds.ToolInputSchemaRootTypeInvalid);
        descriptors[ValidationFindingRuleIds.ToolOutputSchemaInvalid] = SpecRule(ValidationFindingRuleIds.ToolOutputSchemaInvalid);
        descriptors[ValidationFindingRuleIds.ToolOutputSchemaRootTypeInvalid] = SpecRule(ValidationFindingRuleIds.ToolOutputSchemaRootTypeInvalid);
        descriptors[ValidationFindingRuleIds.ToolIconInvalid] = SpecRule(ValidationFindingRuleIds.ToolIconInvalid);
        descriptors[ValidationFindingRuleIds.ToolExecutionTaskSupportInvalid] = SpecRule(ValidationFindingRuleIds.ToolExecutionTaskSupportInvalid);

        descriptors[ValidationFindingRuleIds.ToolCallMissingResultObject] = SpecRule(ValidationFindingRuleIds.ToolCallMissingResultObject);
        descriptors[ValidationFindingRuleIds.ToolCallMissingContentArray] = SpecRule(ValidationFindingRuleIds.ToolCallMissingContentArray);
        descriptors[ValidationFindingRuleIds.ToolCallContentNotArray] = SpecRule(ValidationFindingRuleIds.ToolCallContentNotArray);
        descriptors[ValidationFindingRuleIds.ToolCallContentMissingType] = SpecRule(ValidationFindingRuleIds.ToolCallContentMissingType);
        descriptors[ValidationFindingRuleIds.ToolCallContentInvalidType] = SpecRule(ValidationFindingRuleIds.ToolCallContentInvalidType);
        descriptors[ValidationFindingRuleIds.ToolCallContentMissingText] = SpecRule(ValidationFindingRuleIds.ToolCallContentMissingText);
        descriptors[ValidationFindingRuleIds.ToolCallContentMissingImageData] = SpecRule(ValidationFindingRuleIds.ToolCallContentMissingImageData);
        descriptors[ValidationFindingRuleIds.ToolCallContentMissingAudioData] = SpecRule(ValidationFindingRuleIds.ToolCallContentMissingAudioData);
        descriptors[ValidationFindingRuleIds.ToolCallContentMissingResource] = SpecRule(ValidationFindingRuleIds.ToolCallContentMissingResource);
        // ToolCallMissingIsError is intentionally NOT registered as a Spec rule:
        // MCP spec marks 'isError' as optional with default false. The constant remains
        // for legacy/test reference only and is never emitted by validators.
        descriptors[ValidationFindingRuleIds.ToolCallResponseValidationFailed] = SpecRule(ValidationFindingRuleIds.ToolCallResponseValidationFailed);
        descriptors[ValidationFindingRuleIds.ToolCallStructuredContentMissing] = SpecRule(ValidationFindingRuleIds.ToolCallStructuredContentMissing);
        descriptors[ValidationFindingRuleIds.ToolCallStructuredContentInvalid] = SpecRule(ValidationFindingRuleIds.ToolCallStructuredContentInvalid);
        descriptors[ValidationFindingRuleIds.ToolCallStructuredContentSchemaMismatch] = SpecRule(ValidationFindingRuleIds.ToolCallStructuredContentSchemaMismatch);

        descriptors[ValidationFindingRuleIds.ToolLlmFriendliness] = HeuristicRule(ValidationFindingRuleIds.ToolLlmFriendliness);
        descriptors[ValidationFindingRuleIds.AiReadinessMissingParameterDescriptions] = HeuristicRule(ValidationFindingRuleIds.AiReadinessMissingParameterDescriptions);
        descriptors[ValidationFindingRuleIds.AiReadinessVagueStringSchema] = HeuristicRule(ValidationFindingRuleIds.AiReadinessVagueStringSchema);
        descriptors[ValidationFindingRuleIds.AiReadinessRequiredArraySchema] = HeuristicRule(ValidationFindingRuleIds.AiReadinessRequiredArraySchema);
        descriptors[ValidationFindingRuleIds.AiReadinessEnumCoverageMissing] = HeuristicRule(ValidationFindingRuleIds.AiReadinessEnumCoverageMissing);
        descriptors[ValidationFindingRuleIds.AiReadinessFormatHintMissing] = HeuristicRule(ValidationFindingRuleIds.AiReadinessFormatHintMissing);
        descriptors[ValidationFindingRuleIds.AiReadinessTokenBudgetExceeded] = HeuristicRule(ValidationFindingRuleIds.AiReadinessTokenBudgetExceeded);
        descriptors[ValidationFindingRuleIds.AiReadinessTokenBudgetWarning] = HeuristicRule(ValidationFindingRuleIds.AiReadinessTokenBudgetWarning);
        descriptors[ValidationFindingRuleIds.AiClientCapabilityAdvertisedByServer] = HeuristicRule(ValidationFindingRuleIds.AiClientCapabilityAdvertisedByServer);
        descriptors[ValidationFindingRuleIds.AiSamplingHumanReviewAdvisory] = HeuristicRule(ValidationFindingRuleIds.AiSamplingHumanReviewAdvisory);
        descriptors[ValidationFindingRuleIds.AiRootsBoundaryAdvisory] = HeuristicRule(ValidationFindingRuleIds.AiRootsBoundaryAdvisory);
        descriptors[ValidationFindingRuleIds.AiElicitationConsentAdvisory] = HeuristicRule(ValidationFindingRuleIds.AiElicitationConsentAdvisory);
        descriptors[ValidationFindingRuleIds.AiTasksIsolationAdvisory] = HeuristicRule(ValidationFindingRuleIds.AiTasksIsolationAdvisory);
        descriptors[ValidationFindingRuleIds.AiTaskSupportWithoutCapability] = HeuristicRule(ValidationFindingRuleIds.AiTaskSupportWithoutCapability);

        descriptors[ValidationFindingRuleIds.ResourceMissingUri] = SpecRule(ValidationFindingRuleIds.ResourceMissingUri);
        descriptors[ValidationFindingRuleIds.ResourceListItemInvalid] = SpecRule(ValidationFindingRuleIds.ResourceListItemInvalid);
        descriptors[ValidationFindingRuleIds.ResourceTemplateListItemInvalid] = SpecRule(ValidationFindingRuleIds.ResourceTemplateListItemInvalid);
        descriptors[ValidationFindingRuleIds.ResourceTemplateRequiredNameMissing] = SpecRule(ValidationFindingRuleIds.ResourceTemplateRequiredNameMissing);
        descriptors[ValidationFindingRuleIds.PromptListItemInvalid] = SpecRule(ValidationFindingRuleIds.PromptListItemInvalid);
        descriptors[ValidationFindingRuleIds.ResourceMissingName] = SpecRule(ValidationFindingRuleIds.ResourceMissingName);
        descriptors[ValidationFindingRuleIds.ResourceUriSchemeUnclear] = HeuristicRule(ValidationFindingRuleIds.ResourceUriSchemeUnclear);
        descriptors[ValidationFindingRuleIds.ResourceAnnotationInvalid] = SpecRule(ValidationFindingRuleIds.ResourceAnnotationInvalid);
        descriptors[ValidationFindingRuleIds.ResourceReadBlobInvalidBase64] = SpecRule(ValidationFindingRuleIds.ResourceReadBlobInvalidBase64);
        descriptors[ValidationFindingRuleIds.ResourceReadContentUriMismatch] = HeuristicRule(ValidationFindingRuleIds.ResourceReadContentUriMismatch);
        descriptors[ValidationFindingRuleIds.ResourceAccessControlAdvisory] = HeuristicRule(ValidationFindingRuleIds.ResourceAccessControlAdvisory);
        descriptors[ValidationFindingRuleIds.ResourceTemplateBoundaryGuidanceMissing] = HeuristicRule(ValidationFindingRuleIds.ResourceTemplateBoundaryGuidanceMissing);
        descriptors[ValidationFindingRuleIds.ResourceReadMissingContentArray] = SpecRule(ValidationFindingRuleIds.ResourceReadMissingContentArray);
        descriptors[ValidationFindingRuleIds.ResourceReadMissingContentUri] = SpecRule(ValidationFindingRuleIds.ResourceReadMissingContentUri);
        descriptors[ValidationFindingRuleIds.ResourceReadMissingTextOrBlob] = SpecRule(ValidationFindingRuleIds.ResourceReadMissingTextOrBlob);
        descriptors[ValidationFindingRuleIds.ResourceSubscribeAdvertisedButUnsupported] = SpecRule(ValidationFindingRuleIds.ResourceSubscribeAdvertisedButUnsupported);
        descriptors[ValidationFindingRuleIds.ResourceTemplateMissingUriTemplate] = SpecRule(ValidationFindingRuleIds.ResourceTemplateMissingUriTemplate);

        descriptors[ValidationFindingRuleIds.PromptArgumentComplexityGuidanceMissing] = HeuristicRule(ValidationFindingRuleIds.PromptArgumentComplexityGuidanceMissing);
        descriptors[ValidationFindingRuleIds.PromptSafetyGuidanceMissing] = HeuristicRule(ValidationFindingRuleIds.PromptSafetyGuidanceMissing);
        descriptors[ValidationFindingRuleIds.PromptInjectionGuidanceMissing] = HeuristicRule(ValidationFindingRuleIds.PromptInjectionGuidanceMissing);
        descriptors[ValidationFindingRuleIds.PromptInputOutputValidationAdvisory] = HeuristicRule(ValidationFindingRuleIds.PromptInputOutputValidationAdvisory);
        descriptors[ValidationFindingRuleIds.PromptEmbeddedResourceSafetyAdvisory] = HeuristicRule(ValidationFindingRuleIds.PromptEmbeddedResourceSafetyAdvisory);
        descriptors[ValidationFindingRuleIds.PromptAnnotationInvalid] = SpecRule(ValidationFindingRuleIds.PromptAnnotationInvalid);
        descriptors[ValidationFindingRuleIds.PromptContentBlobInvalidBase64] = SpecRule(ValidationFindingRuleIds.PromptContentBlobInvalidBase64);
        descriptors[ValidationFindingRuleIds.PromptEmbeddedResourceInvalid] = SpecRule(ValidationFindingRuleIds.PromptEmbeddedResourceInvalid);
        descriptors[ValidationFindingRuleIds.PromptMissingName] = SpecRule(ValidationFindingRuleIds.PromptMissingName);
        descriptors[ValidationFindingRuleIds.PromptArgumentsNotArray] = SpecRule(ValidationFindingRuleIds.PromptArgumentsNotArray);
        descriptors[ValidationFindingRuleIds.PromptArgumentMissingName] = SpecRule(ValidationFindingRuleIds.PromptArgumentMissingName);
        descriptors[ValidationFindingRuleIds.PromptGetMissingMessagesArray] = SpecRule(ValidationFindingRuleIds.PromptGetMissingMessagesArray);
        descriptors[ValidationFindingRuleIds.PromptGetResultInvalid] = SpecRule(ValidationFindingRuleIds.PromptGetResultInvalid);
        descriptors[ValidationFindingRuleIds.PromptMessageMissingRole] = SpecRule(ValidationFindingRuleIds.PromptMessageMissingRole);
        descriptors[ValidationFindingRuleIds.PromptMessageInvalidRole] = SpecRule(ValidationFindingRuleIds.PromptMessageInvalidRole);
        descriptors[ValidationFindingRuleIds.PromptMessageMissingContent] = SpecRule(ValidationFindingRuleIds.PromptMessageMissingContent);
        descriptors[ValidationFindingRuleIds.PromptContentMissingType] = SpecRule(ValidationFindingRuleIds.PromptContentMissingType);

        return descriptors;
    }

    private static ValidationRuleDescriptor SpecRule(string ruleId) => new()
    {
        RuleId = ruleId,
        Source = ValidationRuleSource.Spec
    };

    private static ValidationRuleDescriptor GuidelineRule(string ruleId) => new()
    {
        RuleId = ruleId,
        Source = ValidationRuleSource.Guideline
    };

    private static ValidationRuleDescriptor HeuristicRule(string ruleId) => new()
    {
        RuleId = ruleId,
        Source = ValidationRuleSource.Heuristic
    };
}

public static class ValidationRuleSourceClassifier
{
    public static ValidationRuleSource GetSource(ValidationFinding finding)
    {
        if (finding.Source != ValidationRuleSource.Unspecified)
        {
            return finding.Source;
        }

        var descriptor = ValidationRuleCatalog.Find(finding.RuleId);
        if (descriptor != null)
        {
            return descriptor.Source;
        }

        return InferSource(finding.RuleId, finding.Category);
    }

    public static ValidationRuleSource GetSource(ComplianceViolation _) => ValidationRuleSource.Spec;

    public static ValidationRuleSource GetSource(SecurityVulnerability _) => ValidationRuleSource.Heuristic;

    public static string GetLabel(ValidationFinding finding) => GetLabel(GetSource(finding));

    public static string GetLabel(ComplianceViolation violation) => GetLabel(GetSource(violation));

    public static string GetLabel(SecurityVulnerability vulnerability) => GetLabel(GetSource(vulnerability));

    public static string? GetSpecReference(ValidationFinding finding)
    {
        if (!string.IsNullOrWhiteSpace(finding.SpecReference))
        {
            return finding.SpecReference;
        }

        if (finding.Metadata.TryGetValue("specReference", out var metadataSpecReference) &&
            !string.IsNullOrWhiteSpace(metadataSpecReference))
        {
            return metadataSpecReference;
        }

        return ValidationRuleCatalog.Find(finding.RuleId)?.SpecReference;
    }

    public static string GetLabel(ValidationRuleSource source)
    {
        return Mcp.Benchmark.Core.Services.ValidationAuthorityHierarchy.GetMachineLabel(source);
    }

    private static ValidationRuleSource InferSource(string? ruleId, string? category)
    {
        if (!string.IsNullOrWhiteSpace(ruleId))
        {
            if (ruleId.StartsWith("MCP.GUIDELINE.", StringComparison.OrdinalIgnoreCase))
            {
                return ValidationRuleSource.Guideline;
            }

            if (ruleId.StartsWith("AI.", StringComparison.OrdinalIgnoreCase))
            {
                return ValidationRuleSource.Heuristic;
            }

            if (ruleId.StartsWith("MCP.", StringComparison.OrdinalIgnoreCase))
            {
                return ValidationRuleSource.Spec;
            }
        }

        if (!string.IsNullOrWhiteSpace(category) &&
            category.Contains("guideline", StringComparison.OrdinalIgnoreCase))
        {
            return ValidationRuleSource.Guideline;
        }

        return ValidationRuleSource.Heuristic;
    }
}