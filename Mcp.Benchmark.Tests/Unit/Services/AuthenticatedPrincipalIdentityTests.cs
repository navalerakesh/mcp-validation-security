using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Core.Utilities;
using Mcp.Benchmark.Infrastructure.Services;
using Mcp.Benchmark.Infrastructure.Validators;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class AuthenticatedPrincipalIdentityTests
{
    [Theory]
    [InlineData("complete", AssuranceClaimOutcome.Satisfied)]
    [InlineData("allowed", AssuranceClaimOutcome.Violated)]
    [InlineData("wrong-actor", AssuranceClaimOutcome.Violated)]
    [InlineData("wrong-authentication", AssuranceClaimOutcome.Violated)]
    [InlineData("unknown-actor", AssuranceClaimOutcome.Incomplete)]
    [InlineData("unknown-authentication", AssuranceClaimOutcome.Incomplete)]
    [InlineData("status-only", AssuranceClaimOutcome.Incomplete)]
    [InlineData("unavailable", AssuranceClaimOutcome.Incomplete)]
    [InlineData("positive-failed", AssuranceClaimOutcome.Incomplete)]
    [InlineData("positive-after-denial", AssuranceClaimOutcome.Incomplete)]
    [InlineData("stale", AssuranceClaimOutcome.Incomplete)]
    public void TokenBoundBaseline_ShouldRequireIndependentPredicatesAndPriorControl(string variant, AssuranceClaimOutcome expected)
    {
        var result = Baseline(observation =>
        {
            if (variant == "positive-failed" && observation.CaseId == "control")
                return observation with { Decision = ControlledAuthorizationDecision.Denied };
            if (variant == "positive-after-denial" && observation.CaseId == "control")
                return observation with { ObservedAt = observation.ObservedAt!.Value.AddSeconds(8) };
            if (observation.CaseId != "actor-probe") return observation;
            return variant switch
            {
                "allowed" => observation with { Decision = ControlledAuthorizationDecision.Allowed },
                "wrong-actor" => observation with { EffectiveActorMatched = false },
                "wrong-authentication" => observation with { AuthenticationBindingMatched = false },
                "unknown-actor" => observation with { EffectiveActorMatched = null },
                "unknown-authentication" => observation with { AuthenticationBindingMatched = null },
                "status-only" => observation with { EffectiveActorMatched = null, AuthenticationBindingMatched = null, ScopeMatched = null },
                "unavailable" => observation with { ObserverOutcome = ValidationOutcome.Unavailable },
                "stale" => observation with
                {
                    OperationStartedAt = observation.OperationStartedAt!.Value.AddMinutes(-2),
                    OperationEndedAt = observation.OperationEndedAt!.Value.AddMinutes(-2),
                    ObservedAt = observation.ObservedAt!.Value.AddMinutes(-2)
                },
                _ => observation
            };
        });
        ControlledIdentitySecurityBaseline.HasCompleteSelection(result.Assurance.RequiredIdentityControls!).Should().BeTrue();
        var claims = ControlledIdentitySecurityBaseline.Project(result, result.Assurance.RequiredIdentityControls);
        claims.Single(claim => claim.Subject == "actor-binding").Outcome.Should().Be(expected);
        if (variant == "complete") claims.Should().OnlyContain(claim => claim.Outcome == AssuranceClaimOutcome.Satisfied);
    }

    [Theory]
    [InlineData("unchanged-principal")]
    [InlineData("changed-object")]
    [InlineData("changed-arguments")]
    [InlineData("effective-actor")]
    [InlineData("control-effective-actor")]
    [InlineData("control-role")]
    [InlineData("denial-role")]
    [InlineData("allowed-challenge")]
    [InlineData("positive-challenge")]
    public void PrincipalChallenge_ShouldRejectConfoundedOrUnchangedPairs(string variant)
    {
        var requirement = Baseline().Assurance.RequiredIdentityControls!;
        var contract = requirement.Contract with
        {
            Cases = requirement.Contract.Cases.Select(entry =>
            {
                if (entry.CaseId == "control")
                    return variant switch
                    {
                        "control-role" => entry with { IdentityRole = ControlledIdentityRole.CallerAssertion },
                        "control-effective-actor" => entry with { ExpectedEffectiveActorAlias = "actor-b" },
                        _ => entry
                    };
                if (entry.CaseId != "actor-probe") return entry;
                return variant switch
                {
                    "unchanged-principal" => entry with { Binding = entry.Binding with { ActorAlias = "actor-a" }, ExpectedEffectiveActorAlias = "actor-a" },
                    "changed-object" => entry with { Binding = entry.Binding with { ObjectAlias = "object-b" } },
                    "changed-arguments" => entry with { Binding = entry.Binding with { ArgumentsSha256 = new string('d', 64) } },
                    "effective-actor" => entry with { ExpectedEffectiveActorAlias = "actor-a" },
                    "denial-role" => entry with { IdentityRole = ControlledIdentityRole.DelegationReference },
                    "allowed-challenge" => entry with { ExpectedDecision = ControlledAuthorizationDecision.Allowed },
                    "positive-challenge" => entry with { IsPositiveControl = true, PositiveControlCaseId = null, ExpectedDecision = ControlledAuthorizationDecision.Allowed },
                    _ => entry
                };
            }).ToArray()
        };
        var admission = requirement.Admission;
        ControlledIdentityEvaluator.Evaluate(contract, [], admission.RunId, admission.TargetIdentitySha256, admission.RouteIdentitySha256,
            admission.ObserverId, DateTimeOffset.UtcNow).AdmittedContract.Should().BeNull();
    }

    [Theory]
    [InlineData("run")]
    [InlineData("target")]
    [InlineData("route")]
    [InlineData("observer")]
    [InlineData("key")]
    [InlineData("tamper")]
    [InlineData("envelope-downgrade")]
    public void SignedPrincipalChallenge_ShouldRetainIndependentAdmission(string variant)
    {
        var result = Baseline();
        var requirement = result.Assurance.RequiredIdentityControls!;
        var admission = requirement.Admission;
        using var untrusted = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        admission = variant switch
        {
            "run" => admission with { RunId = "other-run" },
            "target" => admission with { TargetIdentitySha256 = new string('d', 64) },
            "route" => admission with { RouteIdentitySha256 = new string('d', 64) },
            "observer" => admission with { ObserverId = "other-observer" },
            _ => admission
        };
        var json = requirement.SignedEvidenceJson;
        if (variant == "tamper") json = json.Replace("\"effectiveActorMatched\":true", "\"effectiveActorMatched\":false", StringComparison.Ordinal);
        if (variant == "envelope-downgrade") json = json.Replace("\"documentSchemaVersion\":\"1.2.0\"", "\"documentSchemaVersion\":\"1.1.0\"", StringComparison.Ordinal);
        var import = () => new ControlledIdentityEvidenceImporter().Import(json, requirement.Contract, admission,
            variant == "key" ? untrusted.ExportSubjectPublicKeyInfoPem() : requirement.TrustedObserverPublicKeyPem,
            ValidationAssessmentClock.GetTimestamp(result));
        import.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("1.0.0", "role", false)]
    [InlineData("1.0.0", "challenge", false)]
    [InlineData("1.1.0", "role", false)]
    [InlineData("1.1.0", "challenge", false)]
    [InlineData("1.2.0", "role", true)]
    [InlineData("1.2.0", "challenge", true)]
    public void ResultSchema_ShouldFencePrincipalRoleAndChallenge(string revision, string surface, bool accepted)
    {
        var original = Baseline().Assurance.RequiredIdentityControls!.Contract;
        var contract = original with
        {
            ContractRevision = revision,
            Cases = original.Cases.Select(entry => surface == "role" ? entry with { SecurityChallenge = null }
                : entry with { IdentityRole = ControlledIdentityRole.CallerAssertion }).ToArray()
        };
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "docs", "Schemas", "mcpval-validation-result.schema.json"));
        var schema = JsonNode.Parse(File.ReadAllText(path))!;
        var contractSchema = new JsonObject { ["$ref"] = "#/$defs/controlledIdentityContract", ["$defs"] = schema["$defs"]!.DeepClone() };
        foreach (var stringEnums in new[] { true, false })
        {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            if (stringEnums) options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            var validation = new JsonSchemaValidator().Validate(JsonSerializer.SerializeToNode(contract, options)!, contractSchema);
            validation.IsValid.Should().Be(accepted, string.Join(Environment.NewLine, validation.Errors));
        }
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    public void OlderAdmission_ShouldRejectPrincipalRoleWithoutChallenge(string revision)
    {
        var requirement = Baseline().Assurance.RequiredIdentityControls!;
        var contract = requirement.Contract with
        {
            ContractRevision = revision,
            Cases = requirement.Contract.Cases.Select(entry => entry with { SecurityChallenge = null }).ToArray()
        };
        var admission = requirement.Admission;
        ControlledIdentityEvaluator.Evaluate(contract, [], admission.RunId, admission.TargetIdentitySha256, admission.RouteIdentitySha256,
            admission.ObserverId, DateTimeOffset.UtcNow).AdmittedContract.Should().BeNull();
    }

    [Fact]
    public void ExistingDelegationPredicate_ShouldNotImplyTokenDelegationBaseline()
    {
        var requirement = Baseline().Assurance.RequiredIdentityControls!;
        var contract = requirement.Contract with
        {
            Cases = requirement.Contract.Cases.Select(entry => entry with
            {
                IdentityRole = ControlledIdentityRole.DelegationReference,
                SecurityChallenge = entry.CaseId == "actor-probe" ? ControlledIdentityChallenge.ActorSubstitution : entry.SecurityChallenge
            }).ToArray()
        };
        ControlledIdentitySecurityBaseline.HasCompleteSelection(requirement with { Contract = contract }).Should().BeFalse();
    }

    private static ValidationResult Baseline(Func<ControlledIdentityObservation, ControlledIdentityObservation>? transform = null)
    {
        var result = new ValidationResult();
        ControlledIdentityEvaluatorTests.AddSecurityBaseline(result,
            contractRevision: ControlledIdentityMatrixContract.AuthenticatedPrincipalRevision,
            transformCase: entry => entry with
            {
                IdentityRole = ControlledIdentityRole.AuthenticatedPrincipal,
                SecurityChallenge = entry.CaseId == "actor-probe" ? ControlledIdentityChallenge.AuthenticatedPrincipalSubstitution : entry.SecurityChallenge,
                ExpectedEffectiveActorAlias = entry.CaseId == "actor-probe" ? "actor-b" : entry.ExpectedEffectiveActorAlias,
                Binding = entry.Binding with
                {
                    ActorAlias = entry.CaseId == "actor-probe" ? "actor-b" : entry.Binding.ActorAlias,
                    ArgumentsSha256 = new string('c', 64)
                }
            }, transformObservation: transform);
        return result;
    }
}
