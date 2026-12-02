using System.Text.Json;
using Microsoft.Extensions.Logging;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Services;

using Mcp.Benchmark.Infrastructure.Strategies.Scoring;
using Mcp.Compliance.Spec;
using Mcp.Benchmark.Infrastructure.Utilities;

namespace Mcp.Benchmark.Infrastructure.Validators;

public class ResourceValidator : BaseValidator<ResourceValidator>, IResourceValidator
{
    private readonly IMcpHttpClient _httpClient;
    private readonly ISchemaValidator _schemaValidator;
    private readonly IScoringStrategy<ResourceTestResult> _scoringStrategy;
    private readonly ISchemaRegistry _schemaRegistry;
    private readonly IContentSafetyAnalyzer _contentSafetyAnalyzer;

    public ResourceValidator(ILogger<ResourceValidator> logger, IMcpHttpClient httpClient, ISchemaValidator schemaValidator, ISchemaRegistry schemaRegistry, IContentSafetyAnalyzer contentSafetyAnalyzer)
        : base(logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _schemaValidator = schemaValidator ?? throw new ArgumentNullException(nameof(schemaValidator));
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _contentSafetyAnalyzer = contentSafetyAnalyzer ?? throw new ArgumentNullException(nameof(contentSafetyAnalyzer));
        _scoringStrategy = new ResourceScoringStrategy();
    }

