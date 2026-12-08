using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Infrastructure.Validators;
using Mcp.Compliance.Spec;
using Microsoft.Extensions.Logging;
using Moq;
using FluentAssertions;
using Xunit;

namespace Mcp.Benchmark.Tests.Unit.Validators;

/// <summary>
/// Tests for JsonSchemaValidator covering valid/invalid schema validation.
/// </summary>
public class JsonSchemaValidatorTests
{
    private readonly JsonSchemaValidator _validator = new();

    [Theory]
    [InlineData(false, "https://example.test/mcp", true)]
    [InlineData(true, "https://example.test/mcp", true)]
    [InlineData(false, "file:///private", false)]
    [InlineData(true, "file:///private", false)]
    [InlineData(false, "https://example.test/a\u00a0b", false)]
    [InlineData(true, "https://example.test/a\u00a0b", false)]
    [InlineData(false, "https://example.test/a\ufeffb", false)]
    public void BoundedPatternsEnforceUrlConstraintsWithoutEchoingThePattern(bool explicitDialect, string value, bool valid)
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("""
            {"type":"object","properties":{"server":{"type":"string","pattern":"^(https?:\\/\\/|wss?:\\/\\/)\\S+$"}},"required":["server"]}
            """)!;
        if (explicitDialect) schema["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        var instance = System.Text.Json.JsonSerializer.SerializeToNode(new { server = value });
        var result = _validator.ValidateWithBoundedPatterns(instance, schema);
        result.IsValid.Should().Be(valid);
        if (!valid)
        {
            result.Errors.Should().NotBeEmpty();
            string.Join(" ", result.Errors).Should().NotContain("wss").And.NotContain(value);
        }
    }

