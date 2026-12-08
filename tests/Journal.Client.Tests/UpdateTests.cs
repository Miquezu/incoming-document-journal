using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.IO.Compression;
using Journal.Client;
using Journal.Data;
using Journal.Update;
using Microsoft.Data.Sqlite;

namespace Journal.Client.Tests;

public sealed class UpdateTests
{
    [Fact]
    public void Signed_manifest_binds_version_schema_and_exact_installer_bytes()
    {
        using var rsa = RSA.Create(3072);
        var content = new byte[] { 1, 2, 3 };
        var schema = new string('A', 64);
        var key = rsa.ExportSubjectPublicKeyInfoPem();
        var manifest = Manifest(schema, content);
        var signature = Sign(rsa, manifest);
        var package = UpdatePackage.Read(manifest, signature, key);

        Assert.True(package.AppliesTo(new Version(1, 3, 1), schema));
        Assert.False(package.AppliesTo(new Version(1, 3, 2), schema));
        Assert.False(package.AppliesTo(new Version(1, 3, 3), schema));
        Assert.False(package.AppliesTo(new Version(1, 3, 1), new string('B', 64)));
        package.VerifyInstaller(new MemoryStream(content));
        Assert.Throws<InvalidDataException>(() => package.VerifyInstaller(new MemoryStream(new byte[] { 1, 2, 4 })));
        Assert.Throws<InvalidDataException>(() => package.VerifyInstaller(new MemoryStream(new byte[] { 1, 2 })));

        var changed = Manifest(schema, content, version: "1.3.3");
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Read(changed, signature, key));
        signature[0] ^= 1;
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Read(manifest, signature, key));
        var wrongName = Manifest(schema, content, file: "update.exe");
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Read(wrongName, Sign(rsa, wrongName), key));
        using var other = RSA.Create(3072);
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Read(manifest, Sign(other, manifest), key));
    }

    [Fact]
    public void Schema_fingerprint_includes_definitions_not_just_migration_names()
    {
        using var db = new SqliteConnection("Data Source=:memory:;Pooling=False");
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "CREATE TABLE example (name TEXT);";
        sql.ExecuteNonQuery();
        var first = BackupDatabaseGuard.SchemaFingerprint(db, ["20261125120000_Example"]);
        Assert.Equal(first, BackupDatabaseGuard.SchemaFingerprint(db, ["20261125120000_Example"]));
        Assert.NotEqual(first, BackupDatabaseGuard.SchemaFingerprint(db, ["20261125120001_Example"]));
        sql.CommandText = "DROP TABLE example; CREATE TABLE example (name INTEGER);";
        sql.ExecuteNonQuery();
        Assert.NotEqual(first, BackupDatabaseGuard.SchemaFingerprint(db, ["20261125120000_Example"]));
        Assert.Matches("^[A-F0-9]{64}$", LocalJournal.UpdateSchema());
    }

    [Fact]
    public void Manifest_signed_with_too_small_a_key_is_rejected()
    {
        using var rsa = RSA.Create(2048);
        var manifest = Manifest(new string('A', 64), [1, 2, 3]);
        Assert.Throws<InvalidDataException>(() =>
            UpdatePackage.Read(manifest, Sign(rsa, manifest), rsa.ExportSubjectPublicKeyInfoPem()));
    }

    [Theory]
    [InlineData("01.3.2")]
    [InlineData("1.3")]
    [InlineData("1.3.2.0")]
    [InlineData("1.3.2-beta")]
    [InlineData("1.3.65536")]
    public void Update_version_must_be_canonical(string version) =>
        Assert.Throws<InvalidDataException>(() => UpdatePackage.ReadVersion(version));

    [Theory]
    [InlineData("https://github.com/example/releases/download/v1/test", true)]
    [InlineData("https://release-assets.githubusercontent.com/test", true)]
    [InlineData("https://github.com.example/test", false)]
    [InlineData("https://git.example@github.com/test", false)]
    [InlineData("https://github.com:1234/test", false)]
    [InlineData("http://github.com/test", false)]
    public void Downloads_are_restricted_to_https_release_hosts(string address, bool expected) =>
        Assert.Equal(expected, JournalUpdater.IsReleaseUri(new Uri(address)));

    [Fact]
    public async Task Download_is_stopped_when_stream_exceeds_limit_without_content_length()
    {
        using var source = new MemoryStream(new byte[5]);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(source) };
        using var target = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => JournalUpdater.Copy(response, target, 4, CancellationToken.None));
        Assert.Empty(target.ToArray());
    }

    [Fact]
    public void Install_guard_blocks_a_second_owner_and_pending_marker_blocks_startup()
    {
        using var data = new ClientDatabase();
        var install = new InstalledJournal(Path.GetDirectoryName(data.Journal.DatabasePath)!);
        install.RequireReady();
        using (install.Enter())
        {
            Assert.Throws<IOException>(() => install.Enter());
            install.MarkPending(new Version(1, 3, 2));
            Assert.Throws<Win32Exception>(() => install.MarkPending(new Version(1, 3, 3)));
            Assert.Equal("1.3.2", File.ReadAllText(install.Pending));
            Assert.Throws<IOException>(install.RequireReady);
        }
        using var next = install.Enter();
        Assert.Throws<IOException>(install.RequireReady);
    }

    [Fact]
    public void Confirmed_setup_launch_failure_does_not_leave_app_blocked()
    {
        using var data = new ClientDatabase();
        var directory = Path.GetDirectoryName(data.Journal.DatabasePath)!;
        var install = new InstalledJournal(directory);
        using var guard = install.Enter();
        var missing = new ProcessStartInfo(Path.Combine(directory, "absent-setup.exe")) { UseShellExecute = false };
        Assert.Throws<Win32Exception>(() => install.StartSetup(missing, new Version(1, 3, 2)));
        install.RequireReady();
    }

    [Theory]
    [InlineData("O:BAD:(A;;FA;;;BA)(A;;FR;;;BU)", true)]
    [InlineData("O:BAD:(A;;FA;;;BA)(A;;FW;;;BU)", false)]
    [InlineData("O:BUD:(A;;FA;;;BA)", false)]
    [InlineData("O:BAD:NO_ACCESS_CONTROL", false)]
    public void Update_path_rejects_acl_with_untrusted_owner_or_write_access(string sddl, bool allowed)
    {
        var administrator = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        Assert.Equal(allowed, InstalledJournal.IsPrivateAcl(new RawSecurityDescriptor(sddl), [administrator],
            (int)(FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.ChangePermissions)));
    }

    [Fact]
    public void Update_path_accepts_TrustedInstaller_owner_only_at_volume_root_with_safe_grants()
    {
        const string sddl = "O:S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" +
            "D:PAI(A;;LC;;;AU)(A;OICIIO;SDGXGWGR;;;AU)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)";
        SecurityIdentifier[] trusted = [new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null)];
        const int changePath = (int)(FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | 0x50000000;
        var descriptor = new RawSecurityDescriptor(sddl);
        Assert.True(InstalledJournal.IsPrivateAcl(descriptor, trusted, changePath, volumeRoot: true));
        Assert.False(InstalledJournal.IsPrivateAcl(descriptor, trusted, changePath));
        Assert.False(InstalledJournal.IsPrivateAcl(new RawSecurityDescriptor(sddl + "(A;;0x40;;;BU)"),
            trusted, changePath, volumeRoot: true));
        Assert.False(InstalledJournal.IsPrivateAcl(new RawSecurityDescriptor(sddl + $"(A;;0x40;;;{descriptor.Owner})"),
            trusted, changePath, volumeRoot: true));
        descriptor.Owner = new(WellKnownSidType.BuiltinUsersSid, null);
        Assert.False(InstalledJournal.IsPrivateAcl(descriptor, trusted, changePath, volumeRoot: true));
    }

    [Theory]
    [InlineData("D:P(A;OICI;FA;;;BA)", true)]
    [InlineData("D:P(A;;FA;;;BA)", false)]
    [InlineData("D:P(A;OI;FA;;;BA)", false)]
    [InlineData("D:P(A;CI;FA;;;BA)", false)]
    [InlineData("D:P(A;OICINP;FA;;;BA)", false)]
    [InlineData("D:P(A;OICIIO;FA;;;BA)", false)]
    [InlineData("D:P(A;OICI;FA;;;SY)", false)]
    [InlineData("D:P(A;OICI;FR;;;BA)", false)]
    [InlineData("D:(A;OICI;FA;;;BA)", false)]
    [InlineData("D:P(A;OICI;FA;;;BA)(A;OICIIO;FR;;;BU)", false)]
    public void Confidential_storage_requires_a_protected_inheritable_grant_for_the_user(string acl, bool allowed)
    {
        var user = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var descriptor = new RawSecurityDescriptor("O:SY" + acl);
        Assert.Equal(allowed, InstalledJournal.IsPrivateAcl(descriptor, [user, system], -1, confidentialUser: user));
    }

    [Theory]
    [InlineData("")]
    [InlineData("OICIIO")]
    public void Confidential_storage_rejects_existing_directory_read_grants_without_touching_it(string flags)
    {
        var profile = ClientDatabase.CreatePrivateTestProfile();
        using var identity = WindowsIdentity.GetCurrent();
        var root = new DirectoryInfo(InstalledJournal.ConfidentialDataRoot(profile));
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm($"D:P(A;OICI;FA;;;{identity.User})(A;{flags};FR;;;BU)");
        root.Create(security);
        var before = root.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        Assert.Throws<IOException>(() => JournalUpdater.BackupDestination(new Version(1, 3, 1), profile));
        Assert.Throws<IOException>(() => DraftRecovery.Create(Path.Combine(profile, "journal.db"), profile));
        Assert.Empty(root.EnumerateFileSystemInfos());
        Assert.Equal(before, root.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
    }

    [Fact]
    public async Task Automatic_backup_is_verified_and_readable_only_in_confidential_storage()
    {
        using var data = new ClientDatabase();
        var profile = ClientDatabase.CreatePrivateTestProfile();
        var destination = JournalUpdater.BackupDestination(new Version(1, 3, 1), profile);
        var result = await data.Journal.CreateUpdateBackup(destination);
        Assert.Equal(destination, result.Location);
        var folder = Path.GetDirectoryName(result.Location)!;
        Assert.Equal(destination, Assert.Single(Directory.EnumerateFileSystemEntries(folder)));

        using var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier[] trusted = [identity.User!, new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null)];
        var acl = new FileInfo(destination).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        Assert.True(InstalledJournal.IsPrivateAcl(new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0), trusted, -1));
        using var archive = ZipFile.OpenRead(destination);
        Assert.NotNull(archive.GetEntry("journal.db"));
        Assert.NotNull(archive.GetEntry("manifest.json"));
    }

    private static byte[] Manifest(string schema, byte[] bytes, string version = "1.3.2", string? file = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            product = "DocumentJournal", channel = "stable", platform = "win-x64", version, schema,
            file = file ?? $"Journal-Desktop-Setup-{version}.exe", size = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes))
        });

    private static byte[] Sign(RSA rsa, byte[] manifest) =>
        rsa.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
}
