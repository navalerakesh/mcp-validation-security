using FluentAssertions;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Infrastructure.Services;
using Mcp.Benchmark.Infrastructure.Authentication;
using Mcp.Benchmark.Infrastructure.Validators;
using Mcp.Benchmark.Tests.Unit.Services;
using Mcp.Compliance.Spec;
using Microsoft.Extensions.Logging;
using Moq;

namespace Mcp.Benchmark.Tests.Unit;

public partial class McpValidatorServiceUnitTests
{
    [Theory]
    [InlineData("uncertain")]
    [InlineData("cancelled")]
    [InlineData("concurrent")]
    public async Task PreparedJournal_ShouldRejectSecondEngineBeforeAnyTargetContact(string variant)
    {
        var directory = Path.GetFullPath(Path.Combine(".artifacts", "single-use-journal-" + Guid.NewGuid().ToString("N")));
        SavedAssessmentPlanTests.CreatePrivateDirectory(directory);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ValidationResult>? firstRun = null;
        IDisposable? prepared = null;
        using var cancellation = new CancellationTokenSource();
        try
        {
            var configuration = CreateFunctionalCategoryConfiguration();
            configuration.Server.Authentication = null;
            configuration.Server.ProtocolVersion = "2025-11-25";
            configuration.Execution = new() { Mode = ExecutionMode.Elevated, ConfirmElevatedRisk = true };
            configuration.TestExecution.EnableParallelExecution = false;
            var categories = configuration.Validation.Categories;
            categories.ProtocolCompliance.TestJsonRpcCompliance = false;
            categories.ResourceTesting.TestResourceDiscovery = false;
            categories.ResourceTesting.TestResourceReading = false;
            categories.ResourceTesting.TestSubscriptions = false;
            categories.PromptTesting.TestPromptDiscovery = false;
            categories.PromptTesting.TestPromptExecution = false;
            categories.SecurityTesting.TestInputValidation = false;
            categories.PerformanceTesting.TestResponseTimes = false;
            categories.PerformanceTesting.TestThroughput = false;
            categories.ToolTesting = SavedAssessmentPlanTests.OwnedConfiguration();
            var path = Path.Combine(directory, "run.jsonl");
            categories.ToolTesting.AssessmentPlan!.RecoveryJournalPath = path;

            var safety = new Mock<IContentSafetyAnalyzer>();
            safety.Setup(analyzer => analyzer.AnalyzeTool(It.IsAny<string>())).Returns([]);
            var tools = new ToolValidator(Mock.Of<ILogger<ToolValidator>>(), _httpClientMock.Object,
                new JsonSchemaValidator(), new EmbeddedSchemaRegistry(), Mock.Of<IAuthenticationService>(),
                safety.Object, new ToolAiReadinessAnalyzer());
            _toolValidatorMock.Setup(validator => validator.ValidateToolDiscoveryAsync(
                    It.IsAny<McpServerConfig>(), It.IsAny<ToolTestingConfig>(), It.IsAny<CancellationToken>()))
                .Returns((McpServerConfig server, ToolTestingConfig settings, CancellationToken token) =>
                    tools.ValidateToolDiscoveryAsync(server, settings, token));
            _httpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), "tools/list",
                    It.IsAny<object?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new JsonRpcResponse { IsSuccess = true, StatusCode = 200, RawJson = """
                    {"jsonrpc":"2.0","id":1,"result":{"tools":[
                      {"name":"write","description":"Owned write","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":false}},
                      {"name":"read","description":"Owned read","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true,"destructiveHint":false}}
                    ]}}
                    """ });
            var targetCalls = 0;
            _httpClientMock.Setup(client => client.CallAsync(It.IsAny<string>(), "tools/call",
                    It.IsAny<object?>(), It.IsAny<AuthenticationConfig?>(), It.IsAny<CancellationToken>()))
                .Returns((string _, string _, object? _, AuthenticationConfig? _, CancellationToken _) =>
                    ValidationDispatchBoundary.Dispatch(async () =>
                    {
                        ValidationDispatchBoundary.NotifyDispatch();
                        var call = Interlocked.Increment(ref targetCalls);
                        dispatched.TrySetResult();
                        if (variant == "concurrent" && call == 1) await released.Task;
                        if (variant == "cancelled") cancellation.Cancel();
                        // The owned target received a create, but completion cannot be established.
                        return new JsonRpcResponse { IsSuccess = true, StatusCode = 200, RawJson = """
                            {"jsonrpc":"2.0","id":"call","error":{"code":-32603,"message":"Owned post-write uncertainty"}}
                            """ };
                    }));

            prepared = SavedAssessmentJournalStorage.Prepare(categories.ToolTesting, configuration.Server);
            firstRun = _validatorService.ValidateServerAsync(configuration, cancellation.Token);
            if (await Task.WhenAny(firstRun, dispatched.Task).WaitAsync(TimeSpan.FromSeconds(10)) == firstRun)
            {
                var completed = await firstRun;
                dispatched.Task.IsCompleted.Should().BeTrue(string.Join("; ", completed.CriticalErrors) + completed.ToolValidation?.Message);
            }
            await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (variant != "concurrent") await firstRun.WaitAsync(TimeSpan.FromSeconds(10));
            var httpBefore = _httpClientMock.Invocations.Count;
            var bootstrapBefore = _sessionBuilderMock.Invocations.Count;
            var journalBefore = await ReadActiveAssessmentJournalAsync(path);
            var evidenceBefore = System.Text.Json.JsonSerializer.Serialize(SavedAssessmentJournal.Current!.Evidence);
            var repeat = () => _validatorService.ValidateServerAsync(configuration).WaitAsync(TimeSpan.FromSeconds(10));
            await repeat.Should().ThrowAsync<ArgumentException>();
            _httpClientMock.Invocations.Count.Should().Be(httpBefore);
            _sessionBuilderMock.Invocations.Count.Should().Be(bootstrapBefore);
            targetCalls.Should().Be(1);
            (await ReadActiveAssessmentJournalAsync(path)).Should().Equal(journalBefore);
            System.Text.Json.JsonSerializer.Serialize(SavedAssessmentJournal.Current.Evidence).Should().Be(evidenceBefore);
            released.TrySetResult();
            var result = await firstRun.WaitAsync(TimeSpan.FromSeconds(10));
            var create = result.ToolValidation!.AssessmentCases!.Single(item => item.CaseId == "create");
            create.Effect.Should().Be("uncertain");
            create.OutstandingCleanup.Should().BeTrue();
            if (variant == "cancelled") result.Run.TerminationOutcome.Should().Be(ValidationOutcome.Cancelled);
        }
        finally
        {
            try
            {
                released.TrySetResult();
                cancellation.Cancel();
                if (firstRun != null) await firstRun.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                prepared?.Dispose();
                Directory.Delete(directory, recursive: true);
            }
        }

    }

    private static async Task<byte[]> ReadActiveAssessmentJournalAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
