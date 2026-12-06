using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Services;

namespace Mcp.Benchmark.Tests.Unit.Services;

public sealed class SavedAssessmentPlanTests
{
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
        var guard = Mcp.Benchmark.Infrastructure.Http.McpAuthenticationHelper.CreateAssessmentBindingGuard(server);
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
            var guard = Mcp.Benchmark.Infrastructure.Http.McpAuthenticationHelper.CreateAssessmentBindingGuard(server);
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
    [InlineData("https://example.test/approved/items/17", true)]
    [InlineData("https://example.test/approved/items/9223372036854775807", true)]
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
    public void UrlExtractionUsesOnlyAnExplicitGuardedCanonicalInteger(string url, bool accepted)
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
            selected.GetInt64().Should().Be(url.EndsWith("/17", StringComparison.Ordinal) ? 17 : long.MaxValue);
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
        using var caller = new CancellationTokenSource();
        using var boundary = ValidationDispatchBoundary.Begin(caller.Token, DateTimeOffset.UtcNow.AddMilliseconds(100));
        using var window = ValidationDispatchBoundary.CreateResponseWindow(caller.Token);
        caller.Cancel();
        window.Token.IsCancellationRequested.Should().BeFalse();
        await FluentActions.Awaiting(() => Task.Delay(TimeSpan.FromSeconds(2), window.Token))
            .Should().ThrowAsync<OperationCanceledException>();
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
