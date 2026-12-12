using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Journal.Data;

// Resolve DOS/8.3/SUBST aliases through handles, then pin directories until the atomic replacement finishes.
internal sealed class SaveDestination : IDisposable
{
    private const uint OpenExisting = 3, CreateNew = 1, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, DeleteAccess = 0x00010000;
    private const int FileRenameInformation = 10, FileDispositionInfo = 4;
    private readonly List<SafeFileHandle> directories = [];
    private readonly string[] databases;
    private readonly string storage;
    private readonly SafeFileHandle parent;
    private readonly bool allowNetwork;
    private readonly bool directoryTarget;
    private readonly bool readOnly;
    private readonly bool privateStorage;
    private readonly Guid? documentStorage;
    private readonly string? restoreStage;
    internal bool FileExisted { get; }
    internal const string RestoreStagePrefix = ".documentjournal-restore-";
    public string Path { get; }

    public SaveDestination(string destination, string database, string storageRoot, bool allowNetwork = false, bool canonical = false,
        bool directoryTarget = false, bool readOnly = false, bool privateStorage = false, string? restoreStage = null, Guid? documentStorage = null)
    {
        this.allowNetwork = allowNetwork;
        this.directoryTarget = directoryTarget;
        this.readOnly = readOnly;
        this.documentStorage = documentStorage;
        this.privateStorage = privateStorage || documentStorage.HasValue;
        this.restoreStage = restoreStage;
        try
        {
            destination = canonical ? destination : allowNetwork ? SharedPath(destination) : LocalFile(destination);
            database = LocalFile(database);
            var db = System.IO.Path.Combine(PinDirectory(System.IO.Path.GetDirectoryName(database)!), System.IO.Path.GetFileName(database));
            databases = [db, ExistingFile(db, rejectHardLinks: false) ?? db];
            storage = PinDirectory(Db.LocalPath(storageRoot, Environment.CurrentDirectory)).TrimEnd('\\');
            var candidate = System.IO.Path.Combine(PinDirectory(System.IO.Path.GetDirectoryName(destination)!), System.IO.Path.GetFileName(destination));
            parent = directories[^1];
            var existing = directoryTarget ? null : ExistingFile(candidate, rejectHardLinks: true);
            if (this.privateStorage && existing is not null && !existing.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                throw UnsafeDestination();
            FileExisted = existing is not null;
            Path = existing ?? candidate;
            Validate();
        }
        catch { Dispose(); throw; }
    }

    private static string LocalFile(string path)
    {
        var full = Db.LocalPath(path, Environment.CurrentDirectory);
        foreach (var part in full[System.IO.Path.GetPathRoot(full)!.Length..].Split('\\', '/'))
            FileStore.ValidateName(part);
        return full;
    }

    internal static string SharedPath(string path, bool allowRoot = false)
    {
        // Only the explicit registered-mail copy accepts UNC/mapped drives; downloads remain local-only.
        path = path.Replace('/', '\\');
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ApiError(400, "Укажите полный обычный путь к общей папке (UNC или диск), без служебных префиксов.");
        var root = System.IO.Path.GetPathRoot(path)!;
        if (root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var names = root[2..].TrimEnd('\\').Split('\\');
            if (names.Length != 2) throw new ApiError(400, "Укажите сервер и имя общего ресурса (UNC).");
            FileStore.ValidatePathComponent(names[0]);
            FileStore.ValidatePathComponent(names[1]); // Neither a UNC host nor a share is a DOS filename.
        }
        var relative = path[root.Length..].Trim('\\');
        if (relative.Length == 0)
        {
            if (!allowRoot) throw new ApiError(400, "Укажите путь ниже корня диска или общего ресурса.");
            return root.StartsWith(@"\\", StringComparison.Ordinal) ? root.TrimEnd('\\') : root;
        }
        foreach (var part in relative.Split('\\'))
            FileStore.ValidateName(part);
        return System.IO.Path.GetFullPath(path).TrimEnd('\\');
    }

    internal FileStream? OpenRead(bool exclusive = false, bool shareWrite = false) => Read(Path, allowNetwork, exclusive, shareWrite: shareWrite);

    internal async Task<bool> WithVerifiedExplorerPath(long size, string hash, Func<string, Task<bool>> reveal, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var file = OpenRead();
        if (file is null || file.Length != size || Convert.ToHexString(await SHA256.HashDataAsync(file, ct)) != hash) return false;
        var path = Canonical(file.SafeFileHandle, dos: true);
        // Use the resolved UNC or physical drive path, not the configured drive mapping.
        path = path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..] : path[4..];
        ct.ThrowIfCancellationRequested();
        return await reveal(path); // Keep the verified file and its parent directories pinned through Shell lookup.
    }

