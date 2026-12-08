using System.ComponentModel;
using System.IO;
using System.Windows;
using Journal.Data;
using Microsoft.Win32;

namespace Journal.Client;

public partial class BackupWindow : Window
{
    private readonly LocalJournal journal;
    private bool working;

    public BackupWindow(LocalJournal journal, bool restoreOnly = false)
    {
        this.journal = journal;
        InitializeComponent();
        UpdateLastBackup();
        if (restoreOnly)
        {
            CreateAction.IsEnabled = false;
            Status.Text = "Рабочий журнал не открыт. Можно только проверить и восстановить доверенный архив в новую папку; рабочая БД не будет открываться повторно.";
        }
    }

    private void UpdateLastBackup() => LastBackup.Text = journal.LastVerifiedBackupUtc is { } date
        ? $"Последняя успешная проверка: {date.ToLocalTime():dd.MM.yyyy HH:mm:ss zzz}\n" +
          (journal.LastBackup is { } last && last.VerifiedAtUtc == date ? $"{last.Location}\n" : "") +
          "Наличие и сохранность архива после создания не отслеживаются." +
          (journal.BackupDateWriteFailed ? "\nНе удалось записать дату проверки для следующего запуска." : "")
        : "Дата последней успешной проверки неизвестна.";

    private void OnClosing(object? sender, CancelEventArgs e) { if (working) e.Cancel = true; }

    private async void OnCreate(object sender, RoutedEventArgs e)
    {
        if (working) return;
        var dialog = new SaveFileDialog
        {
            Title = "Новый архив SQLite и вложений (без перезаписи)", Filter = "Резервная копия журнала|*.journalbackup",
            DefaultExt = ".journalbackup", FileName = $"Журнал-{DateTime.Now:yyyyMMdd-HHmmss}.journalbackup", OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true) return;
        await Work(async () =>
        {
            var result = await journal.CreateBackup(dialog.FileName);
            Status.Text = $"Копия создана и проверена, вложений: {result.AttachmentCount}.\n{result.Location}";
        });
    }

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (working) return;
        var archive = new OpenFileDialog { Title = "Выберите доверенную резервную копию", Filter = "Резервная копия журнала|*.journalbackup", Multiselect = false };
        if (archive.ShowDialog(this) != true) return;
        var parent = new OpenFolderDialog { Title = "Где создать НОВУЮ папку восстановления?", Multiselect = false };
        if (parent.ShowDialog(this) != true) return;
        var destination = Path.Combine(parent.FolderName, $"Journal-restore-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        if (MessageBox.Show(this, $"Проверить и восстановить копию в НОВУЮ папку?\n\nАрхив:\n{archive.FileName}\n\nНовая папка:\n{destination}\n\n" +
            "Рабочая база не заменяется и не переключается. Общие папки не восстанавливаются. При ошибке может остаться служебная папка, которую журнал не открывает.",
            "Изолированное восстановление", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Work(async () =>
        {
            var result = await journal.RestoreBackup(archive.FileName, destination);
            Status.Text = $"Восстановление проверено, вложений: {result.AttachmentCount}. Снимок: {result.CreatedAtUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss zzz}.\n" +
                $"{destination}\nРабочие данные не изменялись. Папка не подключена к приложению; прочитайте RESTORE-VERIFIED.txt.";
        });
    }

    private async Task Work(Func<Task> action)
    {
        if (working) return;
        working = true; Actions.IsEnabled = CloseAction.IsEnabled = false; Progress.Visibility = Visibility.Visible;
        Status.Text = "Выполняется проверка и копирование. Дождитесь завершения.";
        try
        {
            await Ui.Run(async () =>
            {
                try { await action(); }
                catch { Status.Text = "Операция не завершена. Рабочие данные не заменялись. Подробности — в сообщении об ошибке."; throw; }
            });
        }
        finally
        {
            working = false; Actions.IsEnabled = CloseAction.IsEnabled = true; Progress.Visibility = Visibility.Collapsed;
            UpdateLastBackup();
        }
    }
}
