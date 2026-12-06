using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Json.Schema;
using Json.Schema.Keywords;
using Mcp.Benchmark.Core.Abstractions;

namespace Mcp.Benchmark.Infrastructure.Validators;

/// <summary>
/// Implementation of ISchemaValidator using JsonSchema.Net.
/// Supports JSON Schema Draft 2020-12.
/// </summary>
public class JsonSchemaValidator : ISchemaValidator
{
    private static readonly Dialect ExtensibleDraft202012 = CreateExtensibleDraft202012();
    private static readonly Dialect ExtensibleDraft7 = Dialect.Draft07.With([], allowUnknownKeywords: true);

    public SchemaValidationResult Validate(JsonNode? instance, JsonNode schema) =>
        Validate(instance, schema, boundedPatterns: false);

    public SchemaValidationResult ValidateWithBoundedPatterns(JsonNode? instance, JsonNode schema) =>
        Validate(instance, schema, boundedPatterns: true);

    private static SchemaValidationResult Validate(JsonNode? instance, JsonNode schema, bool boundedPatterns)
    {
        try
        {
            var schemaForEvaluation = schema.DeepClone();
            if (schemaForEvaluation is JsonObject schemaObject)
            {
                schemaObject.Remove("$id");
            }
            var dialect = boundedPatterns
                ? SelectDialect(schemaForEvaluation).With([new BoundedPatternKeyword()])
                : ExtensibleDraft202012;
            if (boundedPatterns)
            {
                using var definition = JsonDocument.Parse(schemaForEvaluation.ToJsonString());
                if (!new Services.SchemaInspectionContext(definition.RootElement).CanEvaluateSuppliedArguments())
                    throw new JsonSchemaException("Supplied schema is not supported within bounded evaluation.");
            }
            var jsonSchema = ParseSchema(schemaForEvaluation, dialect);
            
            // Convert JsonNode to JsonElement for evaluation
            // Note: JsonSchema.Net supports JsonNode, but we are seeing compilation errors suggesting it wants JsonElement.
            // This conversion ensures compatibility.
            using var doc = JsonDocument.Parse(instance?.ToJsonString() ?? "null");

            // Evaluate the instance against the schema
            var result = jsonSchema.Evaluate(doc.RootElement, new EvaluationOptions
            {
                OutputFormat = OutputFormat.List,
                AddAnnotationForUnknownKeywords = true
            });

            if (result.IsValid)
            {
                return new SchemaValidationResult { IsValid = true };
            }

            // Collect errors
            var errors = new List<string>();
            
            // Flatten the error list
            if (result.Details != null) 
            {
                foreach (var detail in result.Details)
                {
                    if (!detail.IsValid && detail.Errors != null)
                    {
                        foreach (var error in detail.Errors)
                        {
                            errors.Add($"Location: {detail.InstanceLocation}, Error: {error.Value}");
                        }
                    }
                }
            }
            else if (!result.IsValid)
            {
                 if (result.Errors != null)
                 {
                     foreach (var error in result.Errors)
                     {
                         errors.Add($"Error: {error.Value}");
                     }
                 }
                 else
                 {
                     errors.Add("Validation failed (no detailed errors returned).");
                 }
            }

            return new SchemaValidationResult
            {
                IsValid = false,
                Errors = errors
            };
        }
        catch (RegexMatchTimeoutException)
        {
            return new SchemaValidationResult
            {
                IsValid = false,
                Errors = ["Pattern evaluation exceeded its bounded runtime; arguments were not admitted."]
            };
        }
        catch (Exception ex)
        {
            return new SchemaValidationResult
            {
                IsValid = false,
                Errors = new List<string> { $"Schema processing error: {ex.Message}" }
            };
        }
    }

    public bool IsValidSchemaDefinition(JsonNode schema, out List<string> errors)
    {
        errors = new List<string>();
        try
        {
            // Parse the schema to ensure it's valid JSON Schema structure
            var schemaForEvaluation = schema.DeepClone();
            if (schemaForEvaluation is JsonObject schemaObject)
            {
                schemaObject.Remove("$id");
            }
            _ = ParseSchema(schemaForEvaluation);
            
            // Ideally we would validate against the meta-schema here, 
            // but successful parsing is sufficient for basic structural validity.
            return true;
        }
        catch (Exception ex)
        {
            errors.Add($"Invalid JSON Schema definition: {ex.Message}");
            return false;
        }
    }

