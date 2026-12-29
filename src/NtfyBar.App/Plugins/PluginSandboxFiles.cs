using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NtfyBar.App;

internal static class PluginSandboxFiles
{
    private static readonly SecurityIdentifier Packages = new("S-1-15-2-1"); // ALL APPLICATION PACKAGES
    private const FileSystemRights Run = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;
    private const InheritanceFlags Descendants = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
    private const uint ShareAll = 7, OpenExisting = 3, BackupSemantics = 0x02000000;
    private static readonly object Gate = new();
    private static readonly Guid Downloads = new("374DE290-123F-4565-9164-39C4925E467B");

    internal static void Prepare(string executable, string settingsDirectory, string downloadDirectory)
    {
        lock (Gate)
        {
            var program = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(executable))!);
            // Compare final paths so redirects and DOS short names cannot hide a shared folder.
            var programPath = FinalPath(program.FullName);
            var profile = FinalPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            RequireSeparateProgramFolder(programPath, profile, KnownDownloads(),
                UserFolder(Environment.SpecialFolder.DesktopDirectory), UserFolder(Environment.SpecialFolder.MyDocuments));
            // An ACL change must never follow a redirected program path into user data.
            // Its parents may be redirected: a user folder on another drive is ordinary.
            if (program.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The plugin sandbox needs a program folder without redirects.");
            var settings = FinalPath(settingsDirectory);
            var config = FinalPath(Path.Combine(settingsDirectory, "config.json"));
            var downloads = FinalPath(downloadDirectory);
            if (Within(profile, programPath))
                throw new IOException("The plugin sandbox needs a separate program folder.");
            foreach (var path in new[] { settings, config, downloads })
                if (Within(path, programPath) || Within(programPath, path))
                    throw new IOException("The plugin sandbox needs separate program and data folders.");

            RequirePrivate(new DirectoryInfo(profile), "user profile");
            RequirePrivate(new DirectoryInfo(settings), "settings folder");
            RequirePrivate(new FileInfo(config), "settings file");
            RequirePrivate(new DirectoryInfo(downloads), "download folder");

            var acl = program.GetAccessControl(AccessControlSections.Access);
            var hasRule = false;
            foreach (var ace in PackageRules(acl))
            {
                if ((ace.AccessMask & ~(int)Run) != 0)
                    throw new IOException("The plugin sandbox found broader AppContainer access on the program folder than read and execute.");
                hasRule |= (ace.AccessMask & (int)Run) == (int)Run && ace.AceFlags ==
                    (AceFlags.ObjectInherit | AceFlags.ContainerInherit | (ace.IsInherited ? AceFlags.Inherited : 0));
            }
            if (hasRule) return;
            acl.AddAccessRule(new FileSystemAccessRule(Packages, Run, Descendants, PropagationFlags.None, AccessControlType.Allow));
            program.SetAccessControl(acl);
        }
    }

    internal static void RequireSeparateProgramFolder(string programPath, params string?[] userFolders)
    {
        if (userFolders.Any(path => path is not null && string.Equals(
                Path.TrimEndingDirectorySeparator(programPath), Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The plugin sandbox needs its own program folder. Install NtfyBar with its setup.");
    }

    private static string? UserFolder(Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        return path.Length == 0 ? null : FinalPath(path);
    }

    private static string KnownDownloads()
    {
        const uint dontVerify = 0x4000;
        var result = SHGetKnownFolderPath(Downloads, dontVerify, IntPtr.Zero, out var path);
        try
        {
            Marshal.ThrowExceptionForHR(result);
            return FinalPath(Marshal.PtrToStringUni(path)!);
        }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    private static string FinalPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        using var handle = CreateFileW(full, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            // Settings and downloads can be absent on first launch. Resolve their existing ancestor.
            if (error is 2 or 3 && Path.GetDirectoryName(full) is { } parent)
                return Path.Combine(FinalPath(parent), Path.GetFileName(full));
            throw new Win32Exception(error, $"Couldn't verify a plugin sandbox path (Windows error {error}).");
        }

        var buffer = new StringBuilder(260);
        while (true)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0)
            {
                var error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error, $"GetFinalPathNameByHandleW failed (Windows error {error}).");
            }
            if (length < buffer.Capacity) return buffer.ToString();
            buffer.EnsureCapacity(checked((int)length + 1));
        }
    }

    private static bool Within(string path, string directory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    private static void RequirePrivate(FileSystemInfo path, string description)
    {
        try
        {
            var acl = path is DirectoryInfo directory
                ? (FileSystemSecurity)directory.GetAccessControl(AccessControlSections.Access)
                : ((FileInfo)path).GetAccessControl(AccessControlSections.Access);
            if (PackageRules(acl).Any())
                throw new IOException($"The plugin sandbox found AppContainer access on the {description}.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static IEnumerable<QualifiedAce> PackageRules(FileSystemSecurity acl)
    {
        var dacl = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl
            ?? throw new IOException("The plugin sandbox found a file or folder without a discretionary ACL.");
        return dacl.OfType<QualifiedAce>()
            .Where(ace => ace.AceQualifier == AceQualifier.AccessAllowed && ace.SecurityIdentifier == Packages);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr attributes,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);
}
