using System.ComponentModel;
using System.Globalization;
using System.Windows;
using Journal.Contracts;
using Journal.Data;

namespace Journal.Client;

public partial class RegistrationCorrectionWindow : Window
{
    private readonly LocalJournal journal;
    private readonly DocumentDetail document;
    private bool saving;
    public DocumentDetail? Result { get; private set; }

    public RegistrationCorrectionWindow(LocalJournal journal, DocumentDetail document)
    {
        this.journal = journal; this.document = document;
        InitializeComponent();
        Original.Text = $"Было: № {document.DisplayNumber} за {document.Year} год, {document.RegistrationDate:dd.MM.yyyy}";
        CodeFields.Visibility = document.IsOutgoing ? Visibility.Visible : Visibility.Collapsed;
        Code.ItemsSource = Registration.Codes; Code.SelectedItem = document.NomenclatureCode;
        Deadline.Text = $"Создана {document.CreatedAt.ToLocalTime():dd.MM.yyyy HH:mm zzz}. Срок исправления — семь календарных дат с создания, включая день создания. Срок и версия проверяются при сохранении.";
        RegistrationDate.SelectedDate = document.RegistrationDate.ToDateTime(TimeOnly.MinValue);
        Year.Text = document.Year.ToString(CultureInfo.InvariantCulture);
        Number.Text = document.Number.ToString(CultureInfo.InvariantCulture);
        FolderNotice.Text = document.SharedCopy is { } copy
            ? $"Общая папка пока останется: {copy.Folder}\nПри изменении года/номера или кода исходящего дальнейшее копирование остановится, даже для новых вложений. После сохранения отдельно подтвердите перенос с обоими путями на вкладке «Файлы». Исправление само не перемещает файлы. Не переименовывайте каталог/маркер вручную."
            : "Общая папка ещё не привязана. После исправления её можно отдельно подтвердить с новыми реквизитами.";
        KeepFolder.Visibility = document.SharedCopy is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnClosing(object? sender, CancelEventArgs e) { if (saving) e.Cancel = true; }
    private async void OnSave(object sender, RoutedEventArgs e) => await Ui.Run(async () =>
    {
        if (saving) return;
        if (!RegistrationDate.SelectedDate.HasValue || !int.TryParse(Year.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var year) ||
            !long.TryParse(Number.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw new ArgumentException("Укажите дату, целый год и положительный целый номер.");
        var request = new RegistrationCorrection(DateOnly.FromDateTime(RegistrationDate.SelectedDate.Value), year, number, Reason.Text, document.Version, KeepFolder.IsChecked == true)
            { NomenclatureCode = document.IsOutgoing ? Code.SelectedItem as string ?? "" : null };
        if (Rules.Validate(request) is { } error) throw new ArgumentException(error);
        if (document.SharedCopy is not null && (year != document.Year || number != document.Number || document.IsOutgoing && request.NomenclatureCode != document.NomenclatureCode) && KeepFolder.IsChecked != true)
            throw new ArgumentException("Подтвердите сохранение прежней папки и остановку копирования либо отмените исправление.");
        saving = true; Fields.IsEnabled = Save.IsEnabled = false;
        try
        {
            Result = await journal.CorrectRegistration(document.Id, request);
            saving = false; DialogResult = true;
        }
        finally { saving = false; Fields.IsEnabled = Save.IsEnabled = true; }
    });
}
