using Mcp.Benchmark.CLI.Models;

namespace Mcp.Benchmark.CLI.Abstractions;

public interface IOfficialConformanceCollector
{
    Task<ConformanceCollectionResult> CollectAsync(
        ConformanceCollectionRequest request, CancellationToken cancellationToken);
}