    internal FileStream? OpenChildRead(string name) => Read(System.IO.Path.Combine(Path, FileStore.ValidateName(name)), allowNetwork, exclusive: true);

    internal FileStream? OpenProjectCopy(bool delete = false, bool exclusive = true)
    {
        CheckMoveFileSystem();
        return Read(Path, allowNetwork, exclusive, delete: delete);
    }

    internal FileStream? OpenNetworkCopyForDeletion() =>
        allowNetwork && !readOnly && !directoryTarget
            ? Read(Path, allowNetwork: true, exclusive: true, delete: true)
            : throw new InvalidOperationException("Not a writable shared file.");

    private static FileStream? Read(string path, bool allowNetwork, bool exclusive, bool delete = false, bool shareWrite = false)
    {
        var share = exclusive ? FileShare.None : shareWrite ? FileShare.ReadWrite : FileShare.Read;
        var handle = CreateFile(path, GenericRead | (delete ? DeleteAccess : 0), share, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose();
            if (error == 2) return null;
            throw new IOException("Не удалось прочитать общую копию.", new Win32Exception(error));
        }
        try
        {
            var info = Information(handle);
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || info.NumberOfLinks > 1 ||
                !Canonical(handle, allowNetwork).Equals(path, StringComparison.OrdinalIgnoreCase)) throw UnsafeDestination();
            return new FileStream(handle, FileAccess.Read, 81920, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    internal SafeFileHandle? OpenDirectoryForMove()
    {
        if (!directoryTarget) throw new InvalidOperationException("Not a directory destination.");
        // DELETE access conflicts with the copier's pinned directory; deny other renames until acknowledgement.
        var handle = CreateFile(Path, GenericRead | DeleteAccess, FileShare.ReadWrite, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose();
            if (error == 2) return null;
            throw new IOException("Не удалось безопасно открыть папку для переноса (возможно, она занята копированием или другой программой).", new Win32Exception(error));
        }
        try
        {
            var info = Information(handle);
            if ((info.Attributes & FileAttributes.Directory) == 0)
                throw new IOException("Путь папки занят обычным файлом. Файл не изменён; перенос без замены невозможен.");
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                !Canonical(handle, allowNetwork).Equals(Path, StringComparison.OrdinalIgnoreCase)) throw UnsafeDestination();
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static string DirectoryIdentity(SafeFileHandle directory)
    {
        RequireMoveFileSystem(directory);
        return FileIdentity(directory);
    }

    internal static string FileIdentity(SafeFileHandle file)
    {
        var info = Information(file);
        if (info.FileIndexHigh == 0 && info.FileIndexLow == 0)
            throw new IOException("Файловая система не предоставляет идентификатор объекта: безопасная блокировка/сверка невозможна.");
        return $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
    }

    internal void CheckMoveFileSystem() => RequireMoveFileSystem(parent);

    internal string ProjectDirectoryIdentity() => $"{System.IO.Path.GetDirectoryName(Path)}|{DirectoryIdentity(parent)}";

    internal void EnsureStorageDirectory()
    {
        if (!privateStorage || !directoryTarget) throw new InvalidOperationException("Not a private storage directory.");
        if (!CreateDirectory(Path, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 183) throw new IOException("Не удалось создать папку вложений.", new Win32Exception(error));
        }
        var actual = PinDirectory(Path);
        if (!actual.Equals(Path, StringComparison.OrdinalIgnoreCase)) throw UnsafeDestination();
    }

    internal static void RequireMoveFileSystem(string fileSystem, uint deviceCharacteristics)
    {
        // A remote server may report NTFS while exposing unstable IDs; the FS name alone is not sufficient.
        if ((deviceCharacteristics & 0x10) != 0) // FILE_REMOTE_DEVICE, including mapped drives.
            throw new NotSupportedException("Перенос по SMB/сетевому диску не поддерживается: стабильность идентификатора после rename не подтверждена. Переименование в этой попытке не выполнялось. Поддерживается только локальная NTFS; сетевое копирование — отдельная операция.");
        if (!fileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Перенос поддерживается только на локальной NTFS. На FAT/FAT32/exFAT и других ФС идентификатор может измениться при rename; ничего не перемещалось.");
    }

    private static void RequireMoveFileSystem(SafeFileHandle directory)
    {
        var status = NtQueryVolumeInformationFile(directory, out _, out var device, 8, 4); // FileFsDeviceInformation.
        if (status < 0) throw new IOException("Не удалось подтвердить локальную ФС для безопасного переноса.", new Win32Exception((int)RtlNtStatusToDosError(status)));
        var fileSystem = new StringBuilder(261);
        if ((device.Characteristics & 0x10) == 0 && !GetVolumeInformationByHandle(directory, IntPtr.Zero, 0, out _, out _, out _, fileSystem, (uint)fileSystem.Capacity))
            throw new IOException("Не удалось определить ФС до переноса. Переименование запрещено.", new Win32Exception(Marshal.GetLastWin32Error()));
        RequireMoveFileSystem(fileSystem.ToString(), device.Characteristics);
    }

    private string PinDirectory(string path)
    {
        var ancestors = new Stack<string>();
        for (DirectoryInfo? entry = new(path); entry is not null; entry = entry.Parent) ancestors.Push(entry.FullName);
        string canonical = "";
        while (ancestors.TryPop(out var directory))
        {
            // Deny moving the directory itself; child-file operations still need write sharing.
            // The restore lease already denies renaming this exact directory and holds DELETE for publication.
            var share = FileShare.ReadWrite | (directory.Equals(restoreStage, StringComparison.OrdinalIgnoreCase) ? FileShare.Delete : 0);
            canonical = PinDirectoryHandle(directory, share)!;
        }
        return canonical;
    }

    internal bool PinExistingDirectory(string canonicalPath)
    {
        var actual = PinDirectoryHandle(canonicalPath, FileShare.ReadWrite, allowMissing: true);
        if (actual is null) return false;
        if (!canonicalPath.Equals(actual, StringComparison.OrdinalIgnoreCase)) throw UnsafeDestination();
        return true;
    }

    private string? PinDirectoryHandle(string path, FileShare share, bool allowMissing = false)
    {
        // A metadata-only (zero-access) handle does not enforce Windows sharing restrictions on rename.
        var handle = CreateFile(path, GenericRead, share, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (allowMissing && error is 2 or 3) return null;
            throw new IOException("Не удалось безопасно открыть каталог назначения.", new Win32Exception(error));
        }
        directories.Add(handle);
        var info = Information(handle);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) throw UnsafeDestination();
        if ((info.Attributes & FileAttributes.Directory) == 0)
            throw new ApiError(400, "Путь папки занят обычным файлом. Файл не изменён; проверьте настроенный путь.");
        return Canonical(handle, allowNetwork);
    }

    public void Validate()
    {
        // Recheck the leaf before the handle-relative rename; replacement never follows the leaf's reparse target.
        var candidate = directoryTarget ? Path : ExistingFile(Path, rejectHardLinks: true) ?? Path;
        if (privateStorage)
        {
            var folder = storage + "\\" + (documentStorage?.ToString("N") ?? "projects");
            if (!(directoryTarget && candidate.Equals(folder, StringComparison.OrdinalIgnoreCase)) &&
                !candidate.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase) ||
                databases.Any(db => candidate.Equals(db, StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith(db + "-", StringComparison.OrdinalIgnoreCase) ||
                    directoryTarget && db.StartsWith(candidate + "\\", StringComparison.OrdinalIgnoreCase))) throw UnsafeDestination();
            return;
        }
        if (readOnly) return;
        if (candidate.Equals(storage, StringComparison.OrdinalIgnoreCase) || candidate.StartsWith(storage + "\\", StringComparison.OrdinalIgnoreCase) ||
            databases.Any(db => candidate.Equals(db, StringComparison.OrdinalIgnoreCase) || candidate.StartsWith(db + "-", StringComparison.OrdinalIgnoreCase)) ||
            directoryTarget && (storage.StartsWith(candidate + "\\", StringComparison.OrdinalIgnoreCase) || databases.Any(db => db.StartsWith(candidate + "\\", StringComparison.OrdinalIgnoreCase))))
            throw UnsafeDestination();
    }

    internal void CreateNewDirectory()
    {
        if (!directoryTarget || readOnly) throw new InvalidOperationException("Not a writable directory destination.");
        Validate();
        if (!CreateDirectory(Path, IntPtr.Zero))
            throw new IOException("Нужна новая, ещё не существующая папка. Существующие папки не используются и не изменяются.", new Win32Exception(Marshal.GetLastWin32Error()));
        PinDirectory(Path);
        if (Directory.EnumerateFileSystemEntries(Path).Any())
            throw new IOException("Новая папка оказалась непустой. Её содержимое не изменялось.");
    }

    internal SafeFileHandle CreateRestoreStage()
    {
        RequireMoveFileSystem(parent);
        return CreateDirectoryHandle(forMove: true);
    }

    internal void CreatePinnedDirectory()
    {
        Validate();
        var handle = CreateDirectoryHandle(forMove: false);
        directories.Add(handle);
        var attributes = Information(handle).Attributes;
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
            !Canonical(handle, allowNetwork).Equals(Path, StringComparison.OrdinalIgnoreCase)) throw UnsafeDestination();
    }

    private SafeFileHandle CreateDirectoryHandle(bool forMove)
    {
        if (!directoryTarget || readOnly) throw new InvalidOperationException("Not a writable directory destination.");
        var name = System.IO.Path.GetFileName(Path);
        var bytes = checked((ushort)(name.Length * sizeof(char)));
        var text = Marshal.StringToHGlobalUni(name);
        var descriptor = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            Marshal.StructureToPtr(new UnicodeString { Length = bytes, MaximumLength = bytes, Buffer = text }, descriptor, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), Root = parent.DangerousGetHandle(), Name = descriptor, Flags = 0x40 // OBJ_CASE_INSENSITIVE
            };
            const uint synchronize = 0x00100000, readAttributes = 0x80, listDirectory = 1, fileCreate = 2, directoryFile = 1, synchronousNonAlert = 0x20;
            // No close/reopen between creation and rename.
            var status = NtCreateFile(out var handle, synchronize | readAttributes | (forMove ? DeleteAccess : listDirectory), ref attributes, out _, IntPtr.Zero,
                (uint)FileAttributes.Normal, FileShare.ReadWrite, fileCreate, directoryFile | synchronousNonAlert | OpenReparsePoint, IntPtr.Zero, 0);
            if (status == 0 && !handle.IsInvalid) return handle;
            handle.Dispose();
            throw new IOException("Не удалось безопасно создать новую папку без замены.", new Win32Exception((int)RtlNtStatusToDosError(status)));
        }
        finally
        {
            Marshal.FreeHGlobal(descriptor);
            Marshal.FreeHGlobal(text);
        }
    }

