using System.Text.Json;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;
using Mcp.Benchmark.Core.Utilities;

namespace Mcp.Benchmark.Infrastructure.Services;

/// <summary>Private write-ahead recovery material; deliberately separate from report/session artifact stores.</summary>
internal sealed class SavedAssessmentJournal : IDisposable
{
    private static readonly AsyncLocal<SavedAssessmentJournal?> CurrentSlot = new();
    private readonly SavedAssessmentJournal? _parent;
    private readonly Stream _stream;
    private readonly Action _flush;
    private readonly object _sync = new();
    private readonly string _targetDigest;
    private readonly string _planDigest;
    private readonly string? _path;
    private bool _engineClaimed;
    private bool _disposed;
    private long _bytes;
    public static SavedAssessmentJournal? Current => CurrentSlot.Value;
    public string RunOwner { get; } = Guid.NewGuid().ToString("N");
    public List<AssessmentCaseEvidence> Evidence { get; }
    public bool PersistenceFailed { get; private set; }

    private SavedAssessmentJournal(string path, string targetDigest, IReadOnlyList<CapturedAssessmentCase> cases)
        : this(SavedAssessmentJournalStorage.Create(path), targetDigest, cases) { _path = Path.GetFullPath(path); }

    internal SavedAssessmentJournal(Stream storage, string targetDigest, IReadOnlyList<CapturedAssessmentCase> cases)
    {
        _stream = storage;
        _targetDigest = targetDigest;
        _planDigest = CanonicalJsonDigest.ComputeObject(cases);
        _flush = storage is FileStream file ? () => file.Flush(flushToDisk: true) : storage.Flush;
        Evidence = cases.Select(item => new AssessmentCaseEvidence { CaseId = item.Id, Scope = SavedAssessmentPlans.Scope(item.Id) }).ToList();
        try
        {
            Append(new
            {
                kind = "plan", revision = SavedAssessmentPlans.Revision, runOwner = RunOwner,
                targetIdentitySha256 = targetDigest, planSha256 = _planDigest,
                recovery = "Separate approval and original target configuration required. Verify identity and state before any cleanup mutation, especially uncertain writes. No automatic replay.",
                cases = cases.Select(item => new { item.Id, item.ToolName, item.Operation, item.OwnedBy,
                    item.DependsOn, item.Bindings, item.RunOwnerArgument, item.ResultSource, item.VerifyRunOwnerPointer,
                    item.OwnedIdentity, item.IdentityArgument })
            });
        }
        catch { _stream.Dispose(); throw; }
        _parent = CurrentSlot.Value;
        CurrentSlot.Value = this;
    }

    public static SavedAssessmentJournal? Begin(ToolTestingConfig configuration, McpServerConfig server, bool reusePrepared = false)
    {
        if (configuration.AssessmentPlan is not { } plan)
        {
            if (reusePrepared && Current != null) throw new ArgumentException("Prepared recovery storage does not match this run.");
            return null;
        }
        var cases = SavedAssessmentPlans.Capture(configuration);
        var targetDigest = ValidationTargetIdentity.ComputeDigest(server);
        if (reusePrepared && Current is { } prepared)
        {
            if (prepared.PersistenceFailed || prepared._targetDigest != targetDigest ||
                prepared._planDigest != CanonicalJsonDigest.ComputeObject(cases) ||
                !string.Equals(prepared._path, Path.GetFullPath(plan.RecoveryJournalPath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("Prepared recovery storage does not match this run.");
            prepared.ClaimEngineRun();
            return null;
        }
        var journal = new SavedAssessmentJournal(plan.RecoveryJournalPath, targetDigest, cases);
        if (reusePrepared) journal.ClaimEngineRun();
        return journal;
    }

    private void ClaimEngineRun()
    {
        lock (_sync)
        {
            if (_engineClaimed || _disposed || PersistenceFailed)
                throw new ArgumentException("Prepared recovery storage admits exactly one engine run; repeated or concurrent runs require a new journal.");
            _engineClaimed = true;
        }
    }

    public void Append(object record)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
        lock (_sync)
        {
            if (PersistenceFailed) throw new IOException("Private recovery journal is permanently unavailable; further dispatch is blocked.");
            try
            {
                if (bytes.Length > 512 * 1024 || _bytes + bytes.Length > 4 * 1024 * 1024)
                    throw new IOException("Private assessment journal exceeded its bounded capacity; further dispatch is blocked.");
                _stream.Write(bytes);
                _stream.WriteByte((byte)'\n');
                _flush();
                _bytes += bytes.Length + 1;
            }
            catch (IOException)
            {
                PersistenceFailed = true;
                ValidationDispatchBoundary.Stop();
                throw;
            }
        }
    }

    public void RecordCancellation()
    {
        try { Append(new { kind = "cancelled", newDispatchPermitted = false }); }
        catch (IOException) { PersistenceFailed = true; }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            try { _disposed = true; _stream.Dispose(); }
            catch (IOException) when (PersistenceFailed) { }
            finally { CurrentSlot.Value = _parent; }
        }
    }
}
