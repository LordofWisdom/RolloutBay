using System.Security.AccessControl;
using System.Security.Principal;

namespace RolloutBay.Infrastructure.Security;

/// <summary>
/// Working folders of elevated processes, and the check whether a program may be run with administrator rights.
/// </summary>
public static class ProtectedFolders
{
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string CreatorOwnerSid = "S-1-3-0";
    private const string OwnerRightsSid = "S-1-3-4";

    // Some access rules store the generic rights instead of the specific ones.
    private const FileSystemRights GenericWriteOrAll = (FileSystemRights)0x50000000;

    private const FileSystemRights ReplaceRights =
        FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | GenericWriteOrAll;

    private const FileSystemRights FileRights = ReplaceRights | FileSystemRights.WriteData | FileSystemRights.AppendData;

    private const FileSystemRights FolderRights = ReplaceRights | FileSystemRights.DeleteSubdirectoriesAndFiles;

    /// <summary>
    /// Under Program Files, where standard users cannot create folders. They can do so in ProgramData, which would let them
    /// recreate a deleted staging folder whose path Windows Installer still remembers as the source of a package.
    /// </summary>
    public static string Root { get; } = Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles),
        "RolloutBay Worker");

    /// <summary>Creates a new admin-only folder for the staged installers of one session.</summary>
    public static string CreateStaging()
    {
        EnsureFolder(Root);
        return EnsureFolder(Path.Combine(Root, StagingManager.CreateElevatedDirectoryName()));
    }

    /// <summary>
    /// The TEMP folder of elevated installers. The user's own TEMP is open to every program of the user, and
    /// C:\Windows\Temp is open to every local account, while WinGet uses predictable folder names inside TEMP.
    /// </summary>
    public static string EnsureTemp()
    {
        EnsureFolder(Root);
        return EnsureFolder(Path.Combine(Root, "Temp"));
    }

    /// <summary>
    /// Installers leave files in the TEMP folder above, and a worker that was stopped leaves its staging folder. Nobody else
    /// would remove them. Links are removed themselves, never what they point to.
    /// </summary>
    public static void DeleteLeftovers(string root, DateTimeOffset olderThan)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var folder = new DirectoryInfo(root);
        if (!folder.Exists || IsOpenFolder(folder))
        {
            return;
        }

        var temp = new DirectoryInfo(Path.Combine(root, "Temp"));
        var leftovers = folder.EnumerateDirectories(StagingManager.ElevatedDirectoryPrefix + "*")
            .Concat(temp.Exists && !IsOpenFolder(temp) ? temp.EnumerateFileSystemInfos() : [])
            .ToList();
        foreach (var entry in leftovers)
        {
            try
            {
                if (IsOlder(entry, olderThan.UtcDateTime)) DeleteEntry(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use; the next run tries again.
            }
        }
    }

    /// <summary>A folder is as new as the newest entry in it: an installer may just have unpacked something there.</summary>
    private static bool IsOlder(FileSystemInfo entry, DateTime limit) =>
        entry.LastWriteTimeUtc < limit
        && entry.CreationTimeUtc < limit
        && (entry is not DirectoryInfo folder
            || (folder.Attributes & FileAttributes.ReparsePoint) != 0
            || folder.EnumerateFileSystemInfos().All(child => IsOlder(child, limit)));

    private static void DeleteEntry(FileSystemInfo entry)
    {
        if (entry is DirectoryInfo directory && (directory.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            // In a folder that others can change, a link could appear between looking and deleting. It stays.
            if (IsOpenFolder(directory)) return;
            foreach (var child in directory.EnumerateFileSystemInfos().ToList())
            {
                DeleteEntry(child);
            }
        }
        else if ((entry.Attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
        {
            entry.Attributes &= ~FileAttributes.ReadOnly;
        }

        entry.Delete();
    }

    private static bool IsOpenFolder(DirectoryInfo folder) =>
        IsOpen(folder.GetAccessControl(), folder.Attributes, FolderRights | FileSystemRights.CreateFiles);

    /// <summary>A folder that only administrators can change but everybody can read.</summary>
    public static string EnsureReadable(string path)
    {
        EnsureFolder(Root);
        var security = StagingManager.CreateAdminOnlySecurity();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return EnsureFolder(path, security);
    }

    /// <summary>
    /// True when an account other than the administrators could replace the file, or add a DLL next to it.
    /// A missing or unreadable path counts as replaceable.
    /// </summary>
    public static bool CanBeReplacedByStandardUsers(string filePath)
    {
        try
        {
            var file = new FileInfo(Path.GetFullPath(filePath));
            if (IsOpen(file.GetAccessControl(), file.Attributes, FileRights))
            {
                return true;
            }

            var rights = FolderRights | FileSystemRights.CreateFiles;
            for (var folder = file.Directory; folder?.Parent is not null; folder = folder.Parent)
            {
                if (IsOpen(folder.GetAccessControl(), folder.Attributes, rights))
                {
                    return true;
                }

                // Creating new entries higher up does not affect the existing folder below.
                rights = FolderRights;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static string EnsureFolder(string path, DirectorySecurity? security = null)
    {
        // The access rules and the owner are applied in the same call that creates the folder.
        new DirectoryInfo(path).Create(security ?? StagingManager.CreateAdminOnlySecurity());
        var folder = new DirectoryInfo(path);
        if (IsOpen(folder.GetAccessControl(), folder.Attributes, FolderRights | FileSystemRights.CreateFiles))
        {
            throw new PathSecurityException($"The protected folder can be changed by standard users: '{path}'.");
        }

        return path;
    }

    private static bool IsOpen(FileSystemSecurity security, FileAttributes attributes, FileSystemRights rights)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0
            || security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner
            || !IsAdministrative(owner))
        {
            return true;
        }

        return security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow
                && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0
                && (rule.FileSystemRights & rights) != 0
                && !IsAdministrative((SecurityIdentifier)rule.IdentityReference));
    }

    private static bool IsAdministrative(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
        || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
        || sid.Value is TrustedInstallerSid or CreatorOwnerSid or OwnerRightsSid;
}
