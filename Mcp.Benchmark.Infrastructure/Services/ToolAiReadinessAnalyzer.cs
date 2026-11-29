using System.Text.Json;
using System.Text;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Constants;

namespace Mcp.Benchmark.Infrastructure.Services;

/// <summary>
/// Centralizes AI-readiness heuristics for tool schemas and error responses.
/// </summary>
public sealed class ToolAiReadinessAnalyzer : IToolAiReadinessAnalyzer
{
    public ToolAiReadinessAnalysis AnalyzeCatalog(IReadOnlyCollection<ToolAiReadinessTarget> tools, string? rawJson, long? totalPayloadChars = null)
    {
        if (tools.Count == 0)
        {
            return new ToolAiReadinessAnalysis();
        }

        double totalScore = 0;
        int scored = 0;
        var findings = new List<ValidationFinding>();
        var inspectionIssues = new List<SchemaInspectionIssue>();

        foreach (var tool in tools)
        {
            double toolScore = ScoringConstants.ScoreMaximum;
            var schema = tool.InputSchema;
            var inspection = new SchemaInspectionContext(schema);
            var rootStatus = inspection.InspectAlternatives([schema], out var rootAlternatives);
            if (rootStatus != SchemaInspectionStatus.Complete)
            {
                inspectionIssues.Add(new SchemaInspectionIssue(tool.Name, rootStatus));
                continue;
            }
            var parameters = new Dictionary<string, List<(IReadOnlyList<JsonElement> Clauses, bool Required)>>(StringComparer.Ordinal);
            var incomplete = false;
            foreach (var rootClauses in rootAlternatives)
            {
                var (properties, requiredProperties) = SchemaInspectionContext.GetObjectShape(rootClauses);
                foreach (var property in properties)
                {
                    var status = inspection.InspectAlternatives(property.Value, out var alternatives);
                    if (status != SchemaInspectionStatus.Complete)
                    {
                        inspectionIssues.Add(new SchemaInspectionIssue(tool.Name, status));
                        incomplete = true;
                        continue;
                    }
                    if (!parameters.TryGetValue(property.Key, out var variants)) parameters[property.Key] = variants = [];
                    variants.AddRange(alternatives.Select(clauses => (clauses, requiredProperties.Contains(property.Key))));
                }
            }
            if (parameters.Count == 0 && !incomplete)
            {
                totalScore += ScoringConstants.AiReadinessEmptySchemaScore;
                scored++;
                continue;
            }

            int paramCount = parameters.Count;
            int undescribedParams = 0;
            int vagueStringParams = 0;
            int requiredArrayParamsMissingShape = 0;
            int enumCoverageMissingParams = 0;
            int formatHintMissingParams = 0;
            foreach (var property in parameters)
            {
                if (property.Value.Any(variant => !variant.Clauses.Any(clause => clause.TryGetProperty("description", out _)))) undescribedParams++;
                var vague = false;
                var missingEnum = false;
                var missingFormat = false;
                var missingArray = false;
                foreach (var variant in property.Value)
                {
                    var clauses = variant.Clauses;
                    if (SchemaInspectionContext.HasType(clauses, "string"))
                    {
                        var looksStructured = clauses.Any(clause => LooksLikeStructuredFormatValue(property.Key, clause));
                        var dynamicChoice = HasSemanticMarker(property.Key, ScoringConstants.AiDynamicChoiceMarkers, splitCamelCase: true) ||
                            clauses.Any(clause =>
                                HasSemanticMarker(GetSchemaText(clause, "description"), ScoringConstants.AiDynamicChoiceMarkers, splitCamelCase: false) ||
                                HasSemanticMarker(GetSchemaText(clause, "title"), ScoringConstants.AiDynamicChoiceMarkers, splitCamelCase: false));
                        var looksEnumerated = !looksStructured && !dynamicChoice &&
                            clauses.Any(clause => LooksLikeEnumeratedChoice(property.Key, clause));
                        var hasConstraint = clauses.Any(clause => clause.TryGetProperty("enum", out _) ||
                            clause.TryGetProperty("pattern", out _) || clause.TryGetProperty("format", out _));
                        vague |= !hasConstraint && !clauses.Any(HasSemanticGuidance) && !looksEnumerated && !looksStructured;
                        missingEnum |= looksEnumerated && !clauses.Any(HasEnumLikeConstraint);
                        missingFormat |= looksStructured && !clauses.Any(HasFormatLikeConstraint);
                    }
                    missingArray |= variant.Required && SchemaInspectionContext.HasType(clauses, "array") && clauses.All(MissingRequiredArrayShape);
                }
                if (vague) vagueStringParams++;
                if (missingEnum) enumCoverageMissingParams++;
                if (missingFormat) formatHintMissingParams++;
                if (missingArray) requiredArrayParamsMissingShape++;
            }

            if (paramCount > 0)
            {
                toolScore -= (undescribedParams / (double)paramCount) * ScoringConstants.AiDescriptionPenaltyMax;
                toolScore -= (vagueStringParams / (double)paramCount) * ScoringConstants.AiVagueTypePenaltyMax;
                toolScore -= (requiredArrayParamsMissingShape / (double)paramCount) * ScoringConstants.AiRequiredArrayPenaltyMax;
                toolScore -= (enumCoverageMissingParams / (double)paramCount) * ScoringConstants.AiEnumCoveragePenaltyMax;
                toolScore -= (formatHintMissingParams / (double)paramCount) * ScoringConstants.AiFormatHintPenaltyMax;
            }

            AddFindingIfAny(
                findings,
                undescribedParams > 0,
                ValidationFindingRuleIds.AiReadinessMissingParameterDescriptions,
                ValidationFindingSeverity.Medium,
                tool.Name,
                $"Tool '{tool.Name}': {undescribedParams}/{paramCount} parameters lack descriptions (increases hallucination risk)",
                "Add clear descriptions to each parameter so agents can generate valid arguments without guessing.");

            AddFindingIfAny(
                findings,
                vagueStringParams > 0,
                ValidationFindingRuleIds.AiReadinessVagueStringSchema,
                ValidationFindingSeverity.Medium,
                tool.Name,
                $"Tool '{tool.Name}': {vagueStringParams}/{paramCount} string parameters have no enum/pattern/format constraint",
                "Constrain string parameters with enum, pattern, or format metadata when possible.");

            AddFindingIfAny(
                findings,
                requiredArrayParamsMissingShape > 0,
                ValidationFindingRuleIds.AiReadinessRequiredArraySchema,
                ValidationFindingSeverity.Medium,
                tool.Name,
                $"Tool '{tool.Name}': {requiredArrayParamsMissingShape}/{paramCount} required array parameters lack item schema guidance",
                "Consider item schemas when array contents have a defined shape. Empty arrays remain valid unless the schema constrains their length.");

            AddFindingIfAny(
                findings,
                enumCoverageMissingParams > 0,
                ValidationFindingRuleIds.AiReadinessEnumCoverageMissing,
                ValidationFindingSeverity.Low,
                tool.Name,
                $"Tool '{tool.Name}': {enumCoverageMissingParams}/{paramCount} string parameters look like fixed-choice fields but do not declare enum/const choices",
                "For genuinely fixed choices, use enum, const, oneOf, or anyOf. For open-ended selectors, document how valid values are discovered instead of inventing a closed set.");

            AddFindingIfAny(
                findings,
                formatHintMissingParams > 0,
                ValidationFindingRuleIds.AiReadinessFormatHintMissing,
                ValidationFindingSeverity.Low,
                tool.Name,
                $"Tool '{tool.Name}': {formatHintMissingParams}/{paramCount} string parameters look like structured values but do not declare format/pattern hints",
                "Document accepted value forms before adding format or pattern metadata for dates, email addresses, UUIDs, or resource identifiers. Use uri-reference when relative URI references are accepted, uri only for absolute URIs, and patterns only when they preserve the actual accepted grammar.");

            if (!incomplete)
            {
                totalScore += Math.Max(ScoringConstants.ScoreMinimum, toolScore);
                scored++;
            }
        }

        var score = scored > 0 && inspectionIssues.Count == 0 ? Math.Round(totalScore / scored, 1) : -1;
        var payloadChars = totalPayloadChars ?? rawJson?.Length ?? 0;
        long estimatedTokenCount = 0;

        if (payloadChars > 0)
        {
            estimatedTokenCount = payloadChars / ScoringConstants.CharsPerToken;
            if (estimatedTokenCount > ScoringConstants.TokenPenaltyThreshold)
            {
                findings.Add(new ValidationFinding
                {
                    RuleId = ValidationFindingRuleIds.AiReadinessTokenBudgetExceeded,
                    Category = "AiReadiness",
                    Component = "tools/list",
                    Severity = ValidationFindingSeverity.High,
                    Summary = $"⚠️ tools/list response is ~{estimatedTokenCount:N0} tokens — exceeds typical 32k context window. AI agents may truncate tool metadata.",
                    Recommendation = "Reduce tool discovery payload size or split metadata so large servers remain usable by agents.",
                    Metadata =
                    {
                        ["tokenCount"] = estimatedTokenCount.ToString(),
                        [AiReadinessEvidenceKinds.MetadataKey] = AiReadinessEvidenceKinds.DeterministicPayloadHeuristic,
                        [AiReadinessEvidenceKinds.ModelEvaluationImpactKey] = AiReadinessEvidenceKinds.NotMeasuredModelImpact
                    }
                });
                if (score >= 0)
                    score = Math.Max(ScoringConstants.ScoreMinimum, score - ScoringConstants.TokenExcessPenalty);
            }
            else if (estimatedTokenCount > ScoringConstants.TokenWarningThreshold)
            {
                findings.Add(new ValidationFinding
                {
                    RuleId = ValidationFindingRuleIds.AiReadinessTokenBudgetWarning,
                    Category = "AiReadiness",
                    Component = "tools/list",
                    Severity = ValidationFindingSeverity.Low,
                    Summary = $"ℹ️ tools/list response is ~{estimatedTokenCount:N0} tokens — consider reducing descriptions for token efficiency.",
                    Recommendation = "Trim overly long descriptions and examples to improve agent discovery efficiency.",
                    Metadata =
                    {
                        ["tokenCount"] = estimatedTokenCount.ToString(),
                        [AiReadinessEvidenceKinds.MetadataKey] = AiReadinessEvidenceKinds.DeterministicPayloadHeuristic,
                        [AiReadinessEvidenceKinds.ModelEvaluationImpactKey] = AiReadinessEvidenceKinds.NotMeasuredModelImpact
                    }
                });
            }
        }

        string? summaryIssue = null;
        if (score >= 0)
        {
            var grade = score >= 80 ? "Good" : score >= 50 ? "Fair" : "Poor";
            summaryIssue = $"🤖 AI Readiness Score: {score:F0}/100 ({grade})";
        }

        return new ToolAiReadinessAnalysis
        {
            AnalyzedSchemaCount = scored,
            InspectionIssues = inspectionIssues,
            Score = score,
            EstimatedTokenCount = estimatedTokenCount,
            SummaryIssue = summaryIssue,
            Findings = findings
        };
    }

