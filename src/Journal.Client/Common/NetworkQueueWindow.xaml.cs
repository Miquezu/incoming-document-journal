using System.Windows;
using System.Windows.Controls;
using Journal.Contracts;
using Journal.Data;

namespace Journal.Client;

internal partial class NetworkQueueWindow : Window
{
    private readonly LocalJournal journal;
    private readonly Func<string?> retryWarning;
    private readonly Action<string?> recordRetryWarning;
    private bool working;
    private bool closed;

    internal NetworkQueueWindow(LocalJournal journal, Func<string?> retryWarning, Action<string?> recordRetryWarning)
    {
        this.journal = journal;
        this.retryWarning = retryWarning;
        this.recordRetryWarning = recordRetryWarning;
        InitializeComponent();
        Loaded += async (_, _) => await Refresh();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await Refresh();
    private void OnSelection(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private async void OnRetry(object sender, RoutedEventArgs e)
    {
        if (working || QueueGrid.SelectedItem is not NetworkQueueRow { CanRetry: true } row) return;
        await Refresh(row);
    }

    private async Task Refresh(NetworkQueueRow? retry = null)
    {
        if (working) return;
        var old = QueueGrid.SelectedItem as NetworkQueueRow;
        working = true;
        UpdateActions();
        Say(retry is null ? "Читаем очередь…" : "Повторяем копирование для выбранной записи. Окно можно закрыть: начатая операция продолжится.");
        try
        {
            if (retry is not null)
            {
                recordRetryWarning(null);
                string? warning;
                try { warning = await journal.RetryNetworkQueue(retry); }
                catch (ApiError ex) when (ex.Status == 404) { warning = "Карточка больше не доступна. Список обновлён."; }
                catch (Exception ex) { warning = $"Не удалось повторить копирование: {ex.Message}"; }
                if (warning is not null) recordRetryWarning(warning);
            }
            if (closed) return;
            var rows = await journal.ReadNetworkQueue();
            if (closed) return;
            QueueGrid.ItemsSource = rows;
            QueueGrid.SelectedItem = rows.FirstOrDefault(r => r.Id == old?.Id && r.IsProject == old?.IsProject);
            Say(retryWarning() ?? (rows.Length == 0 ? "Нет незавершённых сетевых копий." : $"Записей в очереди: {rows.Length}."));
        }
        catch (Exception ex) { if (!closed) Say($"Не удалось обновить очередь: {ex.Message}"); }
        finally
        {
            working = false;
            if (!closed) UpdateActions();
        }
    }

    private void Say(string text) { Status.Text = text; Ui.Announce(Status); }

    private void UpdateActions()
    {
        RefreshAction.IsEnabled = QueueGrid.IsEnabled = !working;
        RetryAction.IsEnabled = !working && QueueGrid.SelectedItem is NetworkQueueRow { CanRetry: true };
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        base.OnClosed(e);
    }
}