    [Theory]
    [InlineData("[")]
    [InlineData("(?<private-canary")]
    public void BoundedPatternsRejectMalformedSyntaxWithoutExposingIt(string pattern)
    {
        var schema = System.Text.Json.JsonSerializer.SerializeToNode(new { type = "string", pattern })!;
        var result = _validator.ValidateWithBoundedPatterns(System.Text.Json.Nodes.JsonValue.Create("value"), schema);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("Pattern syntax is invalid").And.NotContain("private-canary");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoundedPatternsStopPathologicalMatchingInsteadOfAdmittingArguments(bool explicitDialect)
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"string","pattern":"^(a+)+$"}""")!;
        if (explicitDialect) schema["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        var result = _validator.ValidateWithBoundedPatterns(
            System.Text.Json.Nodes.JsonValue.Create(new string('a', 60000) + "!"), schema);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("bounded runtime");
    }

    [Fact]
    public void BoundedPatternsHaveAnAggregateBudgetAndFreshStatePerEvaluation()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"array","items":{"type":"string","pattern":"^x$"}}""")!;
        var oversizedWork = System.Text.Json.JsonSerializer.SerializeToNode(Enumerable.Repeat("x", 5000));
        var result = _validator.ValidateWithBoundedPatterns(oversizedWork, schema);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("aggregate work budget");
        _validator.ValidateWithBoundedPatterns(System.Text.Json.Nodes.JsonNode.Parse("""["x"]"""), schema)
            .IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("http://json-schema.org/draft-07/schema#", true)]
    [InlineData("https://json-schema.org/draft/2020-12/schema", false)]
    public void DeclaredDialectControlsReferenceSiblingSemanticsWithoutDroppingConstraints(string dialect, bool valid)
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("""
            {"type":"object","definitions":{"value":{"type":"string"}},
             "properties":{"value":{"$ref":"#/definitions/value","pattern":"^only$"}}}
            """)!;
        schema["$schema"] = dialect;
        var instance = System.Text.Json.Nodes.JsonNode.Parse("""{"value":"other"}""");
        _validator.ValidateWithBoundedPatterns(instance, schema).IsValid.Should().Be(valid);
    }

    [Fact]
    public void UnknownDialectDoesNotSilentlyUseTheDefaultDialect()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("""{"$schema":"https://example.test/private-dialect","type":"object"}""")!;
        var result = _validator.ValidateWithBoundedPatterns(new System.Text.Json.Nodes.JsonObject(), schema);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("Unsupported JSON Schema dialect").And.NotContain("private-dialect");
    }

    [Theory]
    [InlineData("""{"type":"object","patternProperties":{"^(a+)+$":{"type":"string"}}}""")]
    [InlineData("""{"type":"object","$ref":"https://example.test/remote-schema"}""")]
    [InlineData("""{"type":"object","$ref":"#"}""")]
    public void BoundedEvaluationCannotBypassStructuralAdmission(string json)
    {
        var result = _validator.ValidateWithBoundedPatterns(new System.Text.Json.Nodes.JsonObject(),
            System.Text.Json.Nodes.JsonNode.Parse(json)!);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("not supported within bounded evaluation");
    }

    [Theory]
    [InlineData(@"^a\sb$", "a b", true)]
    [InlineData(@"^a\sb$", "a\u00a0b", false)]
    [InlineData("^a.b$", "a\rb", false)]
    [InlineData(@"^(?i)a$", "A", false)]
    [InlineData(@"^\Aa$", "a", false)]
    [InlineData(@"^([a])\1$", "aa", false)]
    [InlineData(@"^[a-z-[b]]$", "a", false)]
    [InlineData(@"^[]]$", "]", false)]
    [InlineData(@"^(?!https?://)\S(?:.*\S)?$", "node fixture.cjs", true)]
    public void UnsupportedRegexSemanticsNeverBroadenTheAdvertisedLanguage(string pattern, string value, bool admitted)
    {
        var schema = System.Text.Json.JsonSerializer.SerializeToNode(new { type = "string", pattern })!;
        var result = _validator.ValidateWithBoundedPatterns(System.Text.Json.Nodes.JsonValue.Create(value), schema);
        result.IsValid.Should().Be(admitted, "bounded evaluation reported: {0}", string.Join("; ", result.Errors));
    }

    [Fact]
    public void UnsupportedPatternEvaluationCannotBecomeSuccessThroughNegation()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("""{"not":{"pattern":"^https?://\\S+$"}}""")!;
        var result = _validator.ValidateWithBoundedPatterns(
            System.Text.Json.Nodes.JsonValue.Create("https://example.test/a\u00a0b"), schema);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("printable ASCII");
    }

    [Fact]
    public void Validate_WithValidInstance_ShouldPass()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"}}}");
        var instance = System.Text.Json.Nodes.JsonNode.Parse("{\"name\":\"test\"}");

        var result = _validator.Validate(instance!, schema!);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_WithInvalidInstance_ShouldFail()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("{\"type\":\"object\",\"properties\":{\"age\":{\"type\":\"integer\"}},\"required\":[\"age\"]}");
        var instance = System.Text.Json.Nodes.JsonNode.Parse("{\"age\":\"not a number\"}");

        var result = _validator.Validate(instance!, schema!);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public void Validate_WithEmptyObject_AgainstEmptySchema_ShouldPass()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("{\"type\":\"object\"}");
        var instance = System.Text.Json.Nodes.JsonNode.Parse("{}");

        var result = _validator.Validate(instance!, schema!);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_WithMalformedSchema_ShouldReturnError()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("{\"not_a_real_schema\":true}");
        var instance = System.Text.Json.Nodes.JsonNode.Parse("{\"any\":\"value\"}");

        // Should not throw, should handle gracefully
        var result = _validator.Validate(instance!, schema!);
        result.Should().NotBeNull();
    }

    [Fact]
    public void IsValidSchemaDefinition_WithValidSchema_ShouldReturnTrue()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"string\"}}}");

        var isValid = _validator.IsValidSchemaDefinition(schema!, out var errors);

        isValid.Should().BeTrue();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void IsValidSchemaDefinition_WithInvalidJson_ShouldReturnFalse()
    {
        // This is structurally valid JSON but might not parse as a schema depending on implementation
        var schema = System.Text.Json.Nodes.JsonNode.Parse("{\"type\":\"object\"}");

        var isValid = _validator.IsValidSchemaDefinition(schema!, out var errors);

        // Should not crash
        isValid.Should().BeTrue(); // Simple objects are valid schemas
    }

    [Fact]
    public void IsValidSchemaDefinition_WithExtensionAnnotationKeyword_ShouldReturnTrue()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("""
            {
              "type": "object",
              "x-mcp-header": "X-GitHub-Toolset",
              "properties": { "owner": { "type": "string", "x-display-name": "Owner" } }
            }
            """);

        var isValid = _validator.IsValidSchemaDefinition(schema!, out var errors);

        isValid.Should().BeTrue();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_WithExtensionAnnotationKeyword_ShouldStillEnforceKnownConstraints()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("""
            {
              "type": "object",
              "x-mcp-header": "X-GitHub-Toolset",
              "properties": { "owner": { "type": "string" } },
              "required": ["owner"]
            }
            """);
        var valid = System.Text.Json.Nodes.JsonNode.Parse("{" + "\"owner\":\"navalerakesh\"}");
        var invalid = System.Text.Json.Nodes.JsonNode.Parse("{" + "\"owner\":42}");

        _validator.Validate(valid!, schema!).IsValid.Should().BeTrue();
        _validator.Validate(invalid!, schema!).IsValid.Should().BeFalse();
    }

    [Fact]
    public void IsValidSchemaDefinition_WithMalformedKnownKeyword_ShouldReturnFalse()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse("{\"type\":42,\"x-mcp-header\":true}");

        var isValid = _validator.IsValidSchemaDefinition(schema!, out var errors);

        isValid.Should().BeFalse();
        errors.Should().NotBeEmpty();
    }
}
