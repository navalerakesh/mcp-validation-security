namespace Mcp.Benchmark.CLI.Utilities;

internal static class ValidationShutdownPolicy
{
    internal static readonly TimeSpan ArtifactPersistenceTimeout = TimeSpan.FromSeconds(30);

    // Include bounded response drain and terminal processing before artifact publication.
    internal static readonly TimeSpan ProcessTerminationTimeout = ArtifactPersistenceTimeout + TimeSpan.FromSeconds(5);
}
