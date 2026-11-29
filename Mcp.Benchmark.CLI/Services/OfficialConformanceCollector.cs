using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Mcp.Benchmark.CLI.Abstractions;
using Mcp.Benchmark.CLI.Exceptions;
using Mcp.Benchmark.CLI.Models;
using Mcp.Benchmark.CLI.Utilities;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.CLI.Services;

public sealed class OfficialConformanceCollector : IOfficialConformanceCollector
{
    public async Task<ConformanceCollectionResult> CollectAsync(
        ConformanceCollectionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = await ReadTrustedBundleAsync(cancellationToken);
        var node = ResolveNodePath(Environment.GetEnvironmentVariable("MCPVAL_NODE_PATH"));
        var root = Path.GetFullPath(request.OutputDirectory);
        Directory.CreateDirectory(root);
        if (new DirectoryInfo(root).LinkTarget != null)
            throw new CliUsageException("Conformance output root cannot be a symbolic link.");
        var work = Path.Combine(root, $".conformance-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            foreach (var (relative, bytes) in files)
            {
                var path = Path.Combine(work, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, bytes, cancellationToken);
            }
            var configPath = Path.Combine(work, "adapter-config.json");
            var evidencePath = Path.Combine(work, "evidence.json");
            await AtomicFileWriter.WriteAllTextAsync(configPath,
                JsonSerializer.Serialize(request.Configuration, ConformanceCollectionAdmission.JsonOptions), work, cancellationToken);
            var start = CreateStartInfo(node, work, request.Configuration, configPath, evidencePath);
            var exit = await RunProcessAsync(start, cancellationToken);
            var json = await BoundedArtifactReader.ReadTextAsync(new FileInfo(evidencePath),
                request.Configuration.Limits["maxEvidenceBytes"], cancellationToken);
            return new(json, exit);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    internal static ProcessStartInfo CreateStartInfo(
        string node, string work, ConformanceCollectionConfig config, string configPath, string evidencePath)
    {
        var start = new ProcessStartInfo(node)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = work
        };
        start.ArgumentList.Add(Path.Combine(work, "scripts", "run-official-conformance.mjs"));
        start.ArgumentList.Add("--adapter-config");
        start.ArgumentList.Add(configPath);
        start.ArgumentList.Add("--output");
        start.ArgumentList.Add(evidencePath);
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        // Keep even runtime scratch/cache files inside this invocation's private workspace.
        start.Environment["HOME"] = work;
        start.Environment["TMPDIR"] = work;
        start.Environment["TMP"] = work;
        start.Environment["TEMP"] = work;
        if (config.Credential is { } credential)
        {
            if (ConformanceCollectionAdmission.IsRuntimeVariable(credential.EnvironmentVariable))
                throw new CliUsageException("Conformance credential reference cannot override runtime settings.");
            var token = Environment.GetEnvironmentVariable(credential.EnvironmentVariable);
            if (string.IsNullOrEmpty(token) || token.Length is < 8 or > 4096 ||
                !System.Text.RegularExpressions.Regex.IsMatch(token, "^[A-Za-z0-9._~+/-]+=*$",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                throw new CliUsageException("The declared conformance credential environment reference is unavailable or invalid.");
            start.Environment[credential.EnvironmentVariable] = token;
        }
        return start;
    }

    internal static string ResolveNodePath(string? explicitPath)
    {
        if (explicitPath != null)
        {
            if (!Path.IsPathFullyQualified(explicitPath) || !File.Exists(explicitPath))
                throw new CliUsageException("MCPVAL_NODE_PATH must identify an existing absolute Node executable; no fallback is permitted.");
            return explicitPath;
        }
        var fileName = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        throw new CliUsageException("External conformance collection requires optional Node 22.19+ or Node 24+ and npm. Install Node or set MCPVAL_NODE_PATH.");
    }

    internal static async Task<Dictionary<string, byte[]>> ReadTrustedBundleAsync(CancellationToken token)
    {
        var root = ConformanceCollectionAdmission.CompanionRoot;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        async Task<byte[]> Read(string relative)
        {
            var bytes = await ReadBundledAssetAsync(relative, token);
            files.Add(relative, bytes);
            return bytes;
        }
        const string manifestPath = "scripts/conformance-adapter/manifest.json";
        var manifestBytes = await Read(manifestPath);
        using var manifest = JsonDocument.Parse(manifestBytes);
        var identity = manifest.RootElement;
        var manifestHash = Digest(manifestBytes);
        var pin = OfficialConformanceContract.ExecutionAdapters.SingleOrDefault(item =>
            item.ManifestSha256 == manifestHash && item.Id == identity.GetProperty("id").GetString() &&
            item.Revision == identity.GetProperty("revision").GetString());
        if (pin == null)
            throw new CliUsageException("The bundled conformance adapter has no matching trusted revision. Collection is unavailable.");
        var hashes = new List<object>();
        foreach (var item in identity.GetProperty("codeFiles").EnumerateArray())
        {
            var relative = item.GetString()!;
            var full = Path.GetFullPath(Path.Combine(root, "scripts", "conformance-adapter", relative));
            var safeRelative = Path.GetRelativePath(root, full);
            if (safeRelative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(safeRelative))
                throw new CliUsageException("The conformance bundle contains an invalid code path.");
            hashes.Add(new { path = relative, sha256 = Digest(await Read(safeRelative)) });
        }
        var lockBytes = await Read("scripts/official-conformance-package-lock.json");
        if (Digest(JsonSerializer.SerializeToUtf8Bytes(hashes)) != pin.CodeSha256 ||
            Digest(lockBytes) != pin.DependencyLockSha256)
            throw new CliUsageException("The bundled conformance adapter does not match its trusted code and dependency digests.");
        using var package = JsonDocument.Parse(await Read("scripts/official-conformance-package.json"));
        using var dependencyLock = JsonDocument.Parse(lockBytes);
        var lockedRoot = dependencyLock.RootElement.GetProperty("packages").GetProperty("");
        var packageRoot = package.RootElement;
        if (packageRoot.EnumerateObject().Count() != 4 ||
            packageRoot.GetProperty("private").ValueKind != JsonValueKind.True ||
            packageRoot.GetProperty("name").GetString() != lockedRoot.GetProperty("name").GetString() ||
            packageRoot.GetProperty("version").GetString() != lockedRoot.GetProperty("version").GetString() ||
            Mcp.Benchmark.Core.Utilities.CanonicalJsonDigest.ComputeElement(packageRoot.GetProperty("dependencies")) !=
            Mcp.Benchmark.Core.Utilities.CanonicalJsonDigest.ComputeElement(lockedRoot.GetProperty("dependencies")))
            throw new CliUsageException("The companion package manifest does not match its trusted dependency lock.");
        var suppliedPin = await Read("Mcp.Benchmark.Core/Resources/official-conformance-pin.json");
        if (Digest(suppliedPin) != OfficialConformanceContract.PinDocumentSha256)
            throw new CliUsageException("The companion conformance pin does not match the embedded host pin.");
        return files;
    }

    internal static async Task<byte[]> ReadBundledAssetAsync(string relative, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var stream = typeof(OfficialConformanceCollector).Assembly.GetManifestResourceStream(
            "conformance/" + relative.Replace('\\', '/'));
        if (stream == null || stream.Length > OfficialConformanceContract.MaximumEvidenceBytes)
            throw new CliUsageException("The embedded conformance asset is missing or exceeds its byte limit.");
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    private static string Digest(byte[] bytes) => Mcp.Benchmark.Core.Utilities.CanonicalJsonDigest.ComputeBytes(bytes);

    internal static async Task<int> RunProcessAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = start };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start()) throw new CliUsageException("The conformance Node process could not be started.");
        }
        catch (Win32Exception)
        {
            throw new CliUsageException("The conformance Node executable could not be started. Check the optional runtime prerequisite.");
        }
        process.StandardInput.Close();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long outputBytes = 0;
        // Infrastructure's retained-output reader is internal and intentionally not used here:
        // child diagnostics may contain credentials, so this boundary never retains any bytes.
        async Task Drain(Stream stream)
        {
            var bytes = new byte[8192];
            while (true)
            {
                var count = await stream.ReadAsync(bytes, stop.Token);
                if (count == 0) break;
                if (Interlocked.Add(ref outputBytes, count) > 1024 * 1024)
                {
                    stop.Cancel();
                    throw new InvalidDataException("Conformance process output exceeded its bound.");
                }
            }
        }
        var stdout = Drain(process.StandardOutput.BaseStream);
        var stderr = Drain(process.StandardError.BaseStream);
        try
        {
            await process.WaitForExitAsync(stop.Token);
            await Task.WhenAll(stdout, stderr).WaitAsync(stop.Token);
            cancellationToken.ThrowIfCancellationRequested();
            return process.ExitCode;
        }
        finally
        {
            stop.Cancel();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanup.Token);
            }
            try { await Task.WhenAll(stdout, stderr); }
            catch (Exception exception) when (exception is OperationCanceledException or IOException) { }
        }
    }
}
