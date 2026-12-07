using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Services;
using Mcp.Benchmark.Tests.Fixtures;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class SavedAssessmentPlanTests
{
    [Fact]
    public void ArgumentOnlyCaptureCannotSilentlyDiscardAnAdmittedSavedPlan()
    {
        var configuration = OwnedConfiguration();
        SavedAssessmentPlans.Capture(configuration).Should().HaveCount(4);
        FluentActions.Invoking(() => ToolScenarioInputs.CapturePositiveScenarios(configuration))
            .Should().Throw<ArgumentException>().WithMessage("*cannot discard a saved assessment plan*");
    }

    [Theory]
    [InlineData("session=\"unterminated")]
    [InlineData("session=secret; broken")]
    [InlineData("session=secret, other=value")]
    [InlineData("session=secret;; other=value")]
    [InlineData("session=\"back\\slash\"")]
    public void AmbiguousCookieCredentialsMakeRetentionUnavailable(string header)
    {
        var server = new McpServerConfig { Authentication = null, Headers = new() { ["Cookie"] = header } };
        var guard = Mcp.Benchmark.Infrastructure.Http.McpAuthenticationHelper.CreatePrivateValueRetentionGuard(server);
        guard(JsonSerializer.SerializeToElement("public-value")).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CookieCredentialCaptureRetainsAllDuplicateValuesAndQuoteRepresentations(bool authenticationHeader)
    {
        const string cookie = "session=first-cookie; session=\"second-cookie\"";
        var server = new McpServerConfig { Authentication = new() { Type = "none" } };
        if (authenticationHeader) server.Authentication.CustomHeaders["cOoKiE"] = cookie;
        else server.Headers["Cookie"] = cookie;
        var guard = Mcp.Benchmark.Infrastructure.Http.McpAuthenticationHelper.CreatePrivateValueRetentionGuard(server);
        foreach (var secret in new[] { "first-cookie", "second-cookie", "\"second-cookie\"" })
            guard(JsonSerializer.SerializeToElement(secret)).Should().BeFalse();
        guard(JsonSerializer.SerializeToElement("public-value")).Should().BeTrue();
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("legacy-selection")]
    [InlineData("legacy-scenarios")]
    [InlineData("empty-journal")]
    [InlineData("oversized-journal")]
    [InlineData("duplicate-id")]
    [InlineData("invalid-operation")]
    [InlineData("invalid-outcome")]
    [InlineData("invalid-result-source")]
    [InlineData("missing-identity")]
    [InlineData("foreign-identity")]
    [InlineData("owner-literal-collision")]
    [InlineData("create-expected-error")]
    [InlineData("missing-scope-argument")]
    [InlineData("duplicate-scope-argument")]
    [InlineData("missing-cleanup")]
    [InlineData("missing-verification")]
    [InlineData("missing-ownership-read")]
    [InlineData("foreign-owner")]
    [InlineData("unbound-owner-input")]
    [InlineData("invalid-identity-type")]
    [InlineData("read-owner-marker")]
    [InlineData("read-owned-identity")]
    [InlineData("write-without-owner")]
    [InlineData("read-after-cleanup")]
    public void WritePlansRejectContradictoryAuthorityAndMissingRecoveryPrerequisites(string invalid)
    {
        var configuration = OwnedConfiguration();
        var plan = configuration.AssessmentPlan!;
        var create = plan.Cases[0];
        switch (invalid)
        {
            case "revision": plan.Revision = "unsupported"; break;
            case "legacy-selection": configuration.SpecificTools.Add("write"); break;
            case "legacy-scenarios": configuration.CustomScenarios.Add(new() { ToolName = "write", Parameters = new() }); break;
            case "empty-journal": plan.RecoveryJournalPath = ""; break;
            case "oversized-journal": plan.RecoveryJournalPath = new string('x', 4097); break;
            case "duplicate-id": plan.Cases[1].Id = "CREATE"; break;
            case "invalid-operation": create.Operation = (AssessmentOperation)999; break;
            case "invalid-outcome": create.ExpectedOutcome = (AssessmentExpectedOutcome)999; break;
            case "invalid-result-source": create.ResultSource = "implicit-auto-detection"; break;
            case "missing-identity": create.OwnedIdentity = null; break;
            case "foreign-identity": create.OwnedIdentity!.Output.CaseId = "another"; break;
            case "owner-literal-collision": create.Arguments!["owner"] = "fixed-marker"; break;
            case "create-expected-error": create.ExpectedOutcome = AssessmentExpectedOutcome.ApplicationError; break;
            case "missing-scope-argument": create.OwnedIdentity!.ScopeArguments.Add("missing"); break;
            case "duplicate-scope-argument":
                foreach (var item in plan.Cases) item.Arguments!["repo"] = "owned";
                create.OwnedIdentity!.ScopeArguments = ["repo", "repo"];
                break;
            case "missing-cleanup": plan.Cases.RemoveAt(2); break;
            case "missing-verification": plan.Cases.RemoveAt(3); break;
            case "missing-ownership-read": plan.Cases[1].VerifyRunOwnerPointer = null; break;
            case "foreign-owner": plan.Cases[2].OwnedBy = "verify-owner"; break;
            case "unbound-owner-input": plan.Cases[2].IdentityArgument = "different"; break;
            case "invalid-identity-type": create.OwnedIdentity!.Output.Type = "object"; break;
            case "read-owner-marker": plan.Cases[1].RunOwnerArgument = "owner"; break;
            case "read-owned-identity": plan.Cases[1].OwnedIdentity = create.OwnedIdentity; break;
            case "write-without-owner":
                plan.Cases[1].Operation = AssessmentOperation.Update;
                plan.Cases[1].OwnedBy = null;
                plan.Cases[1].IdentityArgument = null;
                plan.Cases[1].VerifyRunOwnerPointer = null;
                break;
            case "read-after-cleanup": plan.Cases.Add(new() { Id = "late-read", ToolName = "read", Operation = AssessmentOperation.Read }); break;
        }
        FluentActions.Invoking(() => SavedAssessmentPlans.Capture(configuration))
            .Should().Throw<ArgumentException>().Which.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void ReadPlanCasePopulationHasAnInclusiveBound(int count, bool admitted)
    {
        var configuration = ReadConfiguration(Enumerable.Range(0, count).Select(index => "read-" + index).ToArray());
        if (admitted) SavedAssessmentPlans.Capture(configuration).Should().HaveCount(count);
        else FluentActions.Invoking(() => SavedAssessmentPlans.Capture(configuration)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void CaseIdentityLengthIsBoundedWithoutRejectingItsBoundary(int length, bool admitted)
    {
        var configuration = ReadConfiguration(new string('a', length));
        if (admitted) SavedAssessmentPlans.Capture(configuration).Should().ContainSingle();
        else FluentActions.Invoking(() => SavedAssessmentPlans.Capture(configuration)).Should().Throw<ArgumentException>();
        configuration.AssessmentPlan!.Cases[0].Id = "valid/invalid";
        FluentActions.Invoking(() => SavedAssessmentPlans.Capture(configuration)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(16, true)]
    [InlineData(17, false)]
    public void DependencyPopulationIsBoundedBeforeExecution(int count, bool admitted)
    {
        var configuration = ReadConfiguration(Enumerable.Range(0, count + 1).Select(index => "read-" + index).ToArray());
        configuration.AssessmentPlan!.Cases[^1].DependsOn = configuration.AssessmentPlan.Cases.Take(count).Select(item => item.Id).ToList();
        if (admitted) SavedAssessmentPlans.Capture(configuration).Should().HaveCount(count + 1);
        else FluentActions.Invoking(() => SavedAssessmentPlans.Capture(configuration)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void BindingBudgetAppliesAcrossCasesNotJustWithinOneCase(int consumers, bool admitted)
    {
        var configuration = ReadConfiguration(Enumerable.Range(0, consumers + 1).Select(index => "read-" + index).ToArray());
        foreach (var item in configuration.AssessmentPlan!.Cases.Skip(1))
        {
            item.DependsOn = ["read-0"];
            item.Bindings = Enumerable.Range(0, 16).ToDictionary(index => "arg-" + index,
                _ => new AssessmentOutputBinding { CaseId = "read-0", Pointer = "/id", Type = "integer" });
        }
        if (admitted) SavedAssessmentPlans.Capture(configuration).Should().HaveCount(consumers + 1);
        else FluentActions.Invoking(() => SavedAssessmentPlans.Capture(configuration)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(16, true)]
    [InlineData(17, false)]
    public void LiteralArgumentsRespectBothPerCaseAndAggregateByteBudgets(int count, bool admitted)
    {
        var configuration = ReadConfiguration(Enumerable.Range(0, count).Select(index => "read-" + index).ToArray());
        foreach (var item in configuration.AssessmentPlan!.Cases)
            item.Arguments!["a"] = new string('x', 65528);
        if (admitted) SavedAssessmentPlans.Capture(configuration).Should().HaveCount(count);
        else FluentActions.Invoking(() => SavedAssessmentPlans.Capture(configuration)).Should().Throw<ArgumentException>();
    }

    private static ToolTestingConfig ReadConfiguration(params string[] ids) => new()
    {
        AssessmentPlan = new()
        {
            RecoveryJournalPath = "private.jsonl",
            Cases = ids.Select(id => new SavedAssessmentCase { Id = id, ToolName = "read", Operation = AssessmentOperation.Read }).ToList()
        }
    };

    [Theory]
    [InlineData("empty-name")]
    [InlineData("long-name")]
    [InlineData("literal-collision")]
    [InlineData("undeclared-dependency")]
    [InlineData("invalid-type")]
    [InlineData("unowned-identity")]
    public void ReadBindingsRejectUndeclaredInputsAndIdentityAuthority(string invalid)
    {
        var configuration = ReadConfiguration("source", "consumer");
        var consumer = configuration.AssessmentPlan!.Cases[1];
        consumer.DependsOn = ["source"];
        var name = invalid == "empty-name" ? "" : invalid == "long-name" ? new string('a', 513) : "argument";
        consumer.Bindings[name] = new() { CaseId = "source", Pointer = "/value", Type = "string" };
        switch (invalid)
        {
            case "literal-collision": consumer.Arguments![name] = "literal"; break;
            case "undeclared-dependency": consumer.DependsOn.Clear(); break;
            case "invalid-type": consumer.Bindings[name].Type = "object"; break;
            case "unowned-identity": consumer.IdentityArgument = name; break;
        }
        FluentActions.Invoking(() => SavedAssessmentPlans.Capture(configuration))
            .Should().Throw<ArgumentException>().Which.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("string")]
    [InlineData("integer")]
    [InlineData("number")]
    [InlineData("boolean")]
    public void ReadBindingsCaptureEverySupportedScalarAtTheArgumentNameLimit(string type)
    {
        var configuration = ReadConfiguration("source", "consumer");
        configuration.AssessmentPlan!.RecoveryJournalPath = new string('a', 4096);
        var consumer = configuration.AssessmentPlan.Cases[1];
        consumer.DependsOn = ["source"];
        var name = new string('a', 512);
        consumer.Bindings[name] = new() { CaseId = "source", Pointer = "/value", Type = type };
        var captured = SavedAssessmentPlans.Capture(configuration);
        consumer.Bindings[name].Pointer = "/changed";
        captured[1].Bindings[name].Pointer.Should().Be("/value");
        captured[1].Bindings[name].Type.Should().Be(type);
    }

    [Theory]
    [InlineData("owner-argument", 512, true)]
    [InlineData("owner-argument", 513, false)]
    [InlineData("scope-arguments", 16, true)]
    [InlineData("scope-arguments", 17, false)]
    [InlineData("case-bindings", 16, true)]
    [InlineData("case-bindings", 17, false)]
    public void WriteAuthorityAndBindingBoundariesAreInclusive(string boundary, int count, bool admitted)
    {
        var configuration = boundary == "case-bindings" ? ReadConfiguration("source", "consumer") : OwnedConfiguration();
        var cases = configuration.AssessmentPlan!.Cases;
        switch (boundary)
        {
            case "owner-argument": cases[0].RunOwnerArgument = new string('a', count); break;
            case "scope-arguments":
                var names = Enumerable.Range(0, count).Select(index => "scope-" + index).ToList();
                foreach (var item in cases)
                    foreach (var name in names) item.Arguments![name] = "owned";
                cases[0].OwnedIdentity!.ScopeArguments = names;
                break;
            case "case-bindings":
                cases[1].DependsOn = ["source"];
                cases[1].Bindings = Enumerable.Range(0, count).ToDictionary(index => "argument-" + index,
                    _ => new AssessmentOutputBinding { CaseId = "source", Pointer = "/id", Type = "integer" });
                break;
        }
        if (admitted) SavedAssessmentPlans.Capture(configuration).Should().HaveCount(cases.Count);
        else FluentActions.Invoking(() => SavedAssessmentPlans.Capture(configuration)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(ValidationOutcome.Succeeded, false, ValidationOutcome.Succeeded)]
    [InlineData(ValidationOutcome.Succeeded, true, ValidationOutcome.Inconclusive)]
    [InlineData(ValidationOutcome.Failed, true, ValidationOutcome.Failed)]
    [InlineData(ValidationOutcome.Cancelled, true, ValidationOutcome.Cancelled)]
    [InlineData(ValidationOutcome.AuthRequired, false, ValidationOutcome.AuthRequired)]
    public void ResidualFinalizationPreservesObservedFailuresAndOnlyWithholdsUnverifiedSuccess(
        ValidationOutcome observed, bool outstanding, ValidationOutcome expected)
    {
        var evidence = new AssessmentCaseEvidence { Outcome = observed, OutstandingCleanup = outstanding, Summary = "Recorded outcome." };
        SavedAssessmentPlans.EffectiveOutcome(evidence).Should().Be(expected);
        SavedAssessmentPlans.FinalizeResiduals([evidence]);
        evidence.Outcome.Should().Be(expected);
        if (observed != expected) evidence.Summary.Should().Contain("outstanding cleanup prevents");
        else evidence.Summary.Should().Be("Recorded outcome.");
        var summary = evidence.Summary;
        SavedAssessmentPlans.FinalizeResiduals([evidence]);
        evidence.Summary.Should().Be(summary);
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("1", true)]
    [InlineData("9", true)]
    [InlineData("", false)]
    [InlineData("01", false)]
    [InlineData("+1", false)]
    [InlineData("-1", false)]
    [InlineData("1 ", false)]
    [InlineData("0a", false)]
    [InlineData("10", false)]
    [InlineData("2147483648", false)]
    [InlineData("1/child", false)]
    public void ArrayBindingsRequireCanonicalInRangeIndices(string index, bool admitted)
    {
        using var document = JsonDocument.Parse("""{"values":[0,1,2,3,4,5,6,7,8,9]}""");
        var accepted = SavedAssessmentPlans.TrySelect(document.RootElement,
            new() { Pointer = "/values/" + index, Type = "integer" }, out var selected, out var failure);
        accepted.Should().Be(admitted);
        if (admitted) { selected.GetRawText().Should().Be(index); failure.Should().BeNull(); }
        else failure.Should().Be(AssessmentBindingFailure.MissingValue);
    }

    [Theory]
    [InlineData("""{"id":42}""")]
    [InlineData("42")]
    [InlineData("null")]
    public void MissingObjectPropertiesCannotBeReinterpretedAsArrayOffsets(string json)
    {
        using var document = JsonDocument.Parse(json);
        SavedAssessmentPlans.TrySelect(document.RootElement, new() { Pointer = "/0", Type = "integer" },
            out _, out var failure).Should().BeFalse();
        failure.Should().Be(AssessmentBindingFailure.MissingValue);
    }

    [Theory]
    [InlineData(4094, 'a', true)]
    [InlineData(4095, 'a', false)]
    [InlineData(2047, '\u00e9', true)]
    [InlineData(2048, '\u00e9', false)]
    public void BoundStringsHonorTheEncodedByteLimitIncludingQuotes(int characters, char character, bool admitted)
    {
        using var document = JsonDocument.Parse("\"" + new string(character, characters) + "\"");
        SavedAssessmentPlans.IsBoundScalar(document.RootElement, "string").Should().Be(admitted);
        SavedAssessmentPlans.IsBoundScalar(default, "string").Should().BeFalse();
    }

    [Fact]
    public void DerivedIdentityMustPassTheRetentionGuardAgain()
    {
        using var document = JsonDocument.Parse("""{"url":"https://example.test/items/1"}""");
        var binding = new AssessmentOutputBinding
        {
            Pointer = "/url", Type = "integer", UrlPathInteger = new() { ExpectedOrigin = "https://example.test", PathPrefix = "/items/" }
        };
        var inspected = new List<JsonValueKind>();
        SavedAssessmentPlans.TrySelect(document.RootElement, binding, out var selected, out var failure, value =>
        {
            inspected.Add(value.ValueKind);
            return value.ValueKind == JsonValueKind.String;
        }).Should().BeFalse();
        inspected.Should().Equal(JsonValueKind.String, JsonValueKind.Number);
        selected.ValueKind.Should().Be(JsonValueKind.Undefined);
        failure.Should().Be(AssessmentBindingFailure.PrivateValueUnavailable);
        binding.UrlPathInteger.ExpectedOrigin = "http://example.test";
        FluentActions.Invoking(() => SavedAssessmentPlans.TrySelect(document.RootElement, binding, out _))
            .Should().Throw<ArgumentException>().WithMessage("*HTTPS origin*");
    }

    [Theory]
    [InlineData(@"C:\private\run.jsonl.")]
    [InlineData(@"C:\private\run.jsonl ")]
    [InlineData(@"C:\private.\run.jsonl")]
    [InlineData("C:/private /run.jsonl")]
    [InlineData(@"C:\private\NUL.jsonl")]
    [InlineData(@"C:\PRIVAT~1\run.jsonl")]
    public void WindowsJournalPathsRejectAliasesBeforeNormalization(string path)
    {
        FluentActions.Invoking(() => SavedAssessmentJournalStorage.RejectWindowsNormalizationAliases(path))
            .Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(@"C:\private\.\run.jsonl")]
    [InlineData("C:/private/other/../run.jsonl")]
    public void WindowsJournalPathsPreserveOrdinaryNavigationSegments(string path)
    {
        FluentActions.Invoking(() => SavedAssessmentJournalStorage.RejectWindowsNormalizationAliases(path))
            .Should().NotThrow();
    }

    [Theory]
    [InlineData("{}", AssessmentBindingFailure.MissingValue)]
    [InlineData("{\"url\":42}", AssessmentBindingFailure.UnexpectedTypeOrSize)]
    [InlineData("{\"url\":\"https://other.test/items/42\"}", AssessmentBindingFailure.UrlNotAdmitted)]
    [InlineData("{\"url\":\"https://example.test/other/42\"}", AssessmentBindingFailure.UrlNotAdmitted)]
    [InlineData("{\"url\":\"https://example.test/items/042\"}", AssessmentBindingFailure.InvalidUrlInteger)]
    public void BindingDiagnostics_ShouldExplainTheConstraintWithoutReturningPrivateValues(string json, AssessmentBindingFailure expected)
    {
        using var document = JsonDocument.Parse(json);
        var binding = new AssessmentOutputBinding
        {
            CaseId = "create", Pointer = "/url", Type = "integer",
            UrlPathInteger = new() { ExpectedOrigin = "https://example.test", PathPrefix = "/items/" }
        };
        SavedAssessmentPlans.TrySelect(document.RootElement, binding, out _, out var failure).Should().BeFalse();
        failure.Should().Be(expected);
        SavedAssessmentPlans.TrySelect(document.RootElement, binding, out _, out var privateFailure, _ => false)
            .Should().BeFalse();
        privateFailure.Should().Be(expected == AssessmentBindingFailure.MissingValue
            ? AssessmentBindingFailure.MissingValue : AssessmentBindingFailure.PrivateValueUnavailable);
    }

    [Fact]
    public void OrdinaryNoPlanValidationDoesNotAdmitOrCreateJournalStorage()
    {
        SavedAssessmentJournal.Begin(new ToolTestingConfig(), new McpServerConfig()).Should().BeNull();
    }

    [Fact]
    public void PreparedJournalCannotBeReusedForAnotherTargetPlanOrPath()
    {
        var directory = Path.GetFullPath(Path.Combine(".artifacts", "prepared-journal-" + Guid.NewGuid().ToString("N")));
        CreatePrivateDirectory(directory);
        try
        {
            var configuration = OwnedConfiguration();
            var path = Path.Combine(directory, "run.jsonl");
            configuration.AssessmentPlan!.RecoveryJournalPath = path;
            var server = new McpServerConfig { Endpoint = "https://example.test/original" };
            using var prepared = SavedAssessmentJournalStorage.Prepare(configuration, server);
            SavedAssessmentJournal.Current.Should().NotBeNull();
            FluentActions.Invoking(() => SavedAssessmentJournal.Begin(configuration,
                new McpServerConfig { Endpoint = "https://example.test/other" }, reusePrepared: true)).Should().Throw<ArgumentException>();
            configuration.AssessmentPlan.RecoveryJournalPath = Path.Combine(directory, "other.jsonl");
            FluentActions.Invoking(() => SavedAssessmentJournal.Begin(configuration, server, reusePrepared: true))
                .Should().Throw<ArgumentException>();
            configuration.AssessmentPlan.RecoveryJournalPath = path;
            configuration.AssessmentPlan.Cases[0].ToolName = "different";
            FluentActions.Invoking(() => SavedAssessmentJournal.Begin(configuration, server, reusePrepared: true))
                .Should().Throw<ArgumentException>();
            FluentActions.Invoking(() => SavedAssessmentJournal.Begin(new ToolTestingConfig(), server, reusePrepared: true))
                .Should().Throw<ArgumentException>();
            configuration.AssessmentPlan.Cases[0].ToolName = "write";
            SavedAssessmentJournal.Begin(configuration, server, reusePrepared: true).Should().BeNull();
            FluentActions.Invoking(() => SavedAssessmentJournal.Begin(configuration, server, reusePrepared: true))
                .Should().Throw<ArgumentException>();
        }
        finally { Directory.Delete(directory, recursive: true); }
        SavedAssessmentJournal.Current.Should().BeNull();
    }

    [Fact]
    public void PrivateJournalCreationIsDurableAndNeverOverwrites()
    {
        var directory = Path.GetFullPath(Path.Combine(".artifacts", "private-journal-" + Guid.NewGuid().ToString("N")));
        CreatePrivateDirectory(directory);
        var path = Path.Combine(directory, "run.jsonl");
        try
        {
            using (var stream = SavedAssessmentJournalStorage.Create(path))
            {
                stream.Write("private-recovery\n"u8);
                stream.Flush(flushToDisk: true);
            }
            if (OperatingSystem.IsWindows())
                SavedAssessmentJournalStorage.VerifyWindowsSecurity(new FileInfo(path).GetAccessControl());
            else File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var original = File.ReadAllBytes(path);
            FluentActions.Invoking(() => SavedAssessmentJournalStorage.Create(path)).Should().Throw<ArgumentException>();
            File.ReadAllBytes(path).Should().Equal(original);
            if (OperatingSystem.IsWindows())
            {
                var info = new DirectoryInfo(directory);
                var security = info.GetAccessControl();
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    FileSystemRights.ReadData, AccessControlType.Allow));
                info.SetAccessControl(security);
            }
            else File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                     UnixFileMode.UserExecute | UnixFileMode.OtherRead);
            FluentActions.Invoking(() => SavedAssessmentJournalStorage.Create(Path.Combine(directory, "unsafe.jsonl")))
                .Should().Throw<ArgumentException>();
            File.Exists(Path.Combine(directory, "unsafe.jsonl")).Should().BeFalse();
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    internal static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var identity = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetOwner(identity.User!);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
            new DirectoryInfo(path).Create(security);
        }
        else
        {
            Directory.CreateDirectory(path);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void EndpointSecretsBlockSavedPlansWithoutChangingOrdinaryRoutes()
    {
        var credential = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var endpoint = "https://example.test/mcp?api_key=" + credential;
        var server = new McpServerConfig { Endpoint = endpoint, Transport = "http", Authentication = null };
        var guard = Mcp.Benchmark.Infrastructure.Http.McpAuthenticationHelper.CreatePrivateValueRetentionGuard(server);
        guard(JsonSerializer.SerializeToElement(credential)).Should().BeFalse();
        var configuration = new McpValidatorConfiguration
        {
            Server = server, Assurance = new() { Profile = "inventory" },
            Execution = new() { Mode = ExecutionMode.Elevated, ConfirmElevatedRisk = true }
        };
        configuration.Validation.Categories.ToolTesting = OwnedConfiguration();
        ComprehensiveAssessmentRequirements.GetPreflightErrors(configuration, false)
            .Should().Contain(error => error.Contains("endpoint", StringComparison.OrdinalIgnoreCase));
        configuration.Validation.Categories.ToolTesting.AssessmentPlan = null;
        ComprehensiveAssessmentRequirements.GetPreflightErrors(configuration, false)
            .Should().NotContain(error => error.Contains("endpoint", StringComparison.OrdinalIgnoreCase));
        string.Equals(server.Endpoint, endpoint, StringComparison.Ordinal).Should().BeTrue();
    }

    [Fact]
    public void CleanupVerificationMustFollowTheLastMutationOfItsOwner()
    {
        var config = OwnedConfiguration();
        config.AssessmentPlan!.Cases.Add(new()
        {
            Id = "late-cleanup", ToolName = "write", Operation = AssessmentOperation.Cleanup, OwnedBy = "create",
            DependsOn = ["create"], Bindings = new() { ["id"] = IdentityBinding() }, IdentityArgument = "id"
        });
        FluentActions.Invoking(() => SavedAssessmentPlans.Capture(config)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void OwnedIdentityCannotSwitchItsLiteralScope()
    {
        var config = OwnedConfiguration();
        config.AssessmentPlan!.Cases[0].OwnedIdentity!.ScopeArguments = ["scope"];
        foreach (var item in config.AssessmentPlan.Cases) item.Arguments!["scope"] = "approved";
        SavedAssessmentPlans.Capture(config).Should().HaveCount(4);
        config.AssessmentPlan.Cases[2].Arguments!["scope"] = "different";
        FluentActions.Invoking(() => SavedAssessmentPlans.Capture(config)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void OutstandingCleanupCannotBecomeASatisfiedCanonicalClaim()
    {
        var result = NativeAssessmentEvaluatorTests.CompleteResult();
        result.ToolValidation!.AssessmentCases =
        [
            new() { CaseId = "create", Scope = SavedAssessmentPlans.Scope("create"),
                Outcome = ValidationOutcome.Succeeded, Effect = "target-reported-completed", OutstandingCleanup = true }
        ];
        var descriptor = new Mcp.Benchmark.Infrastructure.Scenarios.SavedAssessmentScenarioPack(OwnedConfiguration())
            .GetScenarios()[0].Descriptor;
        var projection = Mcp.Benchmark.Infrastructure.Scenarios.SavedAssessmentScenarioPack.Project(descriptor, result, false);
        result.Evidence.Coverage.AddRange(projection.Coverage);
        result.Assurance = AssuranceAssessmentEngine.Evaluate(result, AssuranceProfileCatalog.Inventory);
        result.PolicyOutcome = ValidationPolicyEvaluator.Evaluate(result, ValidationPolicyModes.Balanced);
        var claim = result.Assurance.Claims.Single(claim =>
            claim.Metadata.GetValueOrDefault("layerId") == SavedAssessmentPlans.LayerId &&
            claim.Metadata.GetValueOrDefault("caseId") == "create");
        claim.Outcome.Should().Be(AssuranceClaimOutcome.Incomplete);
        result.PolicyOutcome.BlockingClaimIds.Should().Contain(claim.ClaimId);
        AssuranceExitCodeMapper.Map(result).Should().Be(AssuranceExitCodeMapper.Failed);
    }

    [Fact]
    public void BindingCredentialGuardUsesTransientReferencesAndFailsClosedWhenUnavailable()
    {
        var variable = "MCPVAL_OWNED_GUARD_" + Guid.NewGuid().ToString("N");
        var credential = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Environment.SetEnvironmentVariable(variable, credential);
        try
        {
            var server = new McpServerConfig { Authentication = new()
            { Type = "bearer", TokenRef = new() { Provider = "environment", Name = variable } } };
            var guard = Mcp.Benchmark.Infrastructure.Http.McpAuthenticationHelper.CreatePrivateValueRetentionGuard(server);
            guard(JsonSerializer.SerializeToElement("owned-object")).Should().BeTrue();
            guard(JsonSerializer.SerializeToElement(credential)).Should().BeFalse();
            guard(JsonSerializer.SerializeToElement("Bearer " + credential)).Should().BeFalse();
            Environment.SetEnvironmentVariable(variable, null);
            guard(JsonSerializer.SerializeToElement("owned-object")).Should().BeFalse();
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public void PublicOutputSymlinkCannotAliasThePrivateJournalRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var root = Path.GetFullPath(Path.Combine(".artifacts", "journal-alias-" + Guid.NewGuid().ToString("N")));
        var real = Path.Combine(root, "real");
        var privateDirectory = Path.Combine(real, "reports", "private");
        Directory.CreateDirectory(privateDirectory);
        File.SetUnixFileMode(privateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var alias = Path.Combine(root, "alias");
        Directory.CreateSymbolicLink(alias, real);
        try
        {
            FluentActions.Invoking(() => SavedAssessmentJournalStorage.ValidateLocation(
                Path.Combine(privateDirectory, "run.jsonl"), Path.Combine(alias, "reports"))).Should().Throw<ArgumentException>();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    internal static AssessmentOutputBinding IdentityBinding() => new() { CaseId = "create", Pointer = "/id", Type = "string" };

    internal static ToolTestingConfig OwnedConfiguration() => new()
    {
        TestParameterValidation = false,
        AssessmentPlan = new()
        {
            RecoveryJournalPath = "private.jsonl", Cases =
            [
                new() { Id = "create", ToolName = "write", Operation = AssessmentOperation.Create, RunOwnerArgument = "owner",
                    OwnedIdentity = new() { Output = IdentityBinding(), ScopeArguments = [] } },
                new() { Id = "verify-owner", ToolName = "read", Operation = AssessmentOperation.Read, OwnedBy = "create",
                    DependsOn = ["create"], Bindings = new() { ["id"] = IdentityBinding() }, VerifyRunOwnerPointer = "/owner", IdentityArgument = "id" },
                new() { Id = "cleanup", ToolName = "write", Operation = AssessmentOperation.Cleanup, OwnedBy = "create",
                    DependsOn = ["create"], Bindings = new() { ["id"] = IdentityBinding() }, IdentityArgument = "id" },
                new() { Id = "verify-cleanup", ToolName = "read", Operation = AssessmentOperation.VerifyCleanup, OwnedBy = "create",
                    DependsOn = ["create", "cleanup"], Bindings = new() { ["id"] = IdentityBinding() },
                    Assertion = new() { Pointer = "/closed", Expected = JsonSerializer.SerializeToElement(true) }, IdentityArgument = "id" }
            ]
        }
    };

    [Theory]
    [InlineData("https://example.test/approved/items/17", true, 17L)]
    [InlineData("https://example.test/approved/items/1", true, 1L)]
    [InlineData("https://example.test/approved/items/9223372036854775807", true, long.MaxValue)]
    [InlineData("https://other.test/approved/items/17", false)]
    [InlineData("https://example.test/other/items/17", false)]
    [InlineData("https://example.test/approved/items/%31%37", false)]
    [InlineData("https://example.test/approved/items/17%2F18", false)]
    [InlineData("https://example.test/approved/items/9223372036854775808", false)]
    [InlineData("https://example.test/approved/items/017", false)]
    [InlineData("https://example.test/approved/items/0", false)]
    [InlineData("https://example.test/approved/items/17?route=other", false)]
    [InlineData("https://example.test/approved/items/17#other", false)]
    [InlineData("https://user@example.test/approved/items/17", false)]
    [InlineData("https://example.test/approved/items/../17", false)]
    [InlineData("https://example.test/approved/items/17/", false)]
    public void UrlExtractionUsesOnlyAnExplicitGuardedCanonicalInteger(string url, bool accepted, long expected = 0)
    {
        var binding = new AssessmentOutputBinding
        {
            CaseId = "create", Pointer = "/url", Type = "integer",
            UrlPathInteger = new() { ExpectedOrigin = "https://example.test", PathPrefix = "/approved/items/" }
        };
        SavedAssessmentPlans.TrySelect(JsonSerializer.SerializeToElement(new { id = "999999", url }), binding, out var selected)
            .Should().Be(accepted);
        if (accepted)
        {
            selected.ValueKind.Should().Be(JsonValueKind.Number);
            selected.GetInt64().Should().Be(expected);
        }
        var originalIdentity = SavedAssessmentPlans.BindingIdentity(binding);
        binding.UrlPathInteger.PathPrefix = "/other/items/";
        SavedAssessmentPlans.BindingIdentity(binding).Should().NotBe(originalIdentity);
    }

    [Theory]
    [InlineData("http://example.test", "/items/", "integer")]
    [InlineData("https://example.test/", "/items/", "integer")]
    [InlineData("https://user@example.test", "/items/", "integer")]
    [InlineData("https://example.test", "/items/%2f/", "integer")]
    [InlineData("https://example.test", "/items/../", "integer")]
    [InlineData("https://example.test", "/items/", "string")]
    public void MalformedExtractionPolicyFailsCaptureBeforeDispatch(string origin, string prefix, string type)
    {
        var config = new ToolTestingConfig { AssessmentPlan = new() { RecoveryJournalPath = "private.jsonl", Cases =
        [
            new() { Id = "source", ToolName = "read" },
            new() { Id = "bound", ToolName = "read", DependsOn = ["source"],
                Bindings = new() { ["id"] = new() { CaseId = "source", Pointer = "/url", Type = type,
                    UrlPathInteger = new() { ExpectedOrigin = origin, PathPrefix = prefix } } } }
        ] } };
        FluentActions.Invoking(() => SavedAssessmentPlans.Capture(config)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ExtractionApprovalIsCapturedImmutablyAndParticipatesInScopeIdentity()
    {
        var binding = new AssessmentOutputBinding { CaseId = "source", Pointer = "/url", Type = "integer",
            UrlPathInteger = new() { ExpectedOrigin = "https://example.test", PathPrefix = "/items/" } };
        var configuration = new McpValidatorConfiguration();
        configuration.Validation.Categories.ToolTesting.AssessmentPlan = new() { RecoveryJournalPath = "private.jsonl", Cases =
        [
            new() { Id = "source", ToolName = "read" },
            new() { Id = "bound", ToolName = "read", DependsOn = ["source"], Bindings = new() { ["id"] = binding } }
        ] };
        var captured = SavedAssessmentPlans.Capture(configuration.Validation.Categories.ToolTesting);
        var digest = ValidationComparisonIdentity.ComputeScopeDigest(configuration);
        binding.UrlPathInteger.ExpectedOrigin = "https://other.test";
        captured[1].Bindings["id"].UrlPathInteger!.ExpectedOrigin.Should().Be("https://example.test");
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().NotBe(digest);
        SavedAssessmentPlans.BindingIdentity(captured[1].Bindings["id"]).Should().NotBe(SavedAssessmentPlans.BindingIdentity(binding));
    }

    [Fact]
    public void MultipleCasesPreserveExactOperationAndPrivateArguments()
    {
        var config = new ToolTestingConfig { AssessmentPlan = new() { RecoveryJournalPath = "private.jsonl",
            Cases = [new() { Id = "first", ToolName = "read", Arguments = new() { ["id"] = "private" } },
                new() { Id = "second", ToolName = "read", DependsOn = ["first"] }] } };
        SavedAssessmentPlans.Capture(config).Select(item => item.Id).Should().Equal("first", "second");
        var full = new McpValidatorConfiguration();
        full.Validation.Categories.ToolTesting = config;
        JsonSerializer.Serialize(full.CloneWithoutSecrets()).Should().NotContain("private");
        FluentActions.Invoking(() => SavedAssessmentPlans.Capture(full.CloneWithoutSecrets().Validation.Categories.ToolTesting))
            .Should().Throw<ArgumentException>("a public clone must never silently become authority for an unrestricted rerun");
        config.AssessmentPlan.Cases[0].Arguments!["id"].Should().Be("private");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("second")]
    [InlineData("first")]
    public void InvalidDependenciesAreRejectedBeforeExecution(string dependency)
    {
        var config = new ToolTestingConfig { AssessmentPlan = new() { RecoveryJournalPath = "private.jsonl",
            Cases = [new() { Id = "first", ToolName = "read", DependsOn = [dependency] }, new() { Id = "second", ToolName = "read" }] } };
        FluentActions.Invoking(() => SavedAssessmentPlans.Capture(config)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("\"id\"", "string", true)]
    [InlineData("42", "string", false)]
    [InlineData("\"42\"", "integer", false)]
    [InlineData("42.5", "integer", false)]
    [InlineData("null", "string", false)]
    [InlineData("{}", "string", false)]
    [InlineData("\"\"", "string", false)]
    [InlineData("42", "integer", true)]
    [InlineData("42.5", "number", true)]
    [InlineData("1e400", "number", false)]
    [InlineData("true", "boolean", true)]
    [InlineData("false", "boolean", true)]
    [InlineData("\"true\"", "boolean", false)]
    [InlineData("42", "unknown", false)]
    public void OutputBindingsRequireBoundedTypedScalars(string value, string type, bool accepted) =>
        SavedAssessmentPlans.TrySelect(JsonSerializer.Deserialize<JsonElement>("{\"id\":" + value + "}"),
            new() { Pointer = "/id", Type = type }, out _).Should().Be(accepted);

    [Fact]
    public async Task CancelledParentBoundaryCannotBeEscapedByNewChildOrRetry()
    {
        using var caller = new CancellationTokenSource();
        using var parent = ValidationDispatchBoundary.Begin(caller.Token);
        var attempts = 0;
        await ValidationDispatchBoundary.Dispatch(() => { attempts++; return Task.CompletedTask; });
        caller.Cancel();
        using var child = ValidationDispatchBoundary.Begin(CancellationToken.None);
        for (var index = 0; index < 3; index++)
            await FluentActions.Awaiting(() => ValidationDispatchBoundary.Dispatch(() => { attempts++; return Task.CompletedTask; }))
                .Should().ThrowAsync<OperationCanceledException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task InFlightResponseMayCompleteAfterCancellationButCannotExtendDeadline()
    {
        var clock = new LoadClock();
        using var caller = new CancellationTokenSource();
        using var boundary = ValidationDispatchBoundary.Begin(caller.Token, clock.GetUtcNow().AddMilliseconds(100), clock);
        using var window = ValidationDispatchBoundary.CreateResponseWindow(caller.Token);
        caller.Cancel();
        window.Token.IsCancellationRequested.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(99));
        window.Token.IsCancellationRequested.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await FluentActions.Awaiting(() => Task.Delay(Timeout.InfiniteTimeSpan, window.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(1000, 2000)]
    [InlineData(2000, 1000)]
    public void NestedResponseWindowsUseTheEarlierDeadline(int parentMilliseconds, int childMilliseconds)
    {
        var clock = new LoadClock();
        using var caller = new CancellationTokenSource();
        using var parent = ValidationDispatchBoundary.Begin(caller.Token, clock.GetUtcNow().AddMilliseconds(parentMilliseconds), clock);
        using var child = ValidationDispatchBoundary.Begin(CancellationToken.None, clock.GetUtcNow().AddMilliseconds(childMilliseconds));
        using var window = ValidationDispatchBoundary.CreateResponseWindow(caller.Token);
        clock.Advance(TimeSpan.FromMilliseconds(700));
        caller.Cancel();
        clock.Advance(TimeSpan.FromMilliseconds(299));
        window.Token.IsCancellationRequested.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        window.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void ResponseGraceIsAtMostFiveHundredMillisecondsWithoutAnEarlierDeadline()
    {
        var clock = new LoadClock();
        using var caller = new CancellationTokenSource();
        using var boundary = ValidationDispatchBoundary.Begin(caller.Token, timeProvider: clock);
        using var window = ValidationDispatchBoundary.CreateResponseWindow(caller.Token);
        clock.Advance(TimeSpan.FromHours(2));
        window.Token.IsCancellationRequested.Should().BeFalse();
        caller.Cancel();
        clock.Advance(TimeSpan.FromMilliseconds(499));
        window.Token.IsCancellationRequested.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        window.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void ResponseDeadlineExpiresEvenWithoutCallerOrOperationCancellation()
    {
        var clock = new LoadClock();
        using var boundary = ValidationDispatchBoundary.Begin(CancellationToken.None, clock.GetUtcNow().AddSeconds(1), clock);
        using var window = ValidationDispatchBoundary.CreateResponseWindow(CancellationToken.None);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        window.Token.IsCancellationRequested.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        window.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void LocalTimeoutIsNotUserCancellationAndExpiredWindowsNeverGrantGrace()
    {
        var clock = new LoadClock();
        using var caller = new CancellationTokenSource();
        using var operation = new CancellationTokenSource();
        using var parent = ValidationDispatchBoundary.Begin(caller.Token, timeProvider: clock);
        using (ValidationDispatchBoundary.Begin(operation.Token))
        using (var window = ValidationDispatchBoundary.CreateResponseWindow(operation.Token))
        {
            operation.Cancel();
            window.Token.IsCancellationRequested.Should().BeTrue();
        }
        using var expired = ValidationDispatchBoundary.Begin(caller.Token, clock.GetUtcNow().AddSeconds(-1));
        using var expiredWindow = ValidationDispatchBoundary.CreateResponseWindow(caller.Token);
        expiredWindow.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task PersistenceStopRevokesBothChildAndParentWithoutCallerCancellation()
    {
        using var parent = ValidationDispatchBoundary.Begin(CancellationToken.None);
        using (ValidationDispatchBoundary.Begin(CancellationToken.None))
        {
            ValidationDispatchBoundary.Stop();
            await FluentActions.Awaiting(() => ValidationDispatchBoundary.Dispatch(() => Task.FromResult(1)))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        await FluentActions.Awaiting(() => ValidationDispatchBoundary.Dispatch(() => Task.CompletedTask))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task DisposedBoundaryCannotBeUsedByCapturedBackgroundWork()
    {
        using var parent = ValidationDispatchBoundary.Begin(CancellationToken.None);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task captured;
        using (ValidationDispatchBoundary.Begin(CancellationToken.None))
            captured = Task.Run(async () =>
            {
                await released.Task;
                await ValidationDispatchBoundary.Dispatch(() => Task.CompletedTask);
            });
        released.SetResult();
        await FluentActions.Awaiting(() => captured).Should().ThrowAsync<OperationCanceledException>();
        await ValidationDispatchBoundary.Dispatch(() => Task.CompletedTask);
    }

    [Fact]
    public void ResponseWindowDisposalReleasesTimerAndCancellationCallbacks()
    {
        var clock = new LoadClock();
        using var caller = new CancellationTokenSource();
        using var boundary = ValidationDispatchBoundary.Begin(caller.Token, clock.GetUtcNow().AddSeconds(1), clock);
        var window = ValidationDispatchBoundary.CreateResponseWindow(caller.Token);
        var callbacks = 0;
        using var registration = window.Token.Register(() => callbacks++);
        window.Dispose();
        FluentActions.Invoking(caller.Cancel).Should().NotThrow();
        clock.Advance(TimeSpan.FromSeconds(2));
        callbacks.Should().Be(0);
    }

    [Fact]
    public void ComparisonIdentityIgnoresPrivateJournalLocationButNotApprovedArguments()
    {
        var configuration = new McpValidatorConfiguration();
        configuration.Validation.Categories.ToolTesting.AssessmentPlan = new()
        {
            RecoveryJournalPath = "run-one.jsonl",
            Cases = [new() { Id = "read", ToolName = "get", Arguments = new() { ["id"] = "one" } }]
        };
        var first = ValidationComparisonIdentity.ComputeScopeDigest(configuration);
        configuration.Validation.Categories.ToolTesting.AssessmentPlan.RecoveryJournalPath = "run-two.jsonl";
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().Be(first);
        configuration.Validation.Categories.ToolTesting.AssessmentPlan.Cases[0].Arguments!["id"] = "two";
        ValidationComparisonIdentity.ComputeScopeDigest(configuration).Should().NotBe(first);
    }

    [Fact]
    public void DispatchScopePreservesLiteralAuthorityAndRejectsUnplannedCases()
    {
        var categories = new ValidationScenarios();
        categories.ToolTesting.AssessmentPlan = new()
        {
            RecoveryJournalPath = "private.jsonl",
            Cases = [new() { Id = "read", ToolName = "get", Arguments = new() { ["owner"] = "approved" } }]
        };
        using var scope = ValidationInvocationScope.BeginRun(categories);
        ValidationInvocationScope.BindCatalog("tools/call", ["get"], true).Should().BeTrue();
        FluentActions.Invoking(() => ValidationInvocationScope.BeginAssessmentCase("read", "get",
            JsonSerializer.SerializeToElement(new { owner = "different" }))).Should().Throw<Mcp.Benchmark.Core.Exceptions.OperationAdmissionException>();
        FluentActions.Invoking(() => ValidationInvocationScope.BeginAssessmentCase("unplanned", "get",
            JsonSerializer.SerializeToElement(new { owner = "approved" }))).Should().Throw<Mcp.Benchmark.Core.Exceptions.OperationAdmissionException>();
        using var selected = ValidationInvocationScope.BeginAssessmentCase("read", "get", JsonSerializer.SerializeToElement(new { owner = "approved" }));
        ValidationInvocationScope.EnsureAllowed("""{"method":"tools/call","params":{"name":"get","arguments":{"owner":"approved"}}}""");
    }

    [Fact]
    public async Task CancellationAndDispatchInitiationShareOneBoundary()
    {
        using var caller = new CancellationTokenSource();
        using var boundary = ValidationDispatchBoundary.Begin(caller.Token);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var attempts = 0;
        var dispatched = Task.Run(() => ValidationDispatchBoundary.Dispatch(() =>
        {
            Interlocked.Increment(ref attempts);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            return Task.CompletedTask;
        }));
        try
        {
            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            var cancellation = Task.Run(() => caller.Cancel());
            SpinWait.SpinUntil(() => caller.IsCancellationRequested, TimeSpan.FromSeconds(5)).Should().BeTrue();
            release.Set();
            await Task.WhenAll(dispatched, cancellation);
            await FluentActions.Awaiting(() => ValidationDispatchBoundary.Dispatch(() =>
                { Interlocked.Increment(ref attempts); return Task.CompletedTask; }))
                .Should().ThrowAsync<OperationCanceledException>();
            attempts.Should().Be(1);
        }
        finally { release.Set(); }
    }
}
