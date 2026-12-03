using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Journal.Contracts;

namespace Journal.Client;

internal sealed record SavedFilter(Guid Id, string Name, DocumentFilter Filter);

internal sealed class SavedFilters(string directory)
{
    internal const int NameLimit = 64;

    internal static SavedFilters ForJournal(MainViewModel vm)
    {
        var section = vm.IsTripOrder ? "trips" : vm.IsOrder ? "orders" : vm.IsMemo ? "memos" : vm.IsOutgoing ? "outgoing" : "incoming";
        return new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DocumentJournal", "SavedFilters", DatabaseKey(vm.Journal.DatabasePath), section));
    }

    internal SavedFilter[] Read()
    {
        if (!Directory.Exists(directory)) return [];
        var filters = new List<SavedFilter>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                var filter = JsonSerializer.Deserialize<SavedFilter>(File.ReadAllText(path));
                if (filter is { Filter: not null } && filter.Id != Guid.Empty && ValidName(filter.Name) && Rules.Validate(filter.Filter) is null &&
                    Path.GetFileName(path).Equals(FileName(filter.Id), StringComparison.Ordinal))
                    filters.Add(filter);
            }
            catch (FileNotFoundException) { } // Another instance may delete a preset while the list is loading.
            catch (JsonException) { } // A broken preset must not prevent access to the other presets.
        }
        return filters.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal SavedFilter Save(string name, DocumentFilter filter)
    {
        name = name.Trim();
        if (!ValidName(name)) throw new ArgumentException($"Укажите название фильтра: от 1 до {NameLimit} символов.");
        var snapshot = filter.Copy();
        snapshot.Page = 1;
        if (Rules.Validate(snapshot) is { } error) throw new ArgumentException(error);
        var saved = new SavedFilter(Guid.NewGuid(), name, snapshot);
        Directory.CreateDirectory(directory);
        // Serialize the name check and publication across running instances.
        using var writer = new FileStream(Path.Combine(directory, ".write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (Read().Any(existing => existing.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Фильтр с таким названием уже существует. Введите другое название.");
        var destination = Path.Combine(directory, FileName(saved.Id));
        var stage = Path.Combine(directory, $"{saved.Id:N}.tmp");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(saved);
        using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write))
        {
            try { output.Write(bytes); output.Flush(flushToDisk: true); }
            catch { output.Dispose(); File.Delete(stage); throw; }
        }
        try { File.Move(stage, destination, overwrite: false); }
        finally { File.Delete(stage); }
        return saved;
    }

    internal void Delete(SavedFilter filter) => File.Delete(Path.Combine(directory, FileName(filter.Id)));

    private static bool ValidName(string? name) => name is { Length: > 0 and <= NameLimit } &&
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);

    private static string FileName(Guid id) => $"{id:N}.json";

    internal static string DatabaseKey(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))));
}