    internal static void RejectRestoreStage(string directory)
    {
        static bool IsStage(string path) => path.Split('\\', '/').Any(part => part.StartsWith(RestoreStagePrefix, StringComparison.OrdinalIgnoreCase));
        const string message = "Служебная папка незавершённого восстановления не открывается в журнале.";
        if (IsStage(directory)) throw new InvalidOperationException(message);
        if (!OperatingSystem.IsWindows()) return;
        var entry = new DirectoryInfo(directory);
        while (!entry.Exists && entry.Parent is { } parent) entry = parent;
        using var handle = CreateFile(entry.FullName, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, OpenExisting,
            BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Не удалось проверить папку журнала.", new Win32Exception(Marshal.GetLastWin32Error()));
        if (IsStage(Canonical(handle))) throw new InvalidOperationException(message);
    }

    public FileStream CreateTemporary(bool readWrite = false, string? temporaryName = null)
    {
        if (readOnly) throw new InvalidOperationException("Read-only source.");
        var temporary = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!,
            temporaryName is null ? Guid.NewGuid().ToString("N") + ".part" : FileStore.ValidateName(temporaryName));
        // DELETE access lets us rename/discard this exact open file without a close/reopen race.
        var handle = CreateFile(temporary, (readWrite ? GenericRead : 0) | GenericWrite | DeleteAccess, FileShare.None, IntPtr.Zero, CreateNew, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose();
            throw new IOException("Не удалось создать временную копию.", new Win32Exception(error));
        }
        try
        {
            if (!Canonical(handle, allowNetwork).Equals(temporary, StringComparison.OrdinalIgnoreCase)) throw UnsafeDestination();
            // A synchronous handle also makes the native rename complete before its information buffer is freed.
            return new FileStream(handle, readWrite ? FileAccess.ReadWrite : FileAccess.Write, 81920, isAsync: false);
        }
        catch
        {
            try { Discard(handle); }
            finally { handle.Dispose(); }
            throw;
        }
    }

