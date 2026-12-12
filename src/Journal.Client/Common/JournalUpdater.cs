using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Journal.Update;

namespace Journal.Client;

internal sealed record ReleaseUpdate(UpdatePackage Package, byte[] Manifest, byte[] Signature);

internal static class JournalUpdater
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private const string Releases = "https://github.com/" + UpdatePackage.Repository + "/releases/";
    private const string HostResource = "Journal.Update.Host";

    internal static bool HasHost
    {
        get
        {
            using var embedded = typeof(JournalUpdater).Assembly.GetManifestResourceStream(HostResource);
            return embedded is not null;
        }
    }

    internal static async Task<ReleaseUpdate?> Check(string publicKey)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var manifest = await Get(Releases + "latest/download/" + UpdatePackage.ManifestName, deadline.Token);
        if (manifest.StatusCode == HttpStatusCode.NotFound) return null;
        using var signature = await Get(Releases + "latest/download/" + UpdatePackage.SignatureName, deadline.Token);
        using var description = new MemoryStream();
        using var proof = new MemoryStream();
        await Copy(manifest, description, UpdatePackage.ManifestLimit, deadline.Token);
        await Copy(signature, proof, UpdatePackage.SignatureLimit, deadline.Token);
        var bytes = description.ToArray();
        var signed = proof.ToArray();
        return new(UpdatePackage.Read(bytes, signed, publicKey), bytes, signed);
    }

    internal static async Task<string> Download(ReleaseUpdate update)
    {
        var stage = Path.Combine(LocalDirectory("Updates"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var response = await Get(Releases + $"download/v{update.Package.Version}/{update.Package.FileName}", deadline.Token);
        var path = Path.Combine(stage, update.Package.FileName);
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true);
        await Copy(response, target, update.Package.Size, deadline.Token);
        target.Position = 0;
        await Task.Run(() => update.Package.VerifyInstaller(target), deadline.Token);
        await File.WriteAllBytesAsync(Path.Combine(stage, UpdatePackage.ManifestName), update.Manifest, deadline.Token);
        await File.WriteAllBytesAsync(Path.Combine(stage, UpdatePackage.SignatureName), update.Signature, deadline.Token);
        return stage;
    }

    internal static string BackupDestination(Version current, string? profile = null)
    {
        var root = InstalledJournal.ConfidentialDataRoot(profile);
        InstalledJournal.RequireConfidentialDirectory(root, create: true);
        var directory = Path.Combine(root, "UpdateBackups");
        InstalledJournal.RequireConfidentialDirectory(directory, create: true);
        return Path.Combine(directory, $"before-{current}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip");
    }

    internal static async Task PrepareRestart(InstalledJournal install, string stage, Version current, string schema)
    {
        await Task.Run(() => InstalledJournal.RequirePrivateTree(stage));
        var helper = Path.Combine(stage, InstalledJournal.HostName);
        using var embedded = typeof(JournalUpdater).Assembly.GetManifestResourceStream(HostResource)
            ?? throw new IOException("В сборке нет помощника обновления.");
        using (var output = new FileStream(helper, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await embedded.CopyToAsync(output);
        using var verified = File.Open(helper, FileMode.Open, FileAccess.Read, FileShare.Read);
        embedded.Position = 0;
        var expectedHash = await SHA256.HashDataAsync(embedded);
        var actualHash = await SHA256.HashDataAsync(verified);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
            throw new InvalidDataException("Копия помощника обновления повреждена.");
        using var source = Process.GetCurrentProcess();
        var start = new ProcessStartInfo(helper) { UseShellExecute = false, WorkingDirectory = stage };
        foreach (var argument in new[] { source.Id.ToString(CultureInfo.InvariantCulture),
            source.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture), install.DirectoryPath,
            current.ToString(3), schema })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить помощник обновления.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!File.Exists(Path.Combine(stage, "ready")))
        {
            if (process.HasExited) throw new IOException("Помощник обновления завершился до запуска установки.");
            await Task.Delay(100, deadline.Token);
        }
    }

    private static string LocalDirectory(string name)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DocumentJournal", name);
        Directory.CreateDirectory(directory);
        for (var parent = new DirectoryInfo(directory); parent is not null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Для обновления нужна обычная локальная папка Windows.");
        return directory;
    }

    internal static bool IsReleaseUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.IdnHost is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    private static async Task<HttpResponseMessage> Get(string path, CancellationToken ct)
    {
        var url = new Uri(path);
        for (var redirect = 0; redirect < 6; redirect++)
        {
            if (!IsReleaseUri(url)) throw new InvalidDataException("Недопустимый адрес файла обновления.");
            var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
                url = response.Headers.Location is { } location ? new Uri(url, location) :
                    throw new InvalidDataException("Сервер обновлений не указал адрес файла.");
        }
        throw new InvalidDataException("Слишком много перенаправлений при скачивании обновления.");
    }

    internal static async Task Copy(HttpResponseMessage response, Stream target, long limit, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Файл обновления превышает разрешённый размер.");
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long length = 0;
        while (await source.ReadAsync(buffer, ct) is var count && count != 0)
        {
            length += count;
            if (length > limit) throw new InvalidDataException("Файл обновления превышает разрешённый размер.");
            await target.WriteAsync(buffer.AsMemory(0, count), ct);
        }
    }
}