    public ToolErrorAiReadinessAssessment AnalyzeErrorResponse(string toolName, string rawJson, int errorCode, string errorMessage)
    {
        int score = 0;
        var insights = new List<string>();
        var textLower = (errorMessage ?? string.Empty).ToLowerInvariant();

        // Heuristic exclusion: if the MCP server is faithfully passing through an upstream
        // HTTP API rejection (e.g. GitHub REST 404 because the validator's synthetic call
        // referenced a non-existent repo, or a Microsoft Learn 401 from invented credentials),
        // the error response actually IS informative for an LLM ("repo X not found, status 404")
        // and the deficiency lives in the validator's synthetic test fixture, NOT in the tool.
        // Mark such findings excluded so they don't drag down the LLM-friendliness average.
        var isUpstreamPassThrough = LooksLikeUpstreamHttpPassThrough(errorMessage);
        if (isUpstreamPassThrough)
        {
            // Preserve a real, modest score that reflects the message's actual signal value
            // for an LLM (status code + URL + reason phrase) but mark it excluded from scoring.
            score = ScoringConstants.ToolErrorUpstreamPassThroughScore;
        }
        else if (errorCode is -32602 or -32600 or -32601 or -32603 or -32700)
        {
            score += ScoringConstants.ToolErrorStandardCodePoints;
        }
        else
        {
            insights.Add("Non-standard error code — LLM may not recognize the failure type");
        }

        bool mentionsParam = false;
        if (!isUpstreamPassThrough)
        {
            try
            {
                using var document = JsonDocument.Parse(rawJson);
                if (document.RootElement.TryGetProperty("error", out var error))
                {
                    var fullText = error.ToString().ToLowerInvariant();
                    if (fullText.Contains("param") || fullText.Contains("argument") || fullText.Contains("field") ||
                        fullText.Contains("required") || fullText.Contains("missing"))
                    {
                        mentionsParam = true;
                        score += ScoringConstants.ToolErrorParameterPoints;
                    }

                    if (fullText.Contains("expected") || fullText.Contains("must be") || fullText.Contains("should be") ||
                        fullText.Contains("type") || fullText.Contains("format") || fullText.Contains("valid"))
                    {
                        score += ScoringConstants.ToolErrorExpectedFormatPoints;
                    }
                    else
                    {
                        insights.Add("Error doesn't describe expected format — LLM can't self-correct");
                    }

                    if (error.TryGetProperty("data", out _))
                    {
                        score += ScoringConstants.ToolErrorDataPoints;
                    }

                    if ((errorMessage?.Length ?? 0) > ScoringConstants.ToolErrorMessageMinimumLength)
                    {
                        score += ScoringConstants.ToolErrorMessageContextPoints;
                    }
                    else
                    {
                        insights.Add("Error message too short — LLM gets no useful context");
                    }
                }
            }
            catch
            {
                insights.Add("Error payload was not parseable as JSON-RPC — LLM loses structured correction signals");
            }

            if (!mentionsParam)
            {
                insights.Add("Error doesn't mention which parameter is wrong — LLM will guess blindly");
            }

            if (rawJson.Contains("\"isError\"", StringComparison.Ordinal))
            {
                score += ScoringConstants.ToolErrorIsErrorPoints;
            }
        }

        score = (int)Math.Min(ScoringConstants.ScoreMaximum, score);

        var grade = score >= ScoringConstants.ToolErrorHelpfulThreshold ? "Pro-LLM" : score >= ScoringConstants.ToolErrorNeutralThreshold ? "Neutral" : "Anti-LLM";
        var gradeIcon = score >= ScoringConstants.ToolErrorHelpfulThreshold ? "🟢" : score >= ScoringConstants.ToolErrorNeutralThreshold ? "🟡" : "🔴";
        string summary;
        ValidationFindingSeverity severity;
        string recommendation;
        if (isUpstreamPassThrough)
        {
            summary = $"ℹ️ LLM-Friendliness: not scored — tool faithfully passed through an upstream HTTP API rejection from the validator's synthetic input. Excluded from the LLM-friendliness average.";
            severity = ValidationFindingSeverity.Info;
            recommendation = "No tool change required. Upstream HTTP status + URL passed through is informative for AI agents. To exercise tool-level error quality, configure the run with inputs that trigger the tool's own validation logic.";
        }
        else
        {
            summary = $"{gradeIcon} LLM-Friendliness: {score}/100 ({grade}) — {(score >= ScoringConstants.ToolErrorHelpfulThreshold ? "Error helps AI self-correct" : score >= ScoringConstants.ToolErrorNeutralThreshold ? "Error partially helpful for AI" : "Error will cause AI hallucination/loops")}";
            severity = score >= ScoringConstants.ToolErrorHelpfulThreshold ? ValidationFindingSeverity.Info : score >= ScoringConstants.ToolErrorNeutralThreshold ? ValidationFindingSeverity.Medium : ValidationFindingSeverity.High;
            recommendation = "Return specific, structured errors that identify the invalid argument and expected shape.";
        }

        var finding = new ValidationFinding
        {
            RuleId = ValidationFindingRuleIds.ToolLlmFriendliness,
            Category = "AiReadiness",
            Component = toolName,
            Severity = severity,
            Summary = summary,
            Recommendation = recommendation,
            Score = score,
            ExcludedFromAggregate = isUpstreamPassThrough,
            Metadata =
            {
                ["score"] = score.ToString(),
                ["grade"] = isUpstreamPassThrough ? "Excluded" : grade,
                ["messagePreview"] = Truncate(textLower, 120),
                [AiReadinessEvidenceKinds.MetadataKey] = AiReadinessEvidenceKinds.DeterministicErrorHeuristic,
                [AiReadinessEvidenceKinds.ModelEvaluationImpactKey] = AiReadinessEvidenceKinds.NotMeasuredModelImpact
            }
        };

        if (isUpstreamPassThrough)
        {
            finding.Metadata["excludedFromLlmAverage"] = "true";
            finding.Metadata["exclusionReason"] = "upstream-http-pass-through";
        }

        return new ToolErrorAiReadinessAssessment
        {
            Finding = finding,
            SupportingIssues = (!isUpstreamPassThrough && score < ScoringConstants.ToolErrorHelpfulThreshold)
                ? insights.Take(ScoringConstants.ToolErrorSupportingIssueLimit).ToList()
                : Array.Empty<string>()
        };
    }

