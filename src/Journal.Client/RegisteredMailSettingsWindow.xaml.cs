using System.ComponentModel;
using System.Windows;
using Journal.Data;
using Microsoft.Win32;

namespace Journal.Client;

public partial class RegisteredMailSettingsWindow : Window
{
    private readonly LocalJournal journal;
    private bool saving;
    public RegisteredMailSettingsWindow(LocalJournal journal, string root)
    {
        this.journal = journal;
        InitializeComponent(); Root.Text = root;
    }
    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выберите корневую папку «Зарегистрированная почта»", Multiselect = false };
        if (dialog.ShowDialog(this) == true) Root.Text = dialog.FolderName;
    }
    private void OnClosing(object? sender, CancelEventArgs e) { if (saving) e.Cancel = true; }
    private async void OnSave(object sender, RoutedEventArgs e) => await Ui.Run(async () =>
    {
        if (saving) return;
        saving = true; Fields.IsEnabled = Save.IsEnabled = false;
        try
        {
            await journal.SetRegisteredMailRoot(Root.Text);
            saving = false; DialogResult = true;
        }
        finally { saving = false; Fields.IsEnabled = Save.IsEnabled = true; }
    });
}
