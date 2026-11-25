using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class OutputSafetyTests(SqliteFixture f)
{
    private (LocalJournal Journal, string Root, string Database, string Storage) NewJournal(string databaseName = "journal.db")
    {
        var root = Path.Combine(f.RunRoot, "output_" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(root, databaseName);
        var storage = Path.Combine(root, "files");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = "Data Source=" + database, ["Storage:Root"] = storage }).Build();
        var journal = new LocalJournal(config);
        File.WriteAllBytes(database, [10, 20, 30]); // Canary, never opened as SQLite in these path-only tests.
        return (journal, root, database, storage);
    }

    [Theory]
    [InlineData("db")][InlineData("case")][InlineData("dot-segments")]
    [InlineData("trailing-dot")][InlineData("trailing-space")][InlineData("ads")]
    [InlineData("-wal")][InlineData("-shm")][InlineData("-journal")]
    [InlineData("blob")][InlineData("new-blob")]
    public async Task Protected_files_and_Windows_filename_aliases_cannot_be_overwritten(string kind)
    {
        var data = NewJournal(); using var journal = data.Journal;
        var blob = Path.Combine(data.Storage, "blob.bin"); File.WriteAllBytes(blob, [40, 50]);
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" }) File.WriteAllBytes(data.Database + suffix, [60, 70]);
        var protectedFiles = new[] { data.Database, blob, data.Database + "-wal", data.Database + "-shm", data.Database + "-journal" }
            .ToDictionary(path => path, File.ReadAllBytes);
        var destination = kind switch
        {
            "case" => data.Database.ToUpperInvariant(),
            "dot-segments" => Path.Combine(data.Root, "unused", "..", "journal.db"),
            "trailing-dot" => data.Database + ".",
            "trailing-space" => data.Database + " ",
            "ads" => data.Database + ":download",
            "blob" => blob,
            "new-blob" => Path.Combine(data.Storage, "new.bin"),
            "db" => data.Database,
            _ => data.Database + kind
        };
        await using var input = new MemoryStream([1, 2, 3]);
        await Assert.ThrowsAsync<ApiError>(() => journal.WriteFile(input, destination, TimeSpan.FromSeconds(5)));
        foreach (var (path, bytes) in protectedFiles) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.False(File.Exists(Path.Combine(data.Storage, "new.bin")));
        Assert.Empty(Directory.GetFiles(data.Root, "*.part"));
        Assert.Empty(Directory.GetFiles(data.Storage, "*.part"));
    }

    [Fact] public async Task Normal_download_and_export_still_work_but_public_operations_reject_internal_paths()
    {
        var config = new ConfigurationBuilder().AddConfiguration(f.Configuration).AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = f.ConnectionString }).Build();
        using var journal = new LocalJournal(config); await journal.OpenLocal();
        var doc = await journal.Save(null, new DocumentWrite { Title = "Проверка безопасного скачивания" });
        var original = Path.Combine(f.RunRoot, "source_" + Guid.NewGuid().ToString("N") + ".bin");
        await File.WriteAllBytesAsync(original, [4, 5, 255]);
        await journal.Upload(doc.Id, doc.Version, original);
        doc = await journal.GetDocument(doc.Id); var file = Assert.Single(doc.Attachments);
        var blob = Path.Combine(f.StorageRoot, doc.Id.ToString("N"), file.Id.ToString("N"));
        foreach (var target in new[] { f.Source.DatabasePath, f.Source.DatabasePath + "-wal", blob, Path.Combine(f.StorageRoot, "new.xlsx") })
        {
            await Assert.ThrowsAsync<ApiError>(() => journal.Download(doc.Id, file.Id, target));
            await Assert.ThrowsAsync<ApiError>(() => journal.Export(new(), target));
        }
        var output = Path.Combine(f.RunRoot, "files-copy"); Directory.CreateDirectory(output);
        var copy = Path.Combine(output, "copy.bin"); await File.WriteAllBytesAsync(copy, [9]);
        await journal.Download(doc.Id, file.Id, copy);
        Assert.Equal(new byte[] { 4, 5, 255 }, await File.ReadAllBytesAsync(copy));
        Assert.Equal(new byte[] { 4, 5, 255 }, await File.ReadAllBytesAsync(blob));
        await journal.Export(new() { Number = doc.Number, Year = doc.Year }, Path.Combine(output, "journal.xlsx"));
        Assert.Equal(doc.Title, (await journal.GetDocument(doc.Id)).Title);
    }

    [Fact] public async Task Hard_links_are_rejected_initially_and_if_inserted_during_copy()
    {
        var data = NewJournal(); using var journal = data.Journal;
        var destination = Path.Combine(data.Root, "copy.bin");
        Assert.True(CreateHardLink(destination, data.Database, IntPtr.Zero), new Win32Exception(Marshal.GetLastWin32Error()).Message);
        await using (var input = new MemoryStream([1]))
            await Assert.ThrowsAsync<ApiError>(() => journal.WriteFile(input, destination, TimeSpan.FromSeconds(5)));
        File.Delete(destination);
        await using (var input = new ChangingStream(() => Assert.True(CreateHardLink(destination, data.Database, IntPtr.Zero))))
            await Assert.ThrowsAsync<ApiError>(() => journal.WriteFile(input, destination, TimeSpan.FromSeconds(5)));
        Assert.Equal(new byte[] { 10, 20, 30 }, File.ReadAllBytes(data.Database));
        Assert.Equal(new byte[] { 10, 20, 30 }, File.ReadAllBytes(destination));
        Assert.Empty(Directory.GetFiles(data.Root, "*.part"));
        File.Delete(destination);
    }

    [Fact] public async Task SUBST_aliases_resolve_to_the_same_protected_paths_and_normal_outputs()
    {
        var data = NewJournal(); using var journal = data.Journal;
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var drive = Enumerable.Range('M', 'Z' - 'M' + 1).Select(c => (char)c).First(c => !used.Contains(c)) + ":";
        var target = @"\??\" + data.Root;
        Assert.True(DefineDosDevice(9, drive, target), new Win32Exception(Marshal.GetLastWin32Error()).Message);
        var currentTarget = target;
        void Remap(string directory)
        {
            Assert.True(DefineDosDevice(15, drive, currentTarget));
            currentTarget = "";
            var next = @"\??\" + directory;
            Assert.True(DefineDosDevice(9, drive, next));
            currentTarget = next;
        }
        try
        {
            foreach (var path in new[] { drive + @"\journal.db", drive + @"\journal.db-wal", drive + @"\files\new.bin" })
            {
                await using var input = new MemoryStream([1]);
                await Assert.ThrowsAsync<ApiError>(() => journal.WriteFile(input, path, TimeSpan.FromSeconds(5)));
            }
            await using var normal = new MemoryStream([1, 2]);
            await journal.WriteFile(normal, drive + @"\copy.bin", TimeSpan.FromSeconds(5));
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(data.Root, "copy.bin")));
            var ordinary = Path.Combine(data.Root, "ordinary"); Directory.CreateDirectory(ordinary);
            Remap(ordinary);
            await using var changing = new ChangingStream(() => Remap(data.Root));
            await journal.WriteFile(changing, drive + @"\journal.db", TimeSpan.FromSeconds(5));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(ordinary, "journal.db")));
            Assert.Equal(new byte[] { 10, 20, 30 }, File.ReadAllBytes(data.Database));
        }
        finally { if (currentTarget.Length > 0) Assert.True(DefineDosDevice(15, drive, currentTarget), new Win32Exception(Marshal.GetLastWin32Error()).Message); }
    }

    [Fact] public async Task Junctions_are_rejected_and_parent_directories_stay_pinned_until_replacement_finishes()
    {
        var data = NewJournal(); using var journal = data.Journal;
        var junction = Path.Combine(data.Root, "redirect");
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{data.Storage}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
        {
            Assert.True(process.WaitForExit(5000)); Assert.Equal(0, process.ExitCode);
        }
        try
        {
            await using var input = new MemoryStream([1]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => journal.WriteFile(input, Path.Combine(junction, "new.bin"), TimeSpan.FromSeconds(5)));
            Assert.Empty(Directory.GetFiles(data.Storage));
        }
        finally { Directory.Delete(junction); }
        var output = Path.Combine(data.Root, "ordinary"); Directory.CreateDirectory(output);
        using (var pinned = new SaveDestination(Path.Combine(output, "copy.bin"), data.Database, data.Storage))
            Assert.Throws<IOException>(() => Directory.Move(output, output + "-moved"));
        Directory.Move(output, output + "-moved"); // Locks are released, not leaked after the operation.
    }

    [Fact] public void Unfinished_restore_cannot_be_opened_through_a_drive_alias()
    {
        var data = NewJournal(); using var journal = data.Journal;
        var stage = Path.Combine(data.Root, SaveDestination.RestoreStagePrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(stage, "files"));
        File.WriteAllBytes(Path.Combine(stage, "journal.db"), [1, 2]);
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var drive = Enumerable.Range('M', 'Z' - 'M' + 1).Select(c => (char)c).First(c => !used.Contains(c)) + ":";
        var alias = @"\??\" + stage;
        Assert.True(DefineDosDevice(9, drive, alias), new Win32Exception(Marshal.GetLastWin32Error()).Message);
        try
        {
            Assert.Throws<InvalidOperationException>(() => new Db("Data Source=" + drive + @"\journal.db"));
            var storage = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Storage:Root"] = drive + @"\files" }).Build();
            Assert.Throws<InvalidOperationException>(() => new FileStore(f.Source, storage));
        }
        finally { Assert.True(DefineDosDevice(15, drive, alias)); }
    }

    [Fact] public async Task Failed_atomic_replacement_preserves_the_old_file_and_discards_the_temporary_copy()
    {
        var data = NewJournal(); using var journal = data.Journal;
        var destination = Path.Combine(data.Root, "existing.bin"); File.WriteAllBytes(destination, [7, 8]);
        using var locked = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        var copied = false;
        await using var input = new ChangingStream(() => copied = true);
        await Assert.ThrowsAsync<IOException>(() => journal.WriteFile(input, destination, TimeSpan.FromSeconds(5)));
        Assert.True(copied);
        Assert.Equal(new byte[] { 7, 8 }, File.ReadAllBytes(destination));
        Assert.Empty(Directory.GetFiles(data.Root, "*.part"));
    }

    [Fact] public async Task No_replace_download_preserves_a_file_created_while_streaming()
    {
        var data = NewJournal(); using var journal = data.Journal;
        var destination = Path.Combine(data.Root, "late.bin");
        await using var input = new ChangingStream(() =>
        {
            Assert.False(File.Exists(destination));
            File.WriteAllBytes(destination, [7, 8]);
        });
        await Assert.ThrowsAsync<IOException>(() => journal.WriteFile(input, destination, TimeSpan.FromSeconds(5), replaceIfExists: false));
        Assert.Equal(new byte[] { 7, 8 }, File.ReadAllBytes(destination));
        Assert.Empty(Directory.GetFiles(data.Root, "*.part"));
    }

    [Fact] public async Task Native_rename_preserves_raw_UTF16_instead_of_folding_a_name_into_the_database_name()
    {
        var data = NewJournal("\uFFFD.db"); using var journal = data.Journal;
        var destination = Path.Combine(data.Root, "\uD800.db");
        await using var input = new MemoryStream([1, 2, 3]);
        await journal.WriteFile(input, destination, TimeSpan.FromSeconds(5));
        Assert.Equal(new byte[] { 10, 20, 30 }, File.ReadAllBytes(data.Database));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(destination));
    }

    private sealed class ChangingStream(Action change) : MemoryStream([1, 2, 3])
    {
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            change();
            return base.CopyToAsync(destination, bufferSize, cancellationToken);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr security);
    [DllImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DefineDosDevice(uint flags, string name, string target);
}
