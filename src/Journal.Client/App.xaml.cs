using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using Journal.Data;
using Journal.Update;

namespace Journal.Client;

public partial class App : Application
{
    private LocalJournal? journal;
    private Mutex? running;
    private FileStream? installGuard;
    internal string? UpdateStage { get; set; }
    private void OnOpenActions(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button; menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
        menu.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        var window = (Window)sender;
        WindowLayout.Fit(window, center: true);
        window.DpiChanged -= OnWindowDpiChanged;
        window.DpiChanged += OnWindowDpiChanged;
    }

    private void OnWindowDpiChanged(object sender, DpiChangedEventArgs e)
    {
        var window = (Window)sender;
        if (window.IsLoaded) window.Dispatcher.BeginInvoke(() => WindowLayout.Fit(window, center: false));
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--write-update-schema", var destination])
        {
            try
            {
                var fingerprint = LocalJournal.UpdateSchema();
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(System.Text.Encoding.ASCII.GetBytes(fingerprint));
                Shutdown(0);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError("Update schema export failed: {0}", ex);
                Shutdown(1);
            }
            return;
        }
        var culture = CultureInfo.GetCultureInfo("ru-RU");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("ru-RU")));
        try
        {
            running = new Mutex(false, InstalledJournal.RunningMutex);
            InstalledJournal.RequireSetupClosed();
            if (InstalledJournal.Find() is { } install)
            {
                installGuard = install.Enter();
                install.RequireReady();
            }
            journal = new LocalJournal(LocalJournal.LoadConfiguration());
            await journal.OpenLocal();
            var main = new MainWindow(journal);
            MainWindow = main;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            main.Show();
        }
        catch (Exception ex)
        {
            var message = "Не удалось открыть локальный журнал. Данные не сбрасывались.\n" + ex.Message;
            if (journal is not null && MessageBox.Show(message + "\n\nОткрыть восстановление резервной копии в НОВУЮ папку, без замены рабочей БД?",
                "Ошибка запуска", MessageBoxButton.YesNo, MessageBoxImage.Error, MessageBoxResult.No) == MessageBoxResult.Yes)
                await Ui.Run(() => { new BackupWindow(journal, restoreOnly: true).ShowDialog(); return Task.CompletedTask; });
            else if (journal is null) MessageBox.Show(message, "Ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (journal?.Stop() == false)
            {
                e.ApplicationExitCode = 1;
                System.Diagnostics.Trace.TraceError("Journal shutdown timed out; update was not acknowledged.");
            }
            base.OnExit(e);
            if (e.ApplicationExitCode == 0 && UpdateStage is { } stage)
            {
                using var acknowledgement = File.Open(Path.Combine(stage, InstalledJournal.CleanExitName),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None);
                acknowledgement.Flush(flushToDisk: true);
            }
        }
        catch (Exception ex) when (UpdateStage is not null)
        {
            e.ApplicationExitCode = 1;
            System.Diagnostics.Trace.TraceError("Update shutdown failed: {0}", ex);
        }
        finally
        {
            installGuard?.Dispose();
            running?.Dispose();
        }
    }
}
