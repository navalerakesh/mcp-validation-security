using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Mcp.Benchmark.Infrastructure.Services;

namespace Mcp.Benchmark.Tests.Integration;

public sealed partial class WindowsSupervisorNativeTests
{
    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void AssessmentJournal_AtomicallyProtectsPersistsAndReopensWithoutReplay()
    {
        using var workspace = new JournalWorkspace();
        var path = Path.Combine(workspace.Private.FullName, "run.jsonl");
        using (var stream = SavedAssessmentJournalStorage.Create(path))
        {
            SavedAssessmentJournalStorage.VerifyWindowsSecurity(stream.GetAccessControl());
            stream.Write("private-recovery\n"u8);
            stream.Flush(flushToDisk: true);
            using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            SavedAssessmentJournalStorage.VerifyWindowsSecurity(reader.GetAccessControl());
            Assert.Throws<IOException>(() => File.Delete(path));
            Assert.Throws<IOException>(() => File.OpenWrite(path));
        }
        using (var reopened = File.OpenRead(path))
            SavedAssessmentJournalStorage.VerifyWindowsSecurity(reopened.GetAccessControl());
        var original = File.ReadAllBytes(path);
        Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.Create(path));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void AssessmentJournal_RejectsSharedInheritedInaccessibleAndForeignOwnerProtection()
    {
        using var workspace = new JournalWorkspace();
        var path = Path.Combine(workspace.Private.FullName, "run.jsonl");
        var original = workspace.Private.GetAccessControl();
        try
        {
            var shared = workspace.Private.GetAccessControl();
            shared.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            workspace.Private.SetAccessControl(shared);
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.Create(path));
            Assert.False(File.Exists(path));

            workspace.Private.SetAccessControl(original);
            var inherited = workspace.Private.GetAccessControl();
            inherited.SetAccessRuleProtection(false, false);
            workspace.Private.SetAccessControl(inherited);
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.Create(path));
            Assert.False(File.Exists(path));

            workspace.Private.SetAccessControl(original);
            var inaccessible = workspace.Private.GetAccessControl();
            using var identity = WindowsIdentity.GetCurrent();
            inaccessible.AddAccessRule(new FileSystemAccessRule(identity.User!,
                FileSystemRights.WriteData, AccessControlType.Deny));
            workspace.Private.SetAccessControl(inaccessible);
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.Create(path));
            Assert.False(File.Exists(path));

            // Changing owner on disk would require privileges unavailable to an ordinary runner.
            // Exercise owner admission against a descriptor read from the native directory.
            workspace.Private.SetAccessControl(original);
            var foreignOwner = workspace.Private.GetAccessControl();
            foreignOwner.SetOwner(new SecurityIdentifier(WellKnownSidType.WorldSid, null));
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.VerifyWindowsSecurity(foreignOwner));

            var callback = new RawSecurityDescriptor(original.GetSecurityDescriptorBinaryForm(), 0);
            callback.DiscretionaryAcl!.InsertAce(callback.DiscretionaryAcl.Count, new CommonAce(
                AceFlags.None, AceQualifier.AccessAllowed, (int)FileSystemRights.ReadData,
                identity.User!, isCallback: true, opaque: []));
            var bytes = new byte[callback.BinaryLength];
            callback.GetBinaryForm(bytes, 0);
            var unsupported = new DirectorySecurity();
            unsupported.SetSecurityDescriptorBinaryForm(bytes);
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.VerifyWindowsSecurity(unsupported));
        }
        finally { workspace.Private.SetAccessControl(original); }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void AssessmentJournal_RejectsPrivateAndPublicJunctionAncestors()
    {
        using var workspace = new JournalWorkspace();
        var alias = Path.Combine(workspace.Root, "alias");
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", alias, workspace.Private.FullName })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(0, process.ExitCode);
        try
        {
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.ValidateLocation(Path.Combine(alias, "run.jsonl")));
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.ValidateLocation(
                Path.Combine(workspace.Private.FullName, "run.jsonl"), Path.Combine(alias, "reports")));
        }
        finally { Directory.Delete(alias); }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void AssessmentJournal_RejectsNetworkDeviceStreamAndNormalizationAliases()
    {
        using var workspace = new JournalWorkspace();
        foreach (var path in new[]
        {
            @"\\invalid.example\share\run.jsonl", @"\\?\C:\run.jsonl", @"\\.\C:\run.jsonl",
            Path.Combine(workspace.Private.FullName, "run.jsonl:stream"),
            Path.Combine(workspace.Private.FullName, "run.jsonl."),
            Path.Combine(workspace.Private.FullName, "run.jsonl "),
            Path.Combine(workspace.Private.FullName + ".", "run.jsonl"),
            Path.Combine(workspace.Private.FullName, "NUL.jsonl"),
            Path.Combine(workspace.Root, "missing", "run.jsonl")
        })
            Assert.True(Record.Exception(() => SavedAssessmentJournalStorage.ValidateLocation(path)) is ArgumentException,
                $"Expected rejection of journal path alias: {path}");
        foreach (var output in new[] { "reports.", "reports " })
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.ValidateLocation(
                Path.Combine(workspace.Private.FullName, "run.jsonl"), Path.Combine(workspace.Root, output)));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void AssessmentJournal_RejectsSubstDriveAliasesForPrivateAndPublicPaths()
    {
        using var workspace = new JournalWorkspace();
        var occupied = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        var letter = Enumerable.Range('D', 'Z' - 'D' + 1).Reverse().Select(value => (char)value)
            .First(value => !occupied.Contains(value)) + ":";
        RunSubst(letter, workspace.Private.FullName);
        try
        {
            var root = letter + @"\";
            Assert.Equal(DriveType.Fixed, new DriveInfo(root).DriveType);
            Assert.Equal("NTFS", new DriveInfo(root).DriveFormat, ignoreCase: true);
            Assert.Equal((FileAttributes)0, File.GetAttributes(root) & FileAttributes.ReparsePoint);
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.ValidateLocation(
                root + "run.jsonl", workspace.Private.FullName));
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.ValidateLocation(
                Path.Combine(workspace.Private.FullName, "run.jsonl"), root));
            Assert.Throws<ArgumentException>(() => SavedAssessmentJournalStorage.Create(root + "run.jsonl"));
            Assert.False(File.Exists(Path.Combine(workspace.Private.FullName, "run.jsonl")));
        }
        finally { RunSubst(letter, "/D"); }
    }

    private static void RunSubst(string drive, string target)
    {
        var start = new ProcessStartInfo("subst.exe")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(drive);
        start.ArgumentList.Add(target);
        using var process = Process.Start(start)!;
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(0, process.ExitCode);
    }

    [SupportedOSPlatform("windows")]
    private sealed class JournalWorkspace : IDisposable
    {
        public string Root { get; } = Path.GetFullPath(Path.Combine(".artifacts", "native-journal-" + Guid.NewGuid().ToString("N")));
        public DirectoryInfo Private { get; }
        public JournalWorkspace()
        {
            Directory.CreateDirectory(Root);
            Private = new DirectoryInfo(Path.Combine(Root, "private"));
            using var identity = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetOwner(identity.User!);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Private.Create(security);
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
