using System.Windows;

namespace Journal.Client;

public static class Ui
{
    public static async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Не удалось выполнить действие", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    public static bool Confirm(string message) => MessageBox.Show(message, "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
}
