using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Journal.Update;

internal sealed record UpdatePackage(Version Version, string Schema, long Size, byte[] Hash)
{
    internal const string Repository = "Miquezu/incoming-document-journal";
    internal const string ManifestName = "journal-update.json";
    internal const string SignatureName = "journal-update.sig";
    internal const int ManifestLimit = 8192;
    internal const int SignatureLimit = 512;
    internal const long PackageLimit = 512 * 1024 * 1024;
    internal string FileName => $"Journal-Desktop-Setup-{Version}.exe";

    internal static string? PublicKey()
    {
        using var resource = typeof(UpdatePackage).Assembly.GetManifestResourceStream("Journal.Update.PublicKey");
        if (resource is null) return null;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    }

    internal static UpdatePackage Read(byte[] manifest, byte[] signature, string publicKey)
    {
        if (manifest.Length is 0 or > ManifestLimit || signature.Length is 0 or > SignatureLimit)
            throw new InvalidDataException("Недопустимый размер описания обновления.");
        using var rsa = RSA.Create();
        if (!publicKey.TrimStart().StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal))
            throw new InvalidDataException("В сборке нет действительного открытого ключа обновлений.");
        rsa.ImportFromPem(publicKey);
        if (rsa.KeySize is < 3072 or > 4096 ||
            !rsa.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new InvalidDataException("Подпись релиза не подтверждена. Установка отменена.");

        using var json = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 3 });
        var root = json.RootElement;
        var version = ReadVersion(root.GetProperty("version").GetString());
        var schema = root.GetProperty("schema").GetString();
        var size = root.GetProperty("size").GetInt64();
        var hash = root.GetProperty("sha256").GetString();
        if (root.GetProperty("product").GetString() != "DocumentJournal" ||
            root.GetProperty("channel").GetString() != "stable" ||
            root.GetProperty("platform").GetString() != "win-x64" ||
            !IsDigest(schema) || !IsDigest(hash) || size is <= 0 or > PackageLimit)
            throw new InvalidDataException("Описание релиза не подходит для этого журнала.");
        var result = new UpdatePackage(version, schema!, size, Convert.FromHexString(hash!));
        if (root.GetProperty("file").GetString() != result.FileName)
            throw new InvalidDataException("Имя файла не соответствует версии обновления.");
        return result;
    }

    internal static Version ReadVersion(string? text)
    {
        if (!Version.TryParse(text, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != text || version.Major > 65535 || version.Minor > 65535 || version.Build > 65535)
            throw new InvalidDataException("Недопустимая версия обновления.");
        return version;
    }

    private static bool IsDigest(string? text) => text is { Length: 64 } && text.All(Uri.IsHexDigit);

    internal bool AppliesTo(Version installed, string schema) =>
        Version > installed && Schema.Equals(schema, StringComparison.OrdinalIgnoreCase);

    internal void VerifyInstaller(Stream installer)
    {
        if (installer.Length != Size ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(installer), Hash))
            throw new InvalidDataException("Размер или контрольная сумма установщика не совпали с подписанным описанием.");
    }
}
