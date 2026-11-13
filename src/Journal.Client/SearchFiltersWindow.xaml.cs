using System.ComponentModel;
using System.Windows;

namespace Journal.Client;

public partial class SearchFiltersWindow : Window
{
    private readonly MainViewModel vm;
    public SearchFiltersWindow(MainViewModel vm)
    {
        this.vm = vm;
        InitializeComponent(); DataContext = vm;
    }

    private void OnClosing(object? sender, CancelEventArgs e) { if (vm.IsBusy) e.Cancel = true; }
    private async void OnApply(object sender, RoutedEventArgs e)
    {
        var previous = vm.AppliedFilter;
        await vm.SearchCommand.ExecuteAsync(null);
        if (!ReferenceEquals(previous, vm.AppliedFilter)) Close();
    }
    private async void OnReset(object sender, RoutedEventArgs e)
    {
        var previous = vm.AppliedFilter;
        await vm.ResetCommand.ExecuteAsync(null);
        if (!ReferenceEquals(previous, vm.AppliedFilter)) Close();
    }
}