    public void Commit(SafeFileHandle file, bool replaceIfExists = true)
    {
        if (readOnly) throw new InvalidOperationException("Read-only source.");
        if (directoryTarget)
        {
            RequireMoveFileSystem(file);
            RequireMoveFileSystem(parent);
        }
        var name = System.IO.Path.GetFileName(Path);
        var nameBytes = name.Length * sizeof(char);
        var rootOffset = IntPtr.Size == 8 ? 8 : 4;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        var size = nameOffset + nameBytes + sizeof(char);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, buffer, size);
            Marshal.WriteInt32(buffer, replaceIfExists ? 1 : 0); // FILE_RENAME_INFO.ReplaceIfExists
            Marshal.WriteIntPtr(buffer, rootOffset, parent.DangerousGetHandle());
            Marshal.WriteInt32(buffer, lengthOffset, nameBytes);
            // Windows paths are raw UTF-16; an encoding replacement fallback could select a different file.
            Marshal.Copy(name.ToCharArray(), 0, IntPtr.Add(buffer, nameOffset), name.Length);
            // The relative name is resolved against the pinned directory handle, never a mutable path alias.
            // Win32's rename wrapper rejects a relative RootDirectory on older supported Windows releases.
            var status = NtSetInformationFile(file, out _, buffer, (uint)size, FileRenameInformation);
            if (status < 0)
            {
                var error = new Win32Exception((int)RtlNtStatusToDosError(status));
                throw new IOException(directoryTarget
                    ? "Не удалось перенести папку без замены: назначение занято, папка используется или файловая система не поддерживает переименование. Ничего не перезаписывалось; повторите перенос. " + error.Message
                    : replaceIfExists ? "Не удалось заменить файл назначения." : "Не удалось сохранить файл без перезаписи. Выберите новое имя.", error);
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // Capture the handle before writing: fetching it after a failed write can flush the buffer again.
    internal static void DiscardStage(SafeFileHandle handle)
    {
        try { Discard(handle); }
        catch (IOException ex) { System.Diagnostics.Trace.TraceWarning("Attachment stage remains: {0}", ex.Message); }
    }

    public static void Discard(SafeFileHandle file)
    {
        var delete = 1; // FILE_DISPOSITION_INFO.DeleteFile; deletion happens when our exclusive handle closes.
        if (!SetDisposition(file, FileDispositionInfo, ref delete, sizeof(int)))
            throw new IOException("Не удалось удалить временную копию.", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    private string? ExistingFile(string path, bool rejectHardLinks)
    {
        using var handle = CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 2) return null;
            throw new IOException("Не удалось проверить файл назначения.", new Win32Exception(error));
        }
        var info = Information(handle);
        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || rejectHardLinks && info.NumberOfLinks > 1)
            throw UnsafeDestination();
        return Canonical(handle, allowNetwork);
    }