    private static readonly System.Text.RegularExpressions.Regex UpstreamHttpStatusPattern = new(
        ScoringConstants.UpstreamHttpStatusPattern,
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex UpstreamMethodUrlPattern = new(
        ScoringConstants.UpstreamMethodUrlPattern,
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Heuristically detects when an MCP tool error is faithfully passing through an upstream
    /// HTTP API rejection (e.g. GitHub REST 404, Microsoft Graph 401). Such messages are not
    /// produced by the tool's own validation surface; flagging them as "Anti-LLM" overstates
    /// tool quality issues and can be driven by the validator's synthetic-input choices rather
    /// than real server behaviour.
    /// </summary>
    private static bool LooksLikeUpstreamHttpPassThrough(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return false;
        }

        // Strong signal: HTTP method + URL appears AND a 4xx/5xx status reason phrase appears.
        return UpstreamMethodUrlPattern.IsMatch(errorMessage) && UpstreamHttpStatusPattern.IsMatch(errorMessage);
    }

    private static void AddFindingIfAny(List<ValidationFinding> findings, bool condition, string ruleId, ValidationFindingSeverity severity, string component, string summary, string recommendation)
    {
        if (!condition)
        {
            return;
        }

        findings.Add(new ValidationFinding
        {
            RuleId = ruleId,
            Category = "AiReadiness",
            Component = component,
            Severity = severity,
            Summary = summary,
            Recommendation = recommendation,
            Metadata =
            {
                [AiReadinessEvidenceKinds.MetadataKey] = AiReadinessEvidenceKinds.DeterministicSchemaHeuristic,
                [AiReadinessEvidenceKinds.ModelEvaluationImpactKey] = AiReadinessEvidenceKinds.NotMeasuredModelImpact
            }
        });
    }

    private static bool MissingRequiredArrayShape(JsonElement propertySchema)
    {
        return !propertySchema.TryGetProperty("items", out var items) ||
            items.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.True or JsonValueKind.False);
    }

