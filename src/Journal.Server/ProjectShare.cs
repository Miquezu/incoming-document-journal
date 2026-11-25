using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Journal.Data;

internal static class ProjectShare
{
    internal const string Unsupported = "Общие копии проектов по SMB и сетевым дискам отключены: безопасная проверка и удаление не подтверждены.";
    private const string StagePrefix = ".documentjournal-";

    internal static string LocalFolder(string path)
    {
        var full = SaveDestination.SharedPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network)
            throw new IOException(Unsupported);
        return full;
    }

    internal static bool UpperHex(string? text, int length) =>
        text?.Length == length && text.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    internal static string NewStageName() => StagePrefix + Guid.NewGuid().ToString("N") + ".part";

    internal static bool IsStageName(string? name) =>
        name?.Length == StagePrefix.Length + 37 && name.StartsWith(StagePrefix, StringComparison.Ordinal) &&
        name.EndsWith(".part", StringComparison.Ordinal) && Guid.TryParseExact(name[StagePrefix.Length..^5], "N", out _);

    internal static string CaptureIdentity(SafeFileHandle file, bool create)
    {
        if (!GetFileId(file, 18, out var id, 24) || (id.Low | id.High) == 0)
            throw new IOException("Файловая система не подтвердила идентификатор файла проекта.");
        return $"{id.Volume:X16}{id.Low:X16}{id.High:X16}{ReadObjectId(file, create)}";
    }

    internal static bool MatchesIdentity(SafeFileHandle handle, string identity) =>
        UpperHex(identity, 80) && GetStandardInfo(handle, 1, out var info, 24) && info.Links == 1 &&
        info.DeletePending == 0 && info.Directory == 0 && CaptureIdentity(handle, create: false) == identity;

    internal static async Task<bool> MatchesContent(FileStream stream, string identity, long size, string hash, CancellationToken ct)
    {
        if (!MatchesIdentity(stream.SafeFileHandle, identity) || stream.Length != size || !UpperHex(hash, 64)) return false;
        stream.Position = 0;
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        stream.Position = 0;
        return actual == hash;
    }

    private static string ReadObjectId(SafeFileHandle file, bool create)
    {
        var bytes = new byte[64];
        var status = NtFsControlFile(file, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var io,
            create ? 0x900C0u : 0x9009Cu, IntPtr.Zero, 0, bytes, (uint)bytes.Length);
        if (status != 0 || io.Information.ToUInt64() != (ulong)bytes.Length || new Guid(bytes.AsSpan(0, 16)) == Guid.Empty)
            throw Failure(status);
        return Convert.ToHexString(bytes.AsSpan(0, 16));
    }

    private static IOException Failure(int status) => new("Не удалось подтвердить ответ файловой системы для файла проекта.",
        new Win32Exception((int)RtlNtStatusToDosError(status)));

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId { public ulong Volume, Low, High; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct StandardInformation
    {
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public byte DeletePending;
        [FieldOffset(21)] public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public IntPtr Status; public UIntPtr Information; }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool GetFileId(SafeFileHandle handle, int kind, out FileId info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool GetStandardInfo(SafeFileHandle handle, int kind, out StandardInformation info, uint size);
    [DllImport("ntdll.dll")]
    private static extern int NtFsControlFile(SafeFileHandle handle, IntPtr @event, IntPtr apc, IntPtr context, out IoStatus status,
        uint control, IntPtr input, uint inputSize, [Out] byte[] output, uint outputSize);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
}
