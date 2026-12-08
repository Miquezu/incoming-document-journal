using System.Diagnostics;
using Journal.Update;

try
{
    if (args is ["--verify-release", var packageDirectory])
    {
        var release = ReadPackage(packageDirectory, "journal-update.unsigned.json", "journal-update.sig.part");
        using var candidate = File.Open(Path.Combine(packageDirectory, release.FileName), FileMode.Open, FileAccess.Read, FileShare.Read);
        release.VerifyInstaller(candidate);
        return 0;
    }
    if (args is not [var pidText, var startText, var directory, var currentText, var schema] ||
        !int.TryParse(pidText, out var pid) || !long.TryParse(startText, out var started))
        throw new ArgumentException("Запускайте обновление из журнала.");
    Console.WriteLine("Подготовка обновления журнала…");
    var install = InstalledJournal.Find() ?? throw new IOException("Установка журнала не найдена.");
    var current = UpdatePackage.ReadVersion(currentText);
    if (!install.DirectoryPath.Equals(directory, StringComparison.OrdinalIgnoreCase) || install.Version != current)
        throw new IOException("Путь или версия установленного журнала изменились.");
    using var parent = Process.GetProcessById(pid);
    if (parent.SafeHandle.IsInvalid) throw new IOException("Исходный процесс журнала уже закрыт.");
    if (parent.StartTime.ToUniversalTime().Ticks != started || !install.IsThisClient(parent.MainModule?.FileName))
        throw new IOException("Не удалось подтвердить исходный процесс журнала.");
    var stage = AppContext.BaseDirectory;
    // Signal only after capturing the original process object. The client may now exit.
    using (File.Open(Path.Combine(stage, "ready"), FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
    if (!parent.WaitForExit(120_000) || parent.ExitCode != 0 ||
        !File.Exists(Path.Combine(stage, InstalledJournal.CleanExitName)))
        throw new IOException("Журнал не завершился штатно. Установка не запускалась.");
    var package = ReadPackage(stage, UpdatePackage.ManifestName, UpdatePackage.SignatureName);
    if (!package.AppliesTo(current, schema)) throw new InvalidDataException("Релиз не подходит для обновления.");

    using (install.Enter())
    {
        install.RequireReady();
        InstalledJournal.RequireSetupClosed();
        InstalledJournal.RequireOtherClientsClosed(0);
        if (InstalledJournal.Find()?.DirectoryPath != install.DirectoryPath || install.Version != current)
            throw new IOException("Установка изменилась во время подготовки.");
        install.RequirePrivateInstall();
        InstalledJournal.RequirePrivateTree(stage);
        var installerPath = Path.Combine(stage, package.FileName);
        using var installer = File.Open(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        package.VerifyInstaller(installer);
        var start = new ProcessStartInfo(installerPath) { UseShellExecute = false, WorkingDirectory = stage };
        foreach (var argument in new[] { "/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/NOCLOSEAPPLICATIONS", "/NORESTARTAPPLICATIONS", "/JOURNALAUTO=1",
            $"/DIR={install.DirectoryPath}", $"/LOG={Path.Combine(stage, "install.log")}" })
            start.ArgumentList.Add(argument);
        using var setup = install.StartSetup(start, package.Version);
        setup.WaitForExit();
        if (setup.ExitCode != 0 || install.Version != package.Version)
            throw new IOException($"Обновление не подтверждено (код {setup.ExitCode}). База оставлена закрытой.");
        if (InstalledJournal.Find()?.DirectoryPath != install.DirectoryPath)
            throw new IOException("После установки изменился зарегистрированный каталог. База оставлена закрытой.");
        install.RequirePrivateInstall();
        File.Delete(install.Pending);
    }
    Process.Start(new ProcessStartInfo(install.Client) { UseShellExecute = false, WorkingDirectory = install.DirectoryPath });
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    Console.Error.WriteLine("Если установка началась, проверьте install.log в папке обновления. Нажмите Enter, чтобы закрыть окно.");
    if (args.Length != 0 && args[0] != "--verify-release" && !Console.IsInputRedirected) Console.ReadLine();
    return 1;
}

static UpdatePackage ReadPackage(string directory, string manifestName, string signatureName)
{
    var publicKey = UpdatePackage.PublicKey() ?? throw new InvalidDataException("Нет открытого ключа обновлений.");
    var manifest = ReadSmall(Path.Combine(directory, manifestName), UpdatePackage.ManifestLimit);
    var signature = ReadSmall(Path.Combine(directory, signatureName), UpdatePackage.SignatureLimit);
    return UpdatePackage.Read(manifest, signature, publicKey);
}

static byte[] ReadSmall(string path, int limit)
{
    using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (file.Length <= 0 || file.Length > limit) throw new InvalidDataException("Описание релиза имеет недопустимый размер.");
    var bytes = new byte[(int)file.Length];
    file.ReadExactly(bytes);
    return bytes;
}
