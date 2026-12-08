using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace Journal.Client;

public partial class SearchFiltersWindow : Window
{
    private readonly MainViewModel vm;
    private readonly SavedFilters savedFilters;
    public SearchFiltersWindow(MainViewModel vm)
    {
        this.vm = vm;
        savedFilters = SavedFilters.ForJournal(vm);
        InitializeComponent(); DataContext = vm;
        SavedFilterName.MaxLength = SavedFilters.NameLimit;
    }

    private async void OnSavedFiltersExpanded(object sender, RoutedEventArgs e) =>
        await WithStatus("Загружаются сохранённые фильтры…",
            () => vm.Work(() => RefreshSavedFilters((SavedFilterChoice.SelectedItem as SavedFilter)?.Id)));

    private async Task RefreshSavedFilters(Guid? select = null)
    {
        var filters = await Task.Run(savedFilters.Read);
        SavedFilterChoice.ItemsSource = filters;
        SavedFilterChoice.SelectedItem = filters.FirstOrDefault(f => f.Id == select);
        SavedFilterChoice.IsEnabled = filters.Length > 0;
        SavedFilterStatus.Text = filters.Length == 0 ? "Сохранённых фильтров пока нет. Задайте условия и сохраните их под своим названием."
            : "Выберите фильтр и загрузите условия. Чтобы применить их, нажмите «Найти».";
    }

    private async void OnSaveFilter(object sender, RoutedEventArgs e) => await SaveFilter();

    private async void OnSavedFilterNameKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SaveFilter();
    }

    private Task SaveFilter() => WithStatus("Сохраняется фильтр…", () => vm.Work(async () =>
    {
        var filter = vm.BuildFilter();
        var name = SavedFilterName.Text;
        var saved = await Task.Run(() => savedFilters.Save(name, filter));
        await RefreshSavedFilters(saved.Id);
        SavedFilterName.Clear();
        SavedFilterStatus.Text = $"Фильтр «{saved.Name}» сохранён.";
    }));

    private async void OnLoadSavedFilter(object sender, RoutedEventArgs e) => await vm.Work(() =>
    {
        if (SavedFilterChoice.SelectedItem is SavedFilter saved)
        {
            vm.LoadFilterDraft(saved.Filter);
            SavedFilterStatus.Text = $"Условия «{saved.Name}» загружены. Нажмите «Найти», чтобы применить их.";
        }
        return Task.CompletedTask;
    });

    private async void OnDeleteSavedFilter(object sender, RoutedEventArgs e)
    {
        if (SavedFilterChoice.SelectedItem is not SavedFilter saved ||
            MessageBox.Show(this, $"Удалить сохранённый фильтр «{saved.Name}»? Документы и текущий поиск не изменятся.",
                "Удалить фильтр", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await WithStatus("Удаляется сохранённый фильтр…", () => vm.Work(async () =>
        {
            await Task.Run(() => savedFilters.Delete(saved));
            await RefreshSavedFilters();
        }));
    }

    private void OnClosing(object? sender, CancelEventArgs e) { if (vm.IsBusy) e.Cancel = true; }
    private async Task WithStatus(string message, Func<Task> action)
    {
        if (vm.IsBusy) return;
        OperationStatus.Text = message;
        OperationStatus.Visibility = Visibility.Visible;
        Ui.Announce(OperationStatus);
        try { await action(); }
        finally { OperationStatus.Visibility = Visibility.Collapsed; }
    }

    private async void OnApply(object sender, RoutedEventArgs e)
    {
        var previous = vm.AppliedFilter;
        await WithStatus("Поиск документов…", () => vm.SearchCommand.ExecuteAsync(null));
        if (!ReferenceEquals(previous, vm.AppliedFilter)) Close();
    }
    private async void OnReset(object sender, RoutedEventArgs e)
    {
        var previous = vm.AppliedFilter;
        await WithStatus("Сбрасываются условия поиска…", () => vm.ResetCommand.ExecuteAsync(null));
        if (!ReferenceEquals(previous, vm.AppliedFilter)) Close();
    }
}
