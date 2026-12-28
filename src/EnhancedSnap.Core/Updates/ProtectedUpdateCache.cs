using System.Security.AccessControl;
using System.Security.Principal;

namespace EnhancedSnap.Core.Updates;

/// <summary>
/// An explicit update from an elevated Settings process uses an administrator-only cache.
/// Never use a user-writable MSI or create an elevated background download. The security descriptor
/// is applied when the directory/file is created, not after it has been exposed.
/// </summary>
internal static class ProtectedUpdateCache
{
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);

    internal static DirectorySecurity DirectoryAcl()
    {
        var security = new DirectorySecurity();
        security.SetOwner(Admins);
        security.SetAccessRuleProtection(true, false);
        foreach (var identity in new[] { Admins, SystemAccount })
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    internal static FileSecurity FileAcl()
    {
        var security = new FileSecurity();
        security.SetOwner(Admins);
        security.SetAccessRuleProtection(true, false);
        foreach (var identity in new[] { Admins, SystemAccount })
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    internal static bool IsProtected(FileSystemSecurity security)
    {
        if (!security.AreAccessRulesProtected || !Admins.Equals(security.GetOwner(typeof(SecurityIdentifier))))
            return false;

        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        return rules.Length == 2 && new[] { Admins, SystemAccount }.All(identity =>
            rules.Any(r => identity.Equals(r.IdentityReference) && !r.IsInherited
                && r.AccessControlType == AccessControlType.Allow
                && (r.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl));
    }

    internal static string OpenDirectory()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root) ||
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The protected update cache is unavailable.");

        var directory = new DirectoryInfo(Path.Combine(root, "Enhanced Snap Update Cache"));
        directory.Create(DirectoryAcl());
        ValidateDirectory(directory);
        return directory.FullName;
    }

    private static void ValidateDirectory(DirectoryInfo directory)
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0 || !IsProtected(directory.GetAccessControl()))
            throw new UnauthorizedAccessException("The update cache permissions are unsafe.");
    }

    internal static FileStream CreateFile(string path)
    {
        ValidateDirectory(new DirectoryInfo(Path.GetDirectoryName(path)!));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            81920, FileOptions.Asynchronous, FileAcl());
    }

    internal static void ValidateFile(string path)
    {
        var file = new FileInfo(path);
        ValidateDirectory(file.Directory!);
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || !IsProtected(file.GetAccessControl()))
            throw new UnauthorizedAccessException("The installer file permissions are unsafe.");
    }
}
