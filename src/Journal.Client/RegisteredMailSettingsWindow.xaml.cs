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
        var dialog = new OpenFolderDialog { Title = "Выберите общую родительскую папку", Multiselect = false };
        if (dialog.ShowDialog(this) == true) Root.Text = dialog.FolderName;
    }
    private void OnClosing(object? sender, CancelEventArgs e) { if (saving) e.Cancel = true; }
    private async void OnSave(object sender, RoutedEventArgs e) => await Ui.Run(async () =>
    {
        if (saving) return;
        saving = true; Fields.IsEnabled = Actions.IsEnabled = false;
        SaveStatus.Visibility = Visibility.Visible;
        Ui.Announce(SaveStatus);
        try
        {
            await journal.SetRegisteredMailRoot(Root.Text);
            saving = false; DialogResult = true;
        }
        finally { saving = false; Fields.IsEnabled = Actions.IsEnabled = true; SaveStatus.Visibility = Visibility.Collapsed; }
    });
}
