using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Journal.Data;

namespace Journal.Client;

public static class Ui
{
    public static async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Не удалось выполнить действие", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    public static bool Confirm(string message) => MessageBox.Show(message, "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    internal static void Announce(TextBlock status) =>
        UIElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    internal static bool? ConfirmDeletion(Window? owner, string message)
    {
        var dialog = new DeletionWindow(message);
        if (owner?.IsLoaded == true) dialog.Owner = owner;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true ? dialog.DeleteNetworkCopies : null;
    }

    internal static async Task DeleteWithRefresh(Task deletion, bool deleteNetwork, Func<Task> refreshOnFailure)
    {
        try { await deletion; }
        catch (Exception error) when (deleteNetwork)
        {
            // Some copies may already be gone even though the local entry survived.
            try { await refreshOnFailure(); }
            catch (Exception refresh)
            {
                throw new InvalidOperationException($"{error.Message}\nНе удалось обновить состояние копий: {refresh.Message}", error);
            }
            throw;
        }
    }

    internal static T? ClickedRow<T>(DataGrid grid, MouseButtonEventArgs e) where T : class =>
        e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source &&
        ItemsControl.ContainerFromElement(grid, source) is DataGridRow { Item: T item } ? item : null;

    internal static async Task OpenLocalCopy(Window owner, string fileName, Func<string, Task> download)
    {
        if (MessageBox.Show(owner, $"Открыть «{fileName}» внешней программой?\nФайл может содержать вредоносный код. Продолжайте только если доверяете отправителю. Локальная копия останется в папке загрузок приложения.",
                "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var destination = await DownloadLocalCopy(OpenFileName(fileName), download);
        Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true });
    }

    internal static async Task OpenFileLocation(string fileName, Func<Func<string, Task<bool>>, CancellationToken, Task<bool>> revealShared,
        Func<string, Task> download)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var ct = deadline.Token;
        var started = false;
        var lookup = Lookup();
        try { if (await lookup.WaitAsync(ct)) return; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (started && await lookup) return;
        }
        finally
        {
            // An unavailable share may keep the system call pending after we stop waiting.
            _ = lookup.ContinueWith(t => { _ = t.Exception; deadline.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        var local = await DownloadLocalCopy(LocalJournal.ValidateFileName(fileName), download);
        if (!Reveal(local)) throw new IOException("Не удалось показать файл в Проводнике.");

        async Task<bool> Lookup() => await revealShared(path => dispatcher.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            started = true;
            return Reveal(path);
        }, DispatcherPriority.Normal, ct).Task, ct);
    }

    private static async Task<string> DownloadLocalCopy(string name, Func<string, Task> download)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DocumentJournal", "Downloads", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, name);
        await download(destination);
        return destination;
    }

    private static bool Reveal(string path)
    {
        var item = ILCreateFromPath(path);
        if (item == IntPtr.Zero) return false;
        try { return SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0) >= 0; }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    [DllImport("shell32.dll", EntryPoint = "ILCreateFromPathW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr ILCreateFromPath(string path);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr children, uint flags);

    internal static string OpenFileName(string originalName)
    {
        var extension = Path.GetExtension(originalName);
        return "file"[..Math.Min(4, 255 - extension.Length)] + extension;
    }
}
