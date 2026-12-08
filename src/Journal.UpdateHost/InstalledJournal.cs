using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Journal.Update;

internal sealed class InstalledJournal(string directory)
{
    internal const string RunningMutex = @"Local\DocumentJournal.Running";
    internal const string SetupMutex = @"Local\DocumentJournal.Setup";
    internal const string ClientName = "Journal.Client.exe";
    internal const string HostName = "Journal.UpdateHost.exe";
    internal const string CleanExitName = "clean-exit";
    private const string RegistryPath = @"Software\DocumentJournal";
    private const int MoveWriteThrough = 8;
    private static readonly SecurityIdentifier TrustedInstaller =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existing, string destination, int flags);
    internal string DirectoryPath => directory;
    internal string Client => Path.Combine(directory, ClientName);
    internal string Pending => Path.Combine(directory, ".update-pending");
    internal Version Version => UpdatePackage.ReadVersion(FileVersionInfo.GetVersionInfo(Client).ProductVersion?.Split('+')[0]);

    internal static InstalledJournal? Find()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var key = root.OpenSubKey(RegistryPath);
        return key?.GetValue("InstallLocation") is string path && Path.IsPathFullyQualified(path)
            ? new InstalledJournal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))) : null;
    }

    internal bool IsThisClient(string? path) =>
        string.Equals(path, Client, StringComparison.OrdinalIgnoreCase);

    internal void RequirePrivateInstall()
    {
        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DocumentJournal");
        if (!directory.Equals(standard, StringComparison.OrdinalIgnoreCase)) throw UnsafeUpdatePath();
        RequirePrivateTree(directory);
    }

    internal static void RequirePrivateTree(string path) => CheckPrivatePath(path, tree: true);

    internal static string ConfidentialDataRoot(string? profile = null) =>
        Path.Combine(profile ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DocumentJournal.Private");

    internal static void RequireConfidentialDirectory(string path, bool create = false) =>
        CheckPrivatePath(path, tree: false, confidential: true, create: create);

    private static void CheckPrivatePath(string path, bool tree, bool confidential = false, bool create = false)
    {
        var root = new DirectoryInfo(path);
        var drive = new DriveInfo(root.Root.FullName);
        if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw UnsafeUpdatePath();
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw UnsafeUpdatePath();
        var trusted = new[] { owner, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) };
        var parents = new Stack<DirectoryInfo>();
        for (var parent = root.Parent; parent is not null; parent = parent.Parent) parents.Push(parent);
        const int changePath = (int)(FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | 0x50000000;
        const int changeContents = changePath | (int)FileSystemRights.Write;
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
        while (parents.TryPop(out var parent))
            RequirePrivate(parent, confidential ? changePath | (int)FileSystemRights.WriteAttributes : changePath,
                volumeRoot: parent.Parent is null);

        if (create && !root.Exists)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in trusted)
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            root.Create(security);
            root.Refresh();
        }
        if (!tree)
        {
            RequirePrivate(root, -1, protectChildren: true);
            return;
        }

        var remaining = 4096;
        Visit(root);
        return;

        void Visit(FileSystemInfo item)
        {
            if (--remaining < 0) throw UnsafeUpdatePath();
            RequirePrivate(item, changeContents);
            if (item is DirectoryInfo folder)
                foreach (var child in folder.EnumerateFileSystemInfos()) Visit(child);
        }

        void RequirePrivate(FileSystemInfo item, int rights, bool volumeRoot = false, bool protectChildren = false)
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw UnsafeUpdatePath();
            var acl = item is DirectoryInfo folder ? (FileSystemSecurity)folder.GetAccessControl(sections) :
                ((FileInfo)item).GetAccessControl(sections);
            if (!IsPrivateAcl(new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0), trusted, rights, volumeRoot,
                confidentialUser: protectChildren ? owner : null))
                throw confidential ? new IOException("Для локальных черновиков и копий нужна закрытая папка пользователя Windows.") : UnsafeUpdatePath();
        }
    }

    internal static bool IsPrivateAcl(RawSecurityDescriptor descriptor, SecurityIdentifier[] trusted, int rights, bool volumeRoot = false,
        SecurityIdentifier? confidentialUser = null)
    {
        if (descriptor.Owner is not { } owner || (!trusted.Contains(owner) && !(volumeRoot && owner.Equals(TrustedInstaller))) ||
            descriptor.DiscretionaryAcl is not { } grants ||
            confidentialUser is not null && (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
            return false;
        const AceFlags inheritance = AceFlags.ContainerInherit | AceFlags.ObjectInherit;
        const AceFlags propagation = inheritance | AceFlags.NoPropagateInherit | AceFlags.InheritOnly;
        var inheritsPrivateGrant = false;
        foreach (GenericAce ace in grants)
        {
            if (confidentialUser is null && (ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (ace is not QualifiedAce entry) return false;
            if (entry.AceQualifier != AceQualifier.AccessAllowed) continue;
            if ((entry.AccessMask & rights) != 0 && !trusted.Contains(entry.SecurityIdentifier)) return false;
            if (confidentialUser is not null && entry is CommonAce { IsCallback: false } &&
                entry.SecurityIdentifier.Equals(confidentialUser) && (ace.AceFlags & propagation) == inheritance &&
                (entry.AccessMask & (int)FileSystemRights.FullControl) == (int)FileSystemRights.FullControl)
                inheritsPrivateGrant = true;
        }
        return confidentialUser is null || inheritsPrivateGrant;
    }

    private static IOException UnsafeUpdatePath() =>
        new("Обновление из журнала доступно только в защищённом локальном каталоге пользователя. Установите доверенное обновление вручную.");

    internal static void RequireSetupClosed()
    {
        if (!Mutex.TryOpenExisting(SetupMutex, out var setup)) return;
        using (setup) throw new IOException("Установщик ещё работает. Запустите журнал после его завершения.");
    }

    internal FileStream Enter() =>
        new(Path.Combine(directory, ".update-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal void RequireReady()
    {
        try { File.GetAttributes(Pending); }
        catch (FileNotFoundException) { return; }
        throw new IOException("Предыдущее обновление не завершено. Журнал не откроет базу до восстановления установки.");
    }

    internal void MarkPending(Version version)
    {
        var staging = Pending + "." + Guid.NewGuid().ToString("N") + ".part";
        using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.UTF8.GetBytes(version.ToString(3)));
            file.Flush(flushToDisk: true);
        }
        if (!MoveFileEx(staging, Pending, MoveWriteThrough))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal Process StartSetup(ProcessStartInfo start, Version target)
    {
        MarkPending(target);
        try
        {
            if (Process.Start(start) is { } process) return process;
        }
        catch (Win32Exception)
        {
            File.Delete(Pending);
            throw;
        }
        File.Delete(Pending);
        throw new IOException("Установщик не запустился.");
    }

    internal static void RequireOtherClientsClosed(int exceptId)
    {
        var clients = Process.GetProcessesByName("Journal.Client");
        try
        {
            if (clients.Any(process => process.Id != exceptId))
                throw new IOException("Закройте остальные экземпляры журнала перед обновлением.");
        }
        finally
        {
            foreach (var process in clients) process.Dispose();
        }
    }
}