    private static FileInformation Information(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new IOException("Не удалось проверить файловый путь.", new Win32Exception(Marshal.GetLastWin32Error()));
        return info;
    }

    private static string Canonical(SafeFileHandle handle, bool allowNetwork = false, bool dos = false)
    {
        var buffer = new StringBuilder(32768);
        // Volume GUID names do not change when a drive letter/SUBST mapping changes during the copy.
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, dos ? 0u : 1u);
        if (length == 0 && allowNetwork && !dos) length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0); // SMB has no local volume GUID.
        if (length == 0 || length >= buffer.Capacity) throw new IOException("Не удалось определить канонический локальный путь.", new Win32Exception(Marshal.GetLastWin32Error()));
        return buffer.ToString();
    }

    private static ApiError UnsafeDestination() => new(400, "Небезопасный путь: запрещены база данных, её служебные файлы, внутреннее хранилище и ссылки/reparse points/hard links. Файлы не перезаписывались; проверьте путь и подключение.");

    public void Dispose()
    {
        for (var i = directories.Count - 1; i >= 0; i--) directories[i].Dispose();
        directories.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileSystemDeviceInformation
    {
        public uint DeviceType, Characteristics;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandle(SafeFileHandle file, IntPtr volumeName, uint volumeNameSize, out uint serial, out uint maximumComponentLength, out uint flags, StringBuilder fileSystem, uint fileSystemSize);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public IntPtr Buffer;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr Root, Name;
        public uint Flags;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatusBlock status,
        IntPtr allocationSize, uint fileAttributes, FileShare share, uint disposition, uint options, IntPtr eaBuffer, uint eaLength);
    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock status, IntPtr information, uint size, int informationClass);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryVolumeInformationFile(SafeFileHandle file, out IoStatusBlock status, out FileSystemDeviceInformation information, uint size, int informationClass);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDisposition(SafeFileHandle file, int informationClass, ref int information, uint size);
}