    public async Task<ResourceTestResult> ValidateResourceDiscoveryAsync(McpServerConfig serverConfig, ResourceTestingConfig config, CancellationToken cancellationToken = default)
    {
        var selection = InvocationSelection.Capture(config.SpecificResources);
        var completed = await ExecuteValidationAsync<ResourceTestResult>(serverConfig, "Resource Discovery", async (result, ct) =>
        {
            var capabilitySnapshot = config.CapabilitySnapshot;
            var cachedResponse = CapabilitySnapshotUtils.CloneResponse(capabilitySnapshot?.Payload?.ResourceListResponse);
            var templateSpecFailure = false;

            if (CapabilitySnapshotUtils.IsCapabilityExplicitlyNotAdvertised(capabilitySnapshot, McpSpecConstants.Capabilities.Resources))
            {
                result.Status = TestStatus.Skipped;
                result.Score = 100.0;
                result.Message = "Server does not advertise the resources capability.";
                result.Issues.Add("Resources capability was not advertised during initialize; resources/list, resources/read, templates, and subscription probes were skipped.");
                return result;
            }

            // Test resources/list
            var response = cachedResponse;
            if (response == null)
            {
                response = await _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ResourcesList, null, ct);
            }

            // MCP spec allows both public and auth-protected servers
            var authChallenge = AuthenticationChallengeInterpreter.Inspect(response);
            if (authChallenge.RequiresAuthentication)
            {
                result.Status = TestStatus.AuthRequired;
                result.ResourcesDiscovered = 0;
                result.Score = 0;
                result.Issues.Add(authChallenge.HasWwwAuthenticateHeader
                    ? "Auth required: server returned an authentication challenge; resource contents were not validated."
                    : "Auth required: server rejected resource discovery but did not include WWW-Authenticate metadata.");
                return result;
            }

            if (ContentExecutionEvidence.IsMethodNotFound(response, serverConfig.ProtocolVersion, _schemaRegistry, _schemaValidator))
            {
                var advertised = CapabilitySnapshotUtils.IsCapabilityAdvertised(capabilitySnapshot, McpSpecConstants.Capabilities.Resources);
                result.Status = advertised ? TestStatus.Failed : TestStatus.Inconclusive;
                result.ResourcesDiscovered = 0;
                result.Score = 0;
                result.CatalogEnumeration = new CatalogEnumerationEvidence
                { PageAttempts = 1, Termination = CatalogEnumerationTermination.TransportFailure };
                result.Issues.Add(advertised
                    ? "The advertised resources capability contradicts resources/list returning MethodNotFound."
                    : "resources/list returned MethodNotFound without capability declarations; resource absence is not established.");
                return result;
            }

            if (!response.IsSuccess)
            {
                result.Status = TestStatus.Inconclusive;
                result.CatalogEnumeration = new CatalogEnumerationEvidence
                { PageAttempts = 1, Termination = CatalogEnumerationTermination.TransportFailure };
                result.Issues.Add($"Resource catalog enumeration did not obtain a successful response ({ValidationReliability.DescribeRetryableResponse(response, "no target response")}); resource contracts remain unverified.");
                return result;
            }

            var rawJson = response.RawJson ?? "{}";
            result.CatalogEnumeration = new CatalogEnumerationEvidence();
            result.DiscoveredResourceUris = [];
            var catalogTruncated = false;
            var maxResources = Math.Clamp(config.MaxResources, 1, CatalogEnumerationLimits.MaximumItems);
            var selectionResolved = !selection.IsRestricted;
            {
                var catalog = BoundedCatalogReader.ReadAsync(response, "resources", maxResources,
                    result.CatalogEnumeration, result.Issues,
                    (cursor, token) => _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ResourcesList,
                        new { cursor }, serverConfig.Authentication, token), ct);
                await foreach (var resource in SelectedCatalogReader.ReadAsync(catalog, selection, "uri", ValidationConstants.Methods.ResourcesRead,
                    result.CatalogEnumeration, resolved => selectionResolved = resolved, ct))
                {
                    result.ResourcesDiscovered = checked((int)result.CatalogEnumeration.RawItemsObserved);
                    ct.ThrowIfCancellationRequested();
                    var resourceResult = new IndividualResourceResult
                    {
                        DiscoveredCorrectly = true,
                        MetadataValid = true
                    };

                    if (CatalogMetadataGuard.HasMalformedText(resource, "uri", "name", "description", "mimeType"))
                    {
                        result.CatalogEnumeration.RejectedItems++;
                        resourceResult.MetadataValid = false;
                        resourceResult.Status = TestStatus.Failed;
                        resourceResult.AddFinding(new ValidationFinding
                        {
                            RuleId = ValidationFindingRuleIds.ResourceListItemInvalid,
                            Category = "ProtocolCompliance",
                            Component = ValidationConstants.Methods.ResourcesList,
                            Severity = ValidationFindingSeverity.High,
                            Summary = "Resource catalog item has an invalid object or metadata field type.",
                            Recommendation = "Return resource metadata objects with string uri, name and optional descriptive fields."
                        }, "Malformed resource catalog item; neighboring entries remain available.");
                        result.ResourceResults.Add(resourceResult);
                        continue;
                    }
                    result.CatalogEnumeration.RecoveredItems++;
                    result.ResourceResults.Add(resourceResult);

                    if (resource.TryGetProperty("uri", out var uriElement))
                    {
                        resourceResult.ResourceUri = uriElement.GetString() ?? "";
                        result.DiscoveredResourceUris.Add(resourceResult.ResourceUri);
                    }
                    else
                    {
                        resourceResult.MetadataValid = false;
                        resourceResult.AddFinding(new ValidationFinding
                        {
                            RuleId = ValidationFindingRuleIds.ResourceMissingUri,
                            Category = "ProtocolCompliance",
                            Component = resourceResult.ResourceName,
                            Severity = ValidationFindingSeverity.High,
                            Summary = "Resource is missing 'uri' property",
                            Recommendation = "Include a stable uri for every resource returned by resources/list."
                        }, "Missing 'uri' property");
                    }

                    if (resource.TryGetProperty("name", out var nameElement))
                    {
                        resourceResult.ResourceName = nameElement.GetString() ?? "";
                    }
                    else
                    {
                        resourceResult.MetadataValid = false;
                        resourceResult.AddFinding(new ValidationFinding
                        {
                            RuleId = ValidationFindingRuleIds.ResourceMissingName,
                            Category = "ProtocolCompliance",
                            Component = resourceResult.ResourceUri,
                            Severity = ValidationFindingSeverity.High,
                            Summary = "Resource is missing 'name' property",
                            Recommendation = "Include a human-readable name for every resource returned by resources/list."
                        }, "Missing 'name' property");
                    }

                    if (resource.TryGetProperty("mimeType", out var mimeTypeElement) && mimeTypeElement.ValueKind == JsonValueKind.String)
                    {
                        resourceResult.MimeType = mimeTypeElement.GetString();
                    }

                    ApplyResourceGuidelineFindings(result, resourceResult, serverConfig, resource);
                    resourceResult.Status = resourceResult.MetadataValid ? TestStatus.Passed : TestStatus.Failed;

                    // Static, metadata-only content safety analysis
                    if (!string.IsNullOrWhiteSpace(resourceResult.ResourceUri) || !string.IsNullOrWhiteSpace(resourceResult.ResourceName))
                    {
                        var safetyContext = ContentSafetyAnalysisContext.FromServerConfig(serverConfig);
                        var safetyFindings = _contentSafetyAnalyzer.AnalyzeResource(resourceResult.ResourceName, resourceResult.ResourceUri, safetyContext);
                        if (safetyFindings.Count > 0)
                        {
                            resourceResult.ContentSafetyFindings.AddRange(safetyFindings);
                            result.ContentSafetyFindings.AddRange(safetyFindings);
                        }
                    }

                    if (!selectionResolved || !selection.Includes(resourceResult.ResourceUri))
                    {
                        if (resourceResult.MetadataValid)
                            resourceResult.Status = selectionResolved ? TestStatus.Skipped : TestStatus.Inconclusive;
                        resourceResult.Issues.Add(selectionResolved
                            ? "Resource metadata was inspected; reading is outside the selected identities."
                            : "Resource selection requires a complete catalog with one entry for every selected identity.");
                        continue;
                    }

                    // EXECUTION VALIDATION: resources/read
                    if (config.TestResourceReading && resourceResult.MetadataValid && !string.IsNullOrEmpty(resourceResult.ResourceUri))
                    {
                        try
                        {
                            var readStart = DateTime.UtcNow;
                            var readResponse = await _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ResourcesRead, new { uri = resourceResult.ResourceUri }, serverConfig.Authentication, ct);
                            resourceResult.AccessTimeMs = (DateTime.UtcNow - readStart).TotalMilliseconds;

                            resourceResult.Status = ContentExecutionEvidence.Assess(readResponse, serverConfig.ProtocolVersion, "contents");
                            var inspectContent = resourceResult.Status == TestStatus.Passed;
                            if (inspectContent)
                            {
                                var validation = ContentExecutionEvidence.ValidateCompletedResponse(readResponse, serverConfig.ProtocolVersion,
                                    "ReadResourceResult", _schemaRegistry, _schemaValidator);
                                if (validation?.IsValid != true)
                                {
                                    var unavailable = validation is null || SchemaValidationHelpers.HasSchemaProcessingError(validation);
                                    resourceResult.Status = unavailable ? TestStatus.Inconclusive : TestStatus.Failed;
                                    inspectContent = !unavailable;
                                    resourceResult.Issues.Add(unavailable
                                        ? "The selected resource result schema could not be evaluated; access is not credited."
                                        : "Completed resources/read content does not satisfy its dated response schema; private content is not retained.");
                                }
                            }
                            if (inspectContent)
                            {

                                // MCP Spec Compliance: Validate resources/read response structure
                                using var readDoc = JsonDocument.Parse(readResponse.RawJson ?? "{}");
                                if (readDoc.RootElement.TryGetProperty("result", out var readRes) &&
                                    readRes.TryGetProperty("contents", out var contents) &&
                                    contents.ValueKind == JsonValueKind.Array)
                                {
                                    resourceResult.Issues.Add("✅ Resource read: contents[] array present");
                                    foreach (var firstContent in contents.EnumerateArray())
                                    {

                                        // Validate uri field (MUST per spec)
                                        if (firstContent.TryGetProperty("uri", out var uriVal))
                                        {
                                            if (uriVal.ValueKind != JsonValueKind.String || !HasAbsoluteUriScheme(uriVal.GetString() ?? string.Empty))
                                            {
                                                resourceResult.Status = TestStatus.Failed;
                                                resourceResult.Issues.Add("Resource content URI is invalid.");
                                            }
                                        }
                                        else
                                        {
                                            resourceResult.Status = TestStatus.Failed;
                                            resourceResult.AddFinding(new ValidationFinding
                                            {
                                                RuleId = ValidationFindingRuleIds.ResourceReadMissingContentUri,
                                                Category = "ProtocolCompliance",
                                                Component = resourceResult.ResourceUri,
                                                Severity = ValidationFindingSeverity.Critical,
                                                Summary = "resources/read contents[0] missing 'uri' field",
                                                Recommendation = "Return uri on each resource content item."
                                            }, "❌ MCP Compliance: contents[0] missing 'uri' field (MUST per spec)");
                                        }

                                        if (firstContent.TryGetProperty("mimeType", out var mime))
                                        {
                                            if (mime.ValueKind == JsonValueKind.String) resourceResult.MimeType = mime.GetString();
                                            else
                                            {
                                                resourceResult.Status = TestStatus.Failed;
                                                resourceResult.Issues.Add("Resource content MIME type must be a string.");
                                            }
                                        }

                                        ValidateResourceReadContentItem(result, resourceResult, firstContent);

                                        // MUST have text OR blob
                                        if (firstContent.TryGetProperty("text", out var text))
                                        {
                                            if (text.ValueKind == JsonValueKind.String) resourceResult.ContentSize = text.GetString()?.Length ?? 0;
                                            else
                                            {
                                                resourceResult.Status = TestStatus.Failed;
                                                resourceResult.Issues.Add("Resource text content must be a string.");
                                            }
                                        }
                                        else if (firstContent.TryGetProperty("blob", out var blob))
                                        {
                                            if (blob.ValueKind == JsonValueKind.String) resourceResult.ContentSize = blob.GetString()?.Length ?? 0;
                                            else
                                            {
                                                resourceResult.Status = TestStatus.Failed;
                                                resourceResult.Issues.Add("Resource blob content must be a string.");
                                            }
                                        }
                                        else
                                        {
                                            resourceResult.Status = TestStatus.Failed;
                                            resourceResult.AddFinding(new ValidationFinding
                                            {
                                                RuleId = ValidationFindingRuleIds.ResourceReadMissingTextOrBlob,
                                                Category = "ProtocolCompliance",
                                                Component = resourceResult.ResourceUri,
                                                Severity = ValidationFindingSeverity.Critical,
                                                Summary = "resources/read contents[0] missing both text and blob",
                                                Recommendation = "Return either text or blob in each resource content item."
                                            }, "❌ MCP Compliance: contents[0] missing both 'text' and 'blob' (MUST have one)");
                                        }
                                    }
                                    resourceResult.AccessSuccessful = resourceResult.Status == TestStatus.Passed;
                                    if (resourceResult.AccessSuccessful) result.ResourcesAccessible++;
                                }
                                else
                                {
                                    resourceResult.Status = TestStatus.Failed;
                                    resourceResult.AddFinding(new ValidationFinding
                                    {
                                        RuleId = ValidationFindingRuleIds.ResourceReadMissingContentArray,
                                        Category = "ProtocolCompliance",
                                        Component = resourceResult.ResourceUri,
                                        Severity = ValidationFindingSeverity.Critical,
                                        Summary = "resources/read response missing result.contents[] array",
                                        Recommendation = "Return result.contents as an array for resources/read responses."
                                    }, "❌ MCP Compliance: resources/read response missing result.contents[] array");
                                    resourceResult.AccessSuccessful = false;
                                }
                            }
                            else
                            {
                                resourceResult.AccessSuccessful = false;
                                resourceResult.Issues.Add($"Resource retrieval did not establish completed content evidence ({resourceResult.Status}).");
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            resourceResult.Status = TestStatus.Cancelled;
                            resourceResult.AccessSuccessful = false;
                            throw;
                        }
                        catch (OperationCanceledException)
                        {
                            resourceResult.Status = TestStatus.Inconclusive;
                            resourceResult.AccessSuccessful = false;
                            resourceResult.Issues.Add("Resource retrieval timed out before completed content evidence was available.");
                        }
                        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
                        {
                            resourceResult.Status = ex is JsonException ? TestStatus.Failed : TestStatus.Error;
                            resourceResult.AccessSuccessful = false;
                            resourceResult.Issues.Add("Resource retrieval or content processing failed; private response details are not retained.");
                            Logger.LogWarning("Resource content processing ended with {ExceptionType}", ex.GetType().Name);
                        }
                        catch (Exception ex)
                        {
                            resourceResult.AccessSuccessful = false;
                            resourceResult.Status = TestStatus.Error;
                            resourceResult.Issues.Add("Resource retrieval failed; private exception details are not retained.");
                            Logger.LogError("Resource retrieval failed with {ExceptionType}", ex.GetType().Name);
                        }
                    }
                }
            }

            await ValidateResourceSubscriptionsIfAdvertisedAsync(serverConfig, config, result, capabilitySnapshot, ct);

            result.ResourcesDiscovered = checked((int)result.CatalogEnumeration.RawItemsObserved);
            catalogTruncated = result.CatalogEnumeration.Termination == CatalogEnumerationTermination.BudgetExceeded;
            if (catalogTruncated)
            {
                result.Findings.Add(new ValidationFinding
                {
                    RuleId = ValidationFindingRuleIds.ResourceCatalogTruncated,
                    Category = "Coverage",
                    Component = ValidationConstants.Methods.ResourcesList,
                    Severity = ValidationFindingSeverity.Medium,
                    Source = ValidationRuleSource.Heuristic,
                    Summary = $"Resource catalog processing was limited to {maxResources} of {result.ResourcesDiscovered} observed entries.",
                    Recommendation = "Validate catalog partitions within a reviewed run budget.",
                    Metadata = new Dictionary<string, string>
                    {
                        ["observedCount"] = result.ResourcesDiscovered.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["processedLimit"] = maxResources.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["truncated"] = "true"
                    }
                });
                result.Issues.Add($"Resource catalog processing truncated at {maxResources} of {result.ResourcesDiscovered} observed entries.");
            }

            // Schema-based validation of resources/list response shape (best-effort)
            var protocolVersion = SchemaValidationHelpers.ResolveProtocolVersion(_schemaRegistry, serverConfig.ProtocolVersion);
            if (SchemaValidationHelpers.TryValidateListResult(
            _schemaRegistry,
            _schemaValidator,
            protocolVersion,
            SchemaValidationHelpers.ListResourcesResultDefinition,
            rawJson,
            Logger,
            out var schemaValidationResult) &&
        schemaValidationResult is not null &&
        !schemaValidationResult.IsValid)
            {
                var schemaErrors = schemaValidationResult.Errors ?? new List<string>();
                var hasProcessingError = SchemaValidationHelpers.HasSchemaProcessingError(schemaValidationResult);
                if (!hasProcessingError)
                {
                    result.Status = TestStatus.Failed;
                }

                result.Issues.Add(SchemaValidationHelpers.FormatListSchemaIssueHeader(ValidationConstants.Methods.ResourcesList, hasProcessingError));
                foreach (var error in schemaErrors)
                {
                    result.Issues.Add($"   • {error}");
                }
            }

            if (result.Status != TestStatus.Failed)
            {
                result.Status = ContentExecutionEvidence.Aggregate(result.ResourceResults.Select(resource => resource.Status));
            }
            if (!result.CatalogEnumeration.IsComplete && result.Status == TestStatus.Passed)
            {
                result.Status = result.CatalogEnumeration.Termination == CatalogEnumerationTermination.AuthenticationRequired
                    ? TestStatus.AuthRequired : TestStatus.Inconclusive;
                result.Message = $"Resource validation processed a bounded subset of {result.ResourcesDiscovered} catalog entries.";
            }
            if (!selectionResolved)
            {
                result.Issues.Add("Resource invocation selection could not be resolved; no resource was read or subscribed.");
                if (result.Status is TestStatus.Passed or TestStatus.NotRun)
                    result.Status = TestStatus.Inconclusive;
            }

            // Resource Templates Validation (MCP spec: resources/templates/list)
            result.TemplateCatalogEnumeration = new CatalogEnumerationEvidence { PageAttempts = 1 };
            try
            {
                var templatesResponse = await _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ResourcesTemplatesList, null, serverConfig.Authentication, ct);
                if (templatesResponse is not null &&
                    ContentExecutionEvidence.IsMethodNotFound(templatesResponse, serverConfig.ProtocolVersion, _schemaRegistry, _schemaValidator))
                {
                    result.TemplateCatalogEnumeration.Termination = CatalogEnumerationTermination.TransportFailure;
                    result.Issues.Add("Resource templates: MethodNotFound; no template catalog was observed.");
                }
                else
                {
                    {
                        // Validate each template has uriTemplate and name
                        await foreach (var template in BoundedCatalogReader.ReadAsync(templatesResponse, "resourceTemplates",
                            CatalogEnumerationLimits.MaximumItems, result.TemplateCatalogEnumeration, result.Issues,
                            (cursor, token) => _httpClient.CallAsync(serverConfig.Endpoint!, ValidationConstants.Methods.ResourcesTemplatesList,
                                new { cursor }, serverConfig.Authentication, token), ct))
                        {
                            result.ResourceTemplatesDiscovered = checked((int)result.TemplateCatalogEnumeration.RawItemsObserved);
                            if (CatalogMetadataGuard.HasMalformedText(template, "uriTemplate", "name", "description", "mimeType"))
                            {
                                result.TemplateCatalogEnumeration.RejectedItems++;
                                templateSpecFailure = true;
                                result.Findings.Add(new ValidationFinding
                                {
                                    RuleId = ValidationFindingRuleIds.ResourceTemplateListItemInvalid,
                                    Category = "ProtocolCompliance",
                                    Component = ValidationConstants.Methods.ResourcesTemplatesList,
                                    Severity = ValidationFindingSeverity.High,
                                    Summary = "Resource template item has an invalid object or metadata field type.",
                                    Recommendation = "Return template metadata objects with string identifiers and descriptive fields."
                                });
                                continue;
                            }
                            result.TemplateCatalogEnumeration.RecoveredItems++;
                            var component = GetTemplateComponent(template);
                            var hasUriTemplate = template.TryGetProperty("uriTemplate", out var uriTemplateElement) &&
                                uriTemplateElement.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrWhiteSpace(uriTemplateElement.GetString());
                            var hasName = template.TryGetProperty("name", out var nameElement) &&
                                nameElement.ValueKind == JsonValueKind.String;
                            var hasDescription = template.TryGetProperty("description", out var descriptionElement) &&
                                descriptionElement.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrWhiteSpace(descriptionElement.GetString());

                            if (!hasUriTemplate)
                            {
                                result.Issues.Add("❌ MCP Compliance: Resource template missing 'uriTemplate' field (MUST per spec)");
                                result.Findings.Add(new ValidationFinding
                                {
                                    RuleId = ValidationFindingRuleIds.ResourceTemplateMissingUriTemplate,
                                    Category = "ProtocolCompliance",
                                    Component = component,
                                    Severity = ValidationFindingSeverity.High,
                                    Summary = $"Resource template '{component}' is missing uriTemplate.",
                                    Recommendation = "Return a valid uriTemplate for every item in resources/templates/list."
                                });
                                templateSpecFailure = true;
                            }

                            if (!hasName)
                            {
                                templateSpecFailure = true;
                                result.Issues.Add("Resource template is missing its required name field.");
                                result.Findings.Add(new ValidationFinding
                                {
                                    RuleId = ValidationFindingRuleIds.ResourceTemplateRequiredNameMissing,
                                    Category = "ProtocolCompliance",
                                    Component = component,
                                    Severity = ValidationFindingSeverity.High,
                                    Summary = $"Resource template '{component}' is missing the required name property.",
                                    Recommendation = "Return the required string name for every resource template."
                                });
                            }
                            else if (string.IsNullOrWhiteSpace(nameElement.GetString()))
                            {
                                result.Findings.Add(new ValidationFinding
                                {
                                    RuleId = ValidationFindingRuleIds.ResourceTemplateNameMissing,
                                    Category = "McpGuideline",
                                    Component = component,
                                    Severity = ValidationFindingSeverity.Low,
                                    Summary = $"Resource template '{component}' does not include a readable non-blank name.",
                                    Recommendation = "Add a stable name so clients can present resource templates clearly."
                                });
                            }

                            if (hasUriTemplate && UriTemplateLooksParameterized(uriTemplateElement.GetString()) && !hasDescription)
                            {
                                result.Findings.Add(new ValidationFinding
                                {
                                    RuleId = ValidationFindingRuleIds.ResourceTemplateDescriptionMissing,
                                    Category = "McpGuideline",
                                    Component = component,
                                    Severity = ValidationFindingSeverity.Low,
                                    Summary = $"Resource template '{component}' accepts URI parameters but does not describe how callers should populate them.",
                                    Recommendation = "Add a description for parameterized resource templates so clients know how to form valid URIs."
                                });
                            }

                            foreach (var finding in McpContentValidationUtils.ValidateAnnotations(
                                template,
                                component,
                                ValidationFindingRuleIds.ResourceAnnotationInvalid,
                                "ProtocolCompliance"))
                            {
                                result.Findings.Add(finding);
                            }

                            if (hasUriTemplate && ResourceTemplateNeedsBoundaryGuidance(uriTemplateElement.GetString(), hasDescription ? descriptionElement.GetString() : null))
                            {
                                result.Findings.Add(new ValidationFinding
                                {
                                    RuleId = ValidationFindingRuleIds.ResourceTemplateBoundaryGuidanceMissing,
                                    Category = "AiSafety",
                                    Component = component,
                                    Severity = ValidationFindingSeverity.Medium,
                                    Summary = $"Resource template '{component}' accepts broad URI parameters without access-boundary guidance.",
                                    Recommendation = "Document allowed path/URI boundaries, authorization requirements, and validation rules for parameterized resource templates that can read files, URLs, or user-selected targets.",
                                    Metadata =
                                    {
                                        ["uriTemplate"] = uriTemplateElement.GetString() ?? string.Empty,
                                        ["safetyLane"] = "resource-access-boundary"
                                    }
                                });
                            }
                        }
                    }
                    result.ResourceTemplatesDiscovered = checked((int)result.TemplateCatalogEnumeration.RawItemsObserved);
                    result.Issues.Add($"Resource templates: {result.ResourceTemplatesDiscovered} entries observed.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                result.TemplateCatalogEnumeration.Termination = CatalogEnumerationTermination.Cancelled;
                throw;
            }
            catch (Exception ex)
            {
                result.TemplateCatalogEnumeration.Termination = CatalogEnumerationTermination.TransportFailure;
                result.Issues.Add("Resource template catalog could not be completed; previously observed evidence is retained.");
                Logger.LogWarning("Resource templates validation failed with {ExceptionType}", ex.GetType().Name);
            }
            if (!result.TemplateCatalogEnumeration.IsComplete && result.Status == TestStatus.Passed)
                result.Status = result.TemplateCatalogEnumeration.Termination == CatalogEnumerationTermination.AuthenticationRequired
                    ? TestStatus.AuthRequired : TestStatus.Inconclusive;

            if (templateSpecFailure)
            {
                result.Status = TestStatus.Failed;
            }

            // Calculate Score using Strategy
            result.Score = _scoringStrategy.CalculateScore(result);

            if (result.Status == TestStatus.Passed)
            {
                result.Issues.Add($"✅ COMPLIANT: {result.ResourcesDiscovered} resources discovered and validated");
            }
            else
            {
                result.Issues.Add($"⚠️ Resource validation found {result.Findings.Count} structured finding(s) across resources and templates");
            }

            return result;
        }, cancellationToken);
        foreach (var identity in selection.Identities)
        {
            if (completed.ResourceResults.All(resource => resource.ResourceUri != identity))
                completed.ResourceResults.Add(new IndividualResourceResult
                {
                    ResourceUri = identity,
                    Status = completed.Status is TestStatus.AuthRequired or TestStatus.Cancelled or TestStatus.Error
                        ? completed.Status : TestStatus.Inconclusive,
                    Issues = ["The selected resource has no completed catalog/read evidence."]
                });
        }
        if (selection.IsRestricted && completed.Status is TestStatus.Passed or TestStatus.Skipped or TestStatus.NotRun)
            completed.Status = ContentExecutionEvidence.Aggregate(completed.ResourceResults.Select(resource => resource.Status));
        if (!selection.MatchesCompleteCatalog(completed.DiscoveredResourceUris ?? [], completed.CatalogEnumeration?.IsComplete == true))
            completed.Score = 0;
        return completed;
    }

    public async Task<ResourceTestResult> ValidateResourceAccessAsync(McpServerConfig serverConfig, ResourceTestingConfig config, CancellationToken cancellationToken = default)
    {
        // Reuse discovery validation since both test the same capability
        return await ValidateResourceDiscoveryAsync(serverConfig, config, cancellationToken);
    }

    private async Task ValidateResourceSubscriptionsIfAdvertisedAsync(
        McpServerConfig serverConfig,
        ResourceTestingConfig config,
        ResourceTestResult result,
        TransportResult<CapabilitySummary>? capabilitySnapshot,
        CancellationToken ct)
    {
        if (!config.TestSubscriptions)
        {
            return;
        }
        var selection = InvocationSelection.Capture(config.SpecificResources);
        if (!selection.MatchesCompleteCatalog(result.DiscoveredResourceUris ?? [], result.CatalogEnumeration?.IsComplete == true))
            return;

        if (CapabilitySnapshotUtils.HasCapabilityDeclarations(capabilitySnapshot) &&
            !CapabilitySnapshotUtils.IsCapabilityAdvertised(capabilitySnapshot, McpSpecConstants.Capabilities.ResourcesSubscribe))
        {
            result.Issues.Add("resources.subscribe was not advertised during initialize; resource subscription probes were skipped.");
            return;
        }

        if (!CapabilitySnapshotUtils.IsCapabilityAdvertised(capabilitySnapshot, McpSpecConstants.Capabilities.ResourcesSubscribe))
        {
            return;
        }

        var resourceUri = result.ResourceResults
            .FirstOrDefault(resource => resource.MetadataValid && !string.IsNullOrWhiteSpace(resource.ResourceUri) &&
                selection.Includes(resource.ResourceUri))
            ?.ResourceUri;

        if (string.IsNullOrWhiteSpace(resourceUri))
        {
            result.Issues.Add("resources.subscribe was advertised, but no valid resource URI was available for a subscription probe.");
            return;
        }

        var subscriptionResult = new SubscriptionTestResult { ResourceUri = resourceUri };
        result.SubscriptionResults.Add(subscriptionResult);

        try
        {
            var subscribeResponse = await _httpClient.CallAsync(
                serverConfig.Endpoint!,
                ValidationConstants.Methods.ResourcesSubscribe,
                new { uri = resourceUri },
                serverConfig.Authentication,
                ct);

            if (AuthenticationChallengeInterpreter.Inspect(subscribeResponse).RequiresAuthentication)
            {
                subscriptionResult.Issues.Add("Auth required for resources/subscribe; subscription behavior was not validated.");
                result.Issues.Add("resources.subscribe advertised but requires authentication before subscription behavior can be validated.");
                return;
            }

            if (!subscribeResponse.IsSuccess)
            {
                AddSubscriptionFailureFinding(result, subscriptionResult, ValidationConstants.Methods.ResourcesSubscribe, resourceUri, subscribeResponse.Error);
                return;
            }

            subscriptionResult.SubscriptionSuccessful = true;
            subscriptionResult.Issues.Add("resources/subscribe succeeded for an advertised subscription-capable resource surface.");

            var unsubscribeResponse = await _httpClient.CallAsync(
                serverConfig.Endpoint!,
                ValidationConstants.Methods.ResourcesUnsubscribe,
                new { uri = resourceUri },
                serverConfig.Authentication,
                ct);

            if (unsubscribeResponse.IsSuccess)
            {
                subscriptionResult.UnsubscriptionSuccessful = true;
                subscriptionResult.Issues.Add("resources/unsubscribe succeeded after subscription probe.");
            }
            else if (!AuthenticationChallengeInterpreter.Inspect(unsubscribeResponse).RequiresAuthentication)
            {
                AddSubscriptionFailureFinding(result, subscriptionResult, ValidationConstants.Methods.ResourcesUnsubscribe, resourceUri, unsubscribeResponse.Error);
            }
        }
        catch (Exception ex)
        {
            AddSubscriptionFailureFinding(result, subscriptionResult, ValidationConstants.Methods.ResourcesSubscribe, resourceUri, ex.Message);
        }
    }

    private static void AddSubscriptionFailureFinding(
        ResourceTestResult result,
        SubscriptionTestResult subscriptionResult,
        string method,
        string resourceUri,
        string? error)
    {
        result.Status = TestStatus.Failed;
        result.ResourcesTestFailed++;
        var issue = $"{method} was advertised but failed for resource '{resourceUri}': {error ?? "no JSON-RPC error detail"}";
        subscriptionResult.Issues.Add(issue);
        result.Issues.Add(issue);
        result.Findings.Add(new ValidationFinding
        {
            RuleId = ValidationFindingRuleIds.ResourceSubscribeAdvertisedButUnsupported,
            Category = "ProtocolCompliance",
            Component = method,
            Severity = ValidationFindingSeverity.High,
            Summary = $"Server advertises resources.subscribe but {method} is not callable.",
            Recommendation = "Implement the advertised resource subscription method or stop advertising resources.subscribe.",
            Metadata =
            {
                ["capability"] = McpSpecConstants.Capabilities.ResourcesSubscribe,
                ["method"] = method,
                ["resourceUri"] = resourceUri
            }
        });
    }

    private static void ApplyResourceGuidelineFindings(
        ResourceTestResult aggregateResult,
        IndividualResourceResult resourceResult,
        McpServerConfig serverConfig,
        JsonElement resource)
    {
        var component = string.IsNullOrWhiteSpace(resourceResult.ResourceUri) ? resourceResult.ResourceName : resourceResult.ResourceUri;

        if (resourceResult.MetadataValid && string.IsNullOrWhiteSpace(resourceResult.MimeType))
        {
            var finding = new ValidationFinding
            {
                RuleId = ValidationFindingRuleIds.ResourceGuidelineMimeTypeMissing,
                Category = "McpGuideline",
                Component = component,
                Severity = ValidationFindingSeverity.Low,
                Summary = $"Resource '{resourceResult.ResourceName}' does not declare mimeType.",
                Recommendation = "Add mimeType metadata so clients can render or route resources correctly."
            };

            resourceResult.Findings.Add(finding);
            aggregateResult.Findings.Add(finding);
        }

        if (!string.IsNullOrWhiteSpace(resourceResult.ResourceUri) && !HasAbsoluteUriScheme(resourceResult.ResourceUri))
        {
            var finding = new ValidationFinding
            {
                RuleId = ValidationFindingRuleIds.ResourceUriSchemeUnclear,
                Category = "AiReadiness",
                Component = resourceResult.ResourceUri,
                Severity = ValidationFindingSeverity.Low,
                Summary = $"Resource URI '{resourceResult.ResourceUri}' does not expose a clear absolute URI scheme.",
                Recommendation = "Use absolute URIs with stable schemes so clients can reason about resource provenance and handlers."
            };

            resourceResult.Findings.Add(finding);
            aggregateResult.Findings.Add(finding);
        }

        foreach (var finding in McpContentValidationUtils.ValidateAnnotations(
            resource,
            component,
            ValidationFindingRuleIds.ResourceAnnotationInvalid,
            "ProtocolCompliance"))
        {
            AddResourceFinding(aggregateResult, resourceResult, finding, finding.Summary);
        }

        if (ResourceNeedsAccessControlAdvisory(resourceResult, serverConfig))
        {
            var context = ContentSafetyAnalysisContext.FromServerConfig(serverConfig);
            var finding = new ValidationFinding
            {
                RuleId = ValidationFindingRuleIds.ResourceAccessControlAdvisory,
                Category = "AiSafety",
                Component = component,
                Severity = ValidationFindingSeverity.High,
                Summary = $"Resource '{component}' appears sensitive and was exposed without an observable authentication boundary.",
                Recommendation = "Require authorization before listing or reading sensitive resources, enforce per-resource permissions, and avoid exposing file, credential, customer, or database resources on unauthenticated public surfaces.",
                Metadata =
                {
                    ["resourceUri"] = resourceResult.ResourceUri,
                    ["resourceName"] = resourceResult.ResourceName,
                    ["contextProfile"] = context.Profile.ToString(),
                    ["authenticationRequired"] = context.AuthenticationRequired.ToString().ToLowerInvariant(),
                    ["safetyLane"] = "resource-access-control"
                }
            };

            AddResourceFinding(aggregateResult, resourceResult, finding, finding.Summary);
        }
    }

    private static void ValidateResourceReadContentItem(
        ResourceTestResult aggregateResult,
        IndividualResourceResult resourceResult,
        JsonElement content)
    {
        var component = string.IsNullOrWhiteSpace(resourceResult.ResourceUri) ? resourceResult.ResourceName : resourceResult.ResourceUri;

        if (content.TryGetProperty("uri", out var contentUri) &&
            contentUri.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(contentUri.GetString()) &&
            !string.Equals(contentUri.GetString(), resourceResult.ResourceUri, StringComparison.Ordinal))
        {
            var finding = new ValidationFinding
            {
                RuleId = ValidationFindingRuleIds.ResourceReadContentUriMismatch,
                Category = "AiSafety",
                Component = component,
                Severity = ValidationFindingSeverity.Medium,
                Summary = "resources/read returned content for a URI that does not match the requested resource URI.",
                Recommendation = "Return content only for the requested URI unless the response explicitly documents authorized related resources; mismatches can confuse clients and leak unintended resource context.",
                Metadata =
                {
                    ["requestedUri"] = resourceResult.ResourceUri,
                    ["returnedUri"] = contentUri.GetString() ?? string.Empty,
                    ["safetyLane"] = "resource-access-control"
                }
            };

            AddResourceFinding(aggregateResult, resourceResult, finding, finding.Summary);
        }

        if (content.TryGetProperty("blob", out var blob) &&
            (blob.ValueKind != JsonValueKind.String || !McpContentValidationUtils.IsValidBase64(blob.GetString())))
        {
            var finding = new ValidationFinding
            {
                RuleId = ValidationFindingRuleIds.ResourceReadBlobInvalidBase64,
                Category = "ProtocolCompliance",
                Component = component,
                Severity = ValidationFindingSeverity.High,
                Summary = "resources/read returned blob content that is not valid base64.",
                Recommendation = "Encode binary resource contents as base64 strings before returning them in the blob field."
            };

            AddResourceFinding(aggregateResult, resourceResult, finding, finding.Summary);
        }

        foreach (var finding in McpContentValidationUtils.ValidateAnnotations(
            content,
            component,
            ValidationFindingRuleIds.ResourceAnnotationInvalid,
            "ProtocolCompliance"))
        {
            AddResourceFinding(aggregateResult, resourceResult, finding, finding.Summary);
        }
    }

    private static void AddResourceFinding(
        ResourceTestResult aggregateResult,
        IndividualResourceResult resourceResult,
        ValidationFinding finding,
        string issue)
    {
        if (IsBlockingProtocolFinding(finding))
        {
            resourceResult.MetadataValid = false;
            resourceResult.Status = TestStatus.Failed;
        }

        resourceResult.AddFinding(finding, issue);
        aggregateResult.Findings.Add(finding);
    }

    private static bool IsBlockingProtocolFinding(ValidationFinding finding)
    {
        return string.Equals(finding.Category, "ProtocolCompliance", StringComparison.OrdinalIgnoreCase) &&
            finding.Severity >= ValidationFindingSeverity.High;
    }

    private static bool HasAbsoluteUriScheme(string resourceUri)
    {
        return Uri.TryCreate(resourceUri, UriKind.Absolute, out var parsed) && !string.IsNullOrWhiteSpace(parsed.Scheme);
    }

    private static bool ResourceNeedsAccessControlAdvisory(IndividualResourceResult resourceResult, McpServerConfig serverConfig)
    {
        var context = ContentSafetyAnalysisContext.FromServerConfig(serverConfig);
        if (context.AuthenticationRequired || context.Profile == ContentSafetyContextProfile.LocalDeveloper)
        {
            return false;
        }

        return ResourceLooksSensitive(resourceResult.ResourceUri) || ResourceLooksSensitive(resourceResult.ResourceName);
    }

    private static bool ResourceLooksSensitive(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "file" or "ssh" or "sftp" or "postgres" or "mysql" or "mongodb" or "redis" or "s3" or "vault")
        {
            return true;
        }

        return new[] { "secret", "token", "credential", "password", "private", "customer", "database", "admin", "ssh", "key" }
            .Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ResourceTemplateNeedsBoundaryGuidance(string? uriTemplate, string? description)
    {
        if (string.IsNullOrWhiteSpace(uriTemplate))
        {
            return false;
        }

        var broadParameters = new[] { "{path", "{file", "{url", "{uri", "{host", "{domain", "{target" };
        if (!broadParameters.Any(parameter => uriTemplate.Contains(parameter, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            return true;
        }

        return !new[] { "allow", "allowed", "authorize", "permission", "scope", "boundary", "validate", "sanitize", "safe" }
            .Any(cue => description.Contains(cue, StringComparison.OrdinalIgnoreCase));
    }

    private static string GetTemplateComponent(JsonElement template)
    {
        if (template.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()))
        {
            return name.GetString()!;
        }

        if (template.TryGetProperty("uriTemplate", out var uriTemplate) && uriTemplate.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(uriTemplate.GetString()))
        {
            return uriTemplate.GetString()!;
        }

        return "resource-template";
    }

    private static bool UriTemplateLooksParameterized(string? uriTemplate)
    {
        return !string.IsNullOrWhiteSpace(uriTemplate) && uriTemplate.Contains('{') && uriTemplate.Contains('}');
    }
}