    private static bool HasEnumLikeConstraint(JsonElement propertySchema)
    {
        if (propertySchema.TryGetProperty("enum", out var enumValues) && enumValues.ValueKind == JsonValueKind.Array && enumValues.GetArrayLength() > 0)
        {
            return true;
        }

        if (propertySchema.TryGetProperty("const", out var constValue) && constValue.ValueKind != JsonValueKind.Undefined && constValue.ValueKind != JsonValueKind.Null)
        {
            return true;
        }

        return false;
    }

    private static bool HasFormatLikeConstraint(JsonElement propertySchema)
    {
        if (propertySchema.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(format.GetString()))
        {
            return true;
        }

        if (propertySchema.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pattern.GetString()))
        {
            return true;
        }

        return false;
    }

    private static bool HasConstrainedAlternatives(JsonElement propertySchema, string propertyName)
    {
        if (!propertySchema.TryGetProperty(propertyName, out var alternatives) || alternatives.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var alternative in alternatives.EnumerateArray())
        {
            if (alternative.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if ((alternative.TryGetProperty("enum", out var enumValues) && enumValues.ValueKind == JsonValueKind.Array && enumValues.GetArrayLength() > 0) ||
                (alternative.TryGetProperty("const", out var constValue) && constValue.ValueKind != JsonValueKind.Null && constValue.ValueKind != JsonValueKind.Undefined))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSemanticGuidance(JsonElement propertySchema)
    {
        if (HasEnumLikeConstraint(propertySchema) || HasFormatLikeConstraint(propertySchema))
        {
            return true;
        }

        if (HasMeaningfulText(GetSchemaText(propertySchema, "description")) ||
            HasMeaningfulText(GetSchemaText(propertySchema, "title")))
        {
            return true;
        }

        if (propertySchema.TryGetProperty("examples", out var examples) &&
            examples.ValueKind == JsonValueKind.Array &&
            examples.GetArrayLength() > 0)
        {
            return true;
        }

        if (propertySchema.TryGetProperty("default", out var defaultValue) &&
            defaultValue.ValueKind != JsonValueKind.Null &&
            defaultValue.ValueKind != JsonValueKind.Undefined)
        {
            return true;
        }

        if ((propertySchema.TryGetProperty("minLength", out var minLength) && minLength.ValueKind == JsonValueKind.Number) ||
            (propertySchema.TryGetProperty("maxLength", out var maxLength) && maxLength.ValueKind == JsonValueKind.Number))
        {
            return true;
        }

        return false;
    }

    private static bool LooksLikeEnumeratedChoice(string propertyName, JsonElement propertySchema)
    {
        return HasSemanticMarker(propertyName, ScoringConstants.AiEnumeratedChoiceMarkers, splitCamelCase: true, lastTokenOnly: true) ||
               HasSemanticMarker(GetSchemaText(propertySchema, "title"), ScoringConstants.AiEnumeratedChoiceMarkers, splitCamelCase: false, lastTokenOnly: true);
    }

    private static bool LooksLikeStructuredFormatValue(string propertyName, JsonElement propertySchema)
    {
        return HasSemanticMarker(propertyName, ScoringConstants.AiStructuredFormatMarkers, splitCamelCase: true) ||
               HasSemanticMarker(GetSchemaText(propertySchema, "title"), ScoringConstants.AiStructuredFormatMarkers, splitCamelCase: false);
    }

    private static bool HasSemanticMarker(string? value, IReadOnlyCollection<string> markers, bool splitCamelCase, bool lastTokenOnly = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = new StringBuilder(value.Length * 2);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (!char.IsLetterOrDigit(character))
            {
                normalized.Append(' ');
                continue;
            }

            if (splitCamelCase && index > 0 && char.IsUpper(character) &&
                (char.IsLower(value[index - 1]) || char.IsDigit(value[index - 1])))
            {
                normalized.Append(' ');
            }

            normalized.Append(character);
        }

        var tokens = normalized.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lastTokenOnly
            ? tokens.Length > 0 && markers.Contains(tokens[^1], StringComparer.OrdinalIgnoreCase)
            : tokens.Any(token => markers.Contains(token, StringComparer.OrdinalIgnoreCase));
    }

    private static bool HasMeaningfulText(string? value)
    {
        return !string.IsNullOrWhiteSpace(value) && value.Trim().Length >= ScoringConstants.AiSemanticGuidanceMinimumLength;
    }

    private static string GetSchemaText(JsonElement propertySchema, string propertyName)
    {
        return propertySchema.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static string Truncate(string value, int length)
    {
        return value.Length <= length ? value : value[..length];
    }
}