using System.Text.Json;
using Mcp.Benchmark.CLI.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.CLI.Utilities;

internal static class StructuredCommandOutput
{
    internal static void WriteStructuredResult(string commandName, int exitCode, object result) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(
            new CliResultEnvelope { CommandName = commandName, ExitCode = exitCode, Result = result },
            ArtifactJsonOptions.Create(writeIndented: false)));

    internal static void WriteStructuredError(string code, string category, string message, int exitCode, bool retryable) =>
        Console.Error.WriteLine(JsonSerializer.Serialize(
            new CliErrorEnvelope
            {
                Code = code,
                Category = category,
                Message = message,
                ExitCode = exitCode,
                Retryable = retryable
            },
            ArtifactJsonOptions.Create(writeIndented: false)));
}