    private static JsonSchema ParseSchema(JsonNode schema, Dialect? dialect = null) =>
        JsonSchema.FromText(
            schema.ToJsonString(),
            new BuildOptions { Dialect = dialect ?? ExtensibleDraft202012 });

    private static Dialect SelectDialect(JsonNode schema)
    {
        if (schema is not JsonObject schemaObject || !schemaObject.TryGetPropertyValue("$schema", out var declared))
            return ExtensibleDraft202012;
        if (declared is JsonValue value && value.TryGetValue<string>(out var uri))
        {
            if (Services.SchemaInspectionContext.IsDraft7Dialect(uri)) return ExtensibleDraft7;
            if (Services.SchemaInspectionContext.IsDraft202012Dialect(uri)) return ExtensibleDraft202012;
        }
        throw new JsonSchemaException("Unsupported JSON Schema dialect; supported dialects are 2020-12 and Draft-07.");
    }

    private static Dialect CreateExtensibleDraft202012() =>
        Dialect.Draft202012.With([], allowUnknownKeywords: true);

    private sealed class BoundedPatternKeyword : PatternKeyword
    {
        private int _remainingMatches = 4096;
        private TimeSpan _elapsed;

        public override object ValidateKeywordValue(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String ||
                value.GetString()!.Length > Services.SchemaInspectionContext.MaximumPatternCharacters)
                throw new JsonSchemaException("Pattern must be a bounded string of at most 4096 characters.");
            var pattern = value.GetString()!;
            ValidateSupportedSyntax(pattern);
            try
            {
                return new Regex(pattern, RegexOptions.ECMAScript | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(25));
            }
            catch (ArgumentException)
            {
                throw new JsonSchemaException("Pattern syntax is invalid.");
            }
        }

        public override KeywordEvaluation Evaluate(KeywordData keyword, EvaluationContext context)
        {
            if (context.Instance.ValueKind != JsonValueKind.String) return KeywordEvaluation.Ignore;
            if (context.Instance.GetString()!.Any(character => character is < ' ' or > '~'))
                throw new JsonSchemaException("Bounded pattern evaluation supports printable ASCII values only.");
            if (--_remainingMatches < 0 || _elapsed >= TimeSpan.FromMilliseconds(100))
                throw new JsonSchemaException("Pattern evaluation exceeded its aggregate work budget.");
            var started = Stopwatch.GetTimestamp();
            try
            {
                var result = base.Evaluate(keyword, context);
                if (!result.IsValid)
                    return new KeywordEvaluation { Keyword = Name, IsValid = false, Error = "String does not match its declared pattern." };
                return result;
            }
            finally { _elapsed += Stopwatch.GetElapsedTime(started); }
        }

        private static void ValidateSupportedSyntax(string pattern)
        {
            var inClass = false;
            var classStart = -1;
            for (var index = 0; index < pattern.Length; index++)
            {
                var character = pattern[index];
                if (character is < ' ' or > '~')
                    throw new JsonSchemaException("Bounded pattern evaluation supports printable ASCII patterns only.");
                if (character == '\\')
                {
                    if (++index >= pattern.Length ||
                        !"dDsSwWbBfnrtv\\/.^$|?*+()[]{}-".Contains(pattern[index]))
                        throw new JsonSchemaException("Pattern syntax is invalid or unsupported by bounded evaluation.");
                    continue;
                }
                if (character == '[')
                {
                    if (inClass) throw new JsonSchemaException("Pattern character-class subtraction is unsupported.");
                    inClass = true;
                    classStart = index + 1;
                    if (classStart < pattern.Length && pattern[classStart] == '^') classStart++;
                }
                else if (character == ']')
                {
                    if (!inClass || index == classStart)
                        throw new JsonSchemaException("Pattern character-class syntax is unsupported.");
                    inClass = false;
                }
                else if (!inClass && character == '(' && index + 1 < pattern.Length && pattern[index + 1] == '?' &&
                    (index + 2 >= pattern.Length || pattern[index + 2] is not (':' or '=' or '!')))
                    throw new JsonSchemaException("Pattern syntax is invalid or unsupported by bounded evaluation.");
            }
        }
    }
}
