using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.Infrastructure.Services;

/// <summary>Filesystem admission and atomic private creation, shared by hosts and the journal.</summary>
public static class SavedAssessmentJournalStorage
{
    /// <summary>Admits and opens recovery storage before a host starts any target session.</summary>
    public static IDisposable? Prepare(ToolTestingConfig configuration, McpServerConfig server) =>
        SavedAssessmentJournal.Begin(configuration, server);

    public static string ValidateLocation(string path, string? publicOutputDirectory = null)
    {
        try
        {
            if (OperatingSystem.IsWindows()) RejectWindowsNormalizationAliases(path);
            path = Path.GetFullPath(path);
            var comparisonPath = OperatingSystem.IsWindows() ? ValidateWindowsStorage(path) : path;
            if (File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget != null)
                throw new ArgumentException("Recovery journal must be a new file; existing journals are never replayed or overwritten.");
            if (publicOutputDirectory != null)
            {
                if (OperatingSystem.IsWindows()) RejectWindowsNormalizationAliases(publicOutputDirectory);
                var output = Path.GetFullPath(publicOutputDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var comparisonOutput = OperatingSystem.IsWindows() ? ValidateWindowsStorage(output) : output;
                RejectSymbolicAncestors(new DirectoryInfo(output));
                if (comparisonPath.StartsWith(comparisonOutput, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Private recovery journal must be outside shareable report output.");
            }
            var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
            RejectSymbolicAncestors(directory);
            if (!directory.Exists) throw Unavailable();
            if (OperatingSystem.IsWindows())
                VerifyWindowsSecurity(directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
            else if (File.GetUnixFileMode(directory.FullName) !=
                     (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
                throw Unavailable();
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                         System.Security.SecurityException or NotSupportedException)
        {
            // Do not expose private paths or provider-specific error text.
            throw Unavailable();
        }
    }

    internal static FileStream Create(string path)
    {
        path = ValidateLocation(path);
        FileStream? stream = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                var owner = identity.User ?? throw Unavailable();
                var security = new FileSecurity();
                security.SetOwner(owner);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
                // The writer does not need DELETE, ownership changes or ACL mutation rights.
                stream = new FileInfo(path).Create(FileMode.CreateNew,
                    FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize,
                    FileShare.Read, 4096, FileOptions.WriteThrough, security);
                VerifyWindowsSecurity(stream.GetAccessControl());
                // Verify persisted protection via an independently reopened read handle before any private data is written.
                using var reopened = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                VerifyWindowsSecurity(reopened.GetAccessControl());
                RejectSymbolicAncestors(new DirectoryInfo(Path.GetDirectoryName(path)!));
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw Unavailable();
            }
            else
            {
                stream = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read,
                    Options = FileOptions.WriteThrough, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            }
            return stream;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                         System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            stream?.Dispose();
            // An empty file from a failed admission is retained, never repaired, reused or silently deleted.
            throw Unavailable();
        }
    }

    [SupportedOSPlatform("windows")]
    private static string ValidateWindowsStorage(string path)
    {
        // Reject UNC/device namespaces and alternate data streams after lexical alias admission.
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':'))
            throw Unavailable();
        var deviceBuffer = new char[32768];
        if (QueryDosDeviceW(path[..2], deviceBuffer, (uint)deviceBuffer.Length) == 0) throw Unavailable();
        var terminator = Array.IndexOf(deviceBuffer, '\0');
        if (terminator <= 0) throw Unavailable();
        var device = new string(deviceBuffer, 0, terminator);
        const string volumePrefix = @"\Device\HarddiskVolume";
        // SUBST and network mappings are DOS-device aliases, not direct local-volume roots.
        if (!device.StartsWith(volumePrefix, StringComparison.Ordinal) || device.Length == volumePrefix.Length ||
            device[volumePrefix.Length..].Any(character => !char.IsAsciiDigit(character)))
            throw Unavailable();
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed ||
            !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw Unavailable();
        // Different real drive letters may still name the same volume.
        return device + path[2..];
    }

    internal static void RejectWindowsNormalizationAliases(string path)
    {
        // GetFullPath can erase trailing dots/spaces before storage checks can see them.
        if (path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Any(part =>
                part is not ("." or "..") &&
                (part.EndsWith('.') || part.EndsWith(' ') || part.Contains('~') ||
                 IsDeviceName(part.Split('.')[0]))))
            throw Unavailable();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static extern uint QueryDosDeviceW(string deviceName, [Out] char[] targetPath, uint maximumCharacters);

    private static bool IsDeviceName(string name) =>
        name.Equals("CON", StringComparison.OrdinalIgnoreCase) || name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("AUX", StringComparison.OrdinalIgnoreCase) || name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
        name.Length == 4 && (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
        (name[3] is >= '0' and <= '9' or '¹' or '²' or '³');

    [SupportedOSPlatform("windows")]
    internal static void VerifyWindowsSecurity(FileSystemSecurity security)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw Unavailable();
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.Owner == null || !owner.Equals(descriptor.Owner) ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0 ||
            descriptor.DiscretionaryAcl == null)
            throw Unavailable();
        var rights = (FileSystemRights)0;
        foreach (GenericAce entry in descriptor.DiscretionaryAcl)
        {
            // Enumerate raw ACEs: high-level access-rule projections can omit unsupported/callback entries.
            if (entry is not CommonAce { IsCallback: false, AceQualifier: AceQualifier.AccessAllowed } rule ||
                (rule.AceFlags & AceFlags.Inherited) != 0 || !owner.Equals(rule.SecurityIdentifier))
                throw Unavailable();
            if ((rule.AceFlags & AceFlags.InheritOnly) == 0) rights |= (FileSystemRights)rule.AccessMask;
        }
        if ((rights & FileSystemRights.FullControl) != FileSystemRights.FullControl) throw Unavailable();
    }

    private static void RejectSymbolicAncestors(DirectoryInfo directory)
    {
        for (var ancestor = directory; ancestor != null; ancestor = ancestor.Parent)
        {
            if (ancestor.LinkTarget != null ||
                ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Private recovery and public output paths must not traverse symbolic links or reparse points.");
        }
    }

    private static ArgumentException Unavailable() => new(
        "Recovery journal requires an accessible private directory outside report output: Unix mode 0700, " +
        "or local Windows NTFS with the current user as owner and a protected current-user-only full-control ACL.");
}
