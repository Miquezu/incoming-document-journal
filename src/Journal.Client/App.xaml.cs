using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using Journal.Data;

namespace Journal.Client;

public partial class App : Application
{
    private LocalJournal? journal;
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
        var culture = CultureInfo.GetCultureInfo("ru-RU");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("ru-RU")));
        try
        {
            journal = new LocalJournal(LocalJournal.LoadConfiguration());
            await journal.OpenLocal();
            var main = new MainWindow(journal);
            MainWindow = main;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            main.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось открыть локальный журнал. Данные не сбрасывались.\n" + ex.Message,
                "Ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        journal?.Dispose();
        base.OnExit(e);
    }
}
